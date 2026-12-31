using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using PolyTerm.Engine;

namespace PolyTerm.App.Import;

/// <summary>
/// Imports connections from an mRemoteNG confCons.xml file.
/// Preserves folder hierarchy, folder-level defaults (host, port, username, password), per-property
/// <c>Inherit*</c> flags (<c>InheritHostname</c>, <c>InheritPort</c>, <c>InheritUsername</c>,
/// <c>InheritPassword</c>), host, port, username, and protocol.
/// Attempts to decrypt each connection's and folder's "Password" attribute (mRemoteNG ≥ 1.75's AES-256-GCM scheme,
/// via <see cref="MRemoteNgPasswordCrypto"/>) using <paramref name="masterPassword"/> — mRemoteNG's
/// built-in default (<see cref="MRemoteNgPasswordCrypto.DefaultMasterPassword"/>) if none is given —
/// skipping passwords on nodes that set <c>InheritPassword="True"</c>.
/// Decrypted plaintexts are returned via <see cref="ImportResult.DecryptedPasswords"/>, keyed by the
/// profile's new <see cref="ConnectionProfile.Id"/> — never attached to the profile itself, since
/// writing a real <see cref="ConnectionProfile.Credential"/> means storing a secret in the OS
/// keychain, an async I/O side effect this pure XML-parsing importer deliberately doesn't own (the
/// caller, which already has an <c>ICredentialWriter</c>, does that — mirrors
/// <c>NewConnectionViewModel</c>'s own credential-write path).
/// Legacy pre-1.75 (Rijndael/CBC) encrypted files aren't supported: their passwords simply fail to
/// decrypt (counted in <see cref="ImportResult.PasswordDecryptFailedCount"/>) rather than crashing.
/// Supported protocols: SSH2 → ssh, SSH1 → ssh, RDP → rdp, VNC → vnc.
/// </summary>
internal sealed class MRemoteNgImporter
{
    /// <summary>Imports from a confCons.xml file at <paramref name="path"/>.</summary>
    public static ImportResult Import(string path, string? masterPassword = null)
    {
        using var stream = File.OpenRead(path);
        return Import(stream, masterPassword);
    }

    /// <summary>Imports from a confCons.xml stream, walking the node tree depth-first so folders precede their children.</summary>
    public static ImportResult Import(Stream xml, string? masterPassword = null)
    {
        XDocument doc;
        try { doc = XDocument.Load(xml); }
        catch (Exception ex) { throw new FormatException("File is not valid XML.", ex); }

        var root = doc.Root
            ?? throw new FormatException("Empty XML document.");

        if (root.Name.LocalName != "Connections")
            throw new FormatException(
                $"Expected root element 'Connections', found '{root.Name.LocalName}'.");

        var profiles           = new List<ConnectionProfile>();
        var skipped            = new List<string>();
        var decryptedPasswords = new Dictionary<Guid, string>();
        var failedCount        = 0;

        WalkNodes(root, parentId: null, depth: 0, masterPassword ?? MRemoteNgPasswordCrypto.DefaultMasterPassword,
            profiles, skipped, decryptedPasswords, ref failedCount);

        return new ImportResult(profiles, skipped, decryptedPasswords, failedCount);
    }

    // Depth-first so parents are always added before their children —
    // required because SaveAsync uses ParentId as a foreign-key reference.
    private static void WalkNodes(XElement parent, Guid? parentId, int depth, string masterPassword,
        List<ConnectionProfile> profiles, List<string> skipped,
        Dictionary<Guid, string> decryptedPasswords, ref int failedCount)
    {
        foreach (var node in parent.Elements().Where(e => e.Name.LocalName == "Node"))
        {
            var name = node.Attribute("Name")?.Value ?? "Unnamed";
            var type = node.Attribute("Type")?.Value;

            switch (type)
            {
                case "Container":
                {
                    if (depth == ImportResult.MaxFolderDepth)
                        throw new FormatException($"Folders are nested more than {ImportResult.MaxFolderDepth} deep.");

                    var inherit = ReadInheritMask(node);
                    var host = inherit.HasFlag(InheritanceMask.Host)
                        ? null
                        : NullIfWhiteSpace(node.Attribute("Hostname")?.Value);
                    var port = inherit.HasFlag(InheritanceMask.Port)
                        ? null
                        : TryParsePort(node.Attribute("Port")?.Value);

                    // Leave folder.Inherit as None: PolyTerm resolves folder inheritance from stored
                    // ancestor values (not ancestor.Inherit). Dropping any field whose Inherit*
                    // attribute is True on a nested container discards mRemoteNG's stale/default
                    // values (such as Port="3389") so nearest-folder-wins resolution falls through to
                    // outer folders cleanly.
                    var folder = new ConnectionProfile
                    {
                        Name     = name,
                        IsFolder = true,
                        ParentId = parentId,
                        Host     = host,
                        Port     = port,
                        Settings = ReadSettings(node, inherit),
                    };
                    profiles.Add(folder);

                    if (!inherit.HasFlag(InheritanceMask.Credential))
                        TryRecordPassword(node, folder.Id, masterPassword, decryptedPasswords, ref failedCount);

                    WalkNodes(node, folder.Id, depth + 1, masterPassword, profiles, skipped, decryptedPasswords, ref failedCount);
                    break;
                }

                case "Connection":
                {
                    var mrProtocol = node.Attribute("Protocol")?.Value ?? "";
                    var protocol   = MapProtocol(mrProtocol);

                    if (protocol is null)
                    {
                        skipped.Add($"{name} (protocol: {mrProtocol})");
                        break;
                    }

                    var inherit = ReadInheritMask(node);

                    var host = inherit.HasFlag(InheritanceMask.Host)
                        ? null
                        : node.Attribute("Hostname")?.Value ?? "";
                    int? port = inherit.HasFlag(InheritanceMask.Port)
                        ? null
                        : TryParsePort(node.Attribute("Port")?.Value) ?? DefaultPort(protocol);

                    var profile = new ConnectionProfile
                    {
                        Name       = name,
                        ProtocolId = protocol,
                        Host       = host,
                        Port       = port,
                        ParentId   = parentId,
                        Settings   = ReadSettings(node, inherit),
                        Inherit    = inherit,
                    };
                    profiles.Add(profile);

                    if (!inherit.HasFlag(InheritanceMask.Credential))
                        TryRecordPassword(node, profile.Id, masterPassword, decryptedPasswords, ref failedCount);
                    break;
                }

                // Unknown / unsupported types (e.g. PuttySession) — skip silently
            }
        }
    }

