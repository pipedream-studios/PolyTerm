using System.Globalization;
using System.Text;
using System.Text.Json;
using PolyTerm.Engine;

namespace PolyTerm.App.McpBridge;

/// <summary>
/// What an agent suggests for a new connection with <c>connection_create</c> (issue #196). It only fills in the New
/// Connection dialog: the user saves it, or doesn't. An agent can't suggest a login, because with a password login the
/// server receives the password, and the agent chose the server.
/// </summary>
/// <param name="Host">For a serial connection, the port's name.</param>
/// <param name="Port">Null for the protocol's default.</param>
/// <param name="FolderPath">The folder as <c>connection_list</c> gives it, for showing.</param>
public sealed record NewConnectionDraft(string ProtocolId, string Name, string Host, int? Port = null,
    string? Username = null, Guid? FolderId = null, string? FolderPath = null, string? PrivateKeyPath = null)
{
    private const string Serial = "serial";
    private const int MaxLength = 1024;

    private static readonly string[] Parameters =
        ["protocol", "name", "host", "port", "username", "folder", "private_key_path"];

    /// <summary>Whether an agent may give <paramref name="parameter"/>. The value of any other may be a secret.</summary>
    internal static bool Accepts(string parameter) => Parameters.Contains(parameter, StringComparer.Ordinal);

    /// <summary>What the agent filled in, for the note in the dialog. The values on its other tabs are given in full.</summary>
    public string Summary
    {
        get
        {
            List<string> fields = ["protocol", "name", ProtocolId == Serial ? "serial port" : "host"];
            if (Port is not null) fields.Add("port");
            if (Username is not null) fields.Add("username");
            if (FolderPath is not null) fields.Add($"folder ({FolderPath})");
            if (PrivateKeyPath is not null) fields.Add($"private key file ({PrivateKeyPath})");
            return string.Join(", ", fields);
        }
    }

    /// <summary>Reads and checks a call's parameters. Throws, with a message for the agent, if anything is wrong with them.</summary>
    internal static NewConnectionDraft Read(JsonElement @params, IReadOnlyList<ConnectionProfile> profiles, IProtocolRegistry protocols)
    {
        if (@params.ValueKind == JsonValueKind.Object
            && @params.EnumerateObject().Select(p => p.Name).Where(n => !Accepts(n)).ToList() is { Count: > 0 } others)
        {
            throw new InvalidOperationException(
                $"connection_create doesn't take {string.Join(", ", others.Select(o => $"'{o}'"))}. It takes " +
                $"{string.Join(", ", Parameters)}. The user sets anything else, such as the login, in the dialog.");
        }

        // Not a local shell: an agent's suggestion mustn't be a command to run on this computer.
        var available = protocols.All.Where(p => p.Id != "local-shell").ToList();
        var protocolId = Required(@params, "protocol");
        var protocol = available.FirstOrDefault(p => string.Equals(p.Id, protocolId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException(
                $"Unknown protocol '{protocolId}'. Use one of: {string.Join(", ", available.Select(p => p.Id).Order(StringComparer.Ordinal))}.");
        if (!protocol.IsAvailable(out var reason))
            throw new InvalidOperationException($"{protocol.DisplayName} isn't available in this PolyTerm: {reason}");

        var name     = Required(@params, "name");
        var host     = Required(@params, "host");
        var port     = ReadPort(@params);
        var username = Optional(@params, "username");
        var keyPath  = Optional(@params, "private_key_path");

        if (port is not null && protocol.Id == Serial)
            throw new InvalidOperationException("A serial connection has no 'port' number. Give the serial port's name as 'host'.");
        if (username is not null && protocol.Id is Serial or "http" or "https" or "vnc")
            throw new InvalidOperationException($"A {protocol.DisplayName} connection has no 'username'.");
        if (keyPath is not null)
        {
            if (protocol.Id != "ssh")
                throw new InvalidOperationException("Only an SSH connection has a 'private_key_path'.");
            keyPath = ExpandHome(keyPath);
            if (!Path.IsPathFullyQualified(keyPath))
                throw new InvalidOperationException("'private_key_path' has to be an absolute path, or start with ~/.");
        }

        var folder = Optional(@params, "folder") is { } wanted ? FindFolder(wanted, profiles) : default;
        return new NewConnectionDraft(protocol.Id, name, host, port, username, folder.Id, folder.Path, keyPath);
    }

    private static (Guid? Id, string? Path) FindFolder(string wanted, IReadOnlyList<ConnectionProfile> profiles)
    {
        var byId = profiles.ToDictionary(p => p.Id);
        var folders = profiles.Where(p => p.IsFolder)
            .Select(f => (Folder: f, Path: string.Join(" / ",
                ProfileInheritance.GetAncestors(f.ParentId, byId, f.Id).Reverse().Append(f).Select(a => a.Name))))
            .ToList();

        var matches = folders.Where(f => Same(f.Path, wanted)).ToList();
        if (matches.Count == 0)
            matches = folders.Where(f => Same(f.Folder.Name, wanted)).ToList();

        return matches switch
        {
            [var only] => (only.Folder.Id, only.Path),
            [] => throw new InvalidOperationException(
                $"There is no folder '{wanted}', and connection_create doesn't make one. " +
                (folders.Count == 0 ? "There are no folders yet." : $"Folders: {List(folders.Select(f => f.Path))}.")),
            _ => throw new InvalidOperationException(
                $"'{wanted}' matches several folders: {List(matches.Select(f => f.Path))}. Give the whole path, or leave " +
                "'folder' out for the user to choose it in the dialog."),
        };

        static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        static string List(IEnumerable<string> paths)
        {
            var all = paths.Order(StringComparer.OrdinalIgnoreCase).ToList();
            var shown = string.Join("; ", all.Take(30).Select(p => $"\"{p}\""));
            return all.Count > 30 ? $"{shown} and {all.Count - 30} more" : shown;
        }
    }

    private static int? ReadPort(JsonElement @params)
    {
        if (!TryGet(@params, "port", out var value)) return null;
        // Some clients send numbers as text.
        var port = value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var text) => text,
            _ => 0,
        };
        return port is > 0 and <= 65535 ? port
            : throw new InvalidOperationException("'port' has to be a whole number from 1 to 65535.");
    }

    private static string Required(JsonElement @params, string name) =>
        Optional(@params, name) ?? throw new InvalidOperationException($"connection_create requires '{name}'.");

    private static string? Optional(JsonElement @params, string name)
    {
        if (!TryGet(@params, name, out var value)) return null;
        if (value.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException($"'{name}' has to be text.");
        var text = value.GetString()!.Trim();
        if (text.Length > MaxLength)
            throw new InvalidOperationException($"'{name}' is too long.");
        // What the user reads in the dialog has to be what is saved, so nothing that is invisible or reorders text.
        if (text.EnumerateRunes().Any(r => Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))
            throw new InvalidOperationException($"'{name}' contains line breaks or invisible characters.");
        return text.Length == 0 ? null : text;
    }

    private static bool TryGet(JsonElement @params, string name, out JsonElement value)
    {
        value = default;
        return @params.ValueKind == JsonValueKind.Object && @params.TryGetProperty(name, out value) && value.ValueKind != JsonValueKind.Null;
    }

    /// <summary>PolyTerm doesn't expand <c>~</c> when it connects, so a path that has it would never be found.</summary>
    private static string ExpandHome(string path) =>
        path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..])
            : path;
}