    private static void TryRecordPassword(XElement node, Guid profileId, string masterPassword,
        Dictionary<Guid, string> decryptedPasswords, ref int failedCount)
    {
        var encryptedPassword = node.Attribute("Password")?.Value;
        if (string.IsNullOrEmpty(encryptedPassword))
            return;

        var plainText = MRemoteNgPasswordCrypto.TryDecrypt(encryptedPassword, masterPassword);
        if (plainText is { Length: > 0 })
            decryptedPasswords[profileId] = plainText;
        else if (plainText is null)
            failedCount++;
    }

    private static InheritanceMask ReadInheritMask(XElement node)
    {
        var mask = InheritanceMask.None;
        if (IsTrueAttribute(node, "InheritHostname")) mask |= InheritanceMask.Host;
        if (IsTrueAttribute(node, "InheritPort"))     mask |= InheritanceMask.Port;
        if (IsTrueAttribute(node, "InheritUsername")) mask |= InheritanceMask.Settings;
        if (IsTrueAttribute(node, "InheritPassword")) mask |= InheritanceMask.Credential;
        return mask;
    }

    /// <summary>The settings to save: the user name, if the node has one of its own.</summary>
    private static Dictionary<string, JsonElement> ReadSettings(XElement node, InheritanceMask inherit)
    {
        var settings = new Dictionary<string, JsonElement>();
        if (!inherit.HasFlag(InheritanceMask.Settings) && NullIfWhiteSpace(node.Attribute("Username")?.Value) is { } username)
            settings[ProfileInheritance.UsernameSettingKey] = JsonSerializer.SerializeToElement(username);
        return settings;
    }

    private static bool IsTrueAttribute(XElement node, string name) =>
        string.Equals(node.Attribute(name)?.Value?.Trim(), "True", StringComparison.OrdinalIgnoreCase);

    private static string? NullIfWhiteSpace(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static int? TryParsePort(string? portStr) =>
        int.TryParse(portStr?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port)
        && port is >= 1 and <= 65535
            ? port
            : null;

    private static string? MapProtocol(string mrn) => mrn switch
    {
        "SSH2"   => "ssh",
        "SSH1"   => "ssh", // obsolete but import as SSH2
        "RDP"    => "rdp",
        "VNC"    => "vnc",
        _ => null,
    };

    private static int DefaultPort(string protocol) => protocol switch
    {
        "ssh" => 22,
        "rdp" => 3389,
        "vnc" => 5900,
        _ => 0,
    };
}

/// <summary>
/// Result of an import: successfully mapped profiles (folders before children), a list of skipped
/// entries with reasons, and (mRemoteNG only — always empty/zero for other importers) any passwords
/// that were decrypted and how many present-but-undecryptable ones were skipped.
/// </summary>
internal sealed record ImportResult(
    IReadOnlyList<ConnectionProfile> Profiles,
    IReadOnlyList<string> Skipped,
    IReadOnlyDictionary<Guid, string>? DecryptedPasswords = null,
    int PasswordDecryptFailedCount = 0)
{
    /// <summary>
    /// How deep an imported file may nest folders. Reading them, and showing them in the tree on every start after that,
    /// goes one call deeper for each level, and running out of stack ends the app.
    /// </summary>
    public const int MaxFolderDepth = 64;

    /// <summary>Profile id → decrypted plaintext password. Never populated by non-mRemoteNG importers.</summary>
    public IReadOnlyDictionary<Guid, string> DecryptedPasswords { get; } = DecryptedPasswords ?? new Dictionary<Guid, string>();

    /// <summary>What was imported and skipped, to show the user, such as "Imported 3 connections in 1 folder".</summary>
    /// <param name="unsupported">What the skipped entries have that PolyTerm doesn't support.</param>
    public string Summarise(string unsupported)
    {
        var folders     = Profiles.Count(p => p.IsFolder);
        var connections = Profiles.Count - folders;
        var summary = $"Imported {connections} connection{(connections == 1 ? "" : "s")}";
        if (folders > 0) summary += $" in {folders} folder{(folders == 1 ? "" : "s")}";
        if (Skipped.Count > 0) summary += $" · {Skipped.Count} skipped (unsupported {unsupported})";
        return summary;
    }
}
