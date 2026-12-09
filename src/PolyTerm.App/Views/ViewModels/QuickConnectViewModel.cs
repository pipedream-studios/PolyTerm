using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PolyTerm.Engine;

namespace PolyTerm.App.ViewModels;

/// <summary>Outcome of parsing a Quick Connect string (issue #555).</summary>
/// <param name="Profile">The transient profile to open, or null if the input was empty or invalid.</param>
/// <param name="Error">A user-facing reason the input was rejected, or null when empty or valid.</param>
public sealed record QuickConnectParseResult(ConnectionProfile? Profile, string? Error)
{
    public bool IsSuccess => Profile is not null;
}

/// <summary>
/// Backs the Ctrl+Shift+K quick-connect dialog and the sidebar quick-connect box: parses free-form
/// input like <c>[user@]host[:port]</c>, <c>ssh://…</c>, <c>rdp://…</c>, <c>vnc://…</c>,
/// <c>telnet://…</c>, <c>rlogin://…</c>, <c>raw://host:port</c>, <c>http://…</c> or <c>https://…</c>
/// into an ad-hoc, unsaved <see cref="ConnectionProfile"/> (issue #555). Passwords are never accepted
/// in Quick Connect; protocols that need one prompt at connect time.
/// </summary>
public sealed partial class QuickConnectViewModel : ViewModelBase
{
    private const string PasswordNotAllowedError =
        "Passwords can't be entered in Quick Connect. PolyTerm will ask when connecting if needed.";

    private const string SupportedSchemesList = "ssh, rdp, vnc, telnet, rlogin, raw, http, https";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    private string _input = "";

    /// <summary>Why the last submitted <see cref="Input"/> couldn't be connected, or null until submitted (clears as the user edits).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasValidationError))]
    private string? _validationError;

    public bool HasValidationError => ValidationError is not null;

    partial void OnInputChanged(string value) => ValidationError = null;

    /// <summary>Set when the user confirms; caller opens the session.</summary>
    public ConnectionProfile? ParsedProfile { get; private set; }
    public bool Confirmed { get; private set; }

    public event EventHandler? RequestClose;

    /// <summary>Parses <see cref="Input"/> and, if valid, stores the result in <see cref="ParsedProfile"/> and closes the dialog; otherwise shows <see cref="ValidationError"/>.</summary>
    [RelayCommand(CanExecute = nameof(CanConnect))]
    private void Connect()
    {
        var result = Parse(Input.Trim());
        if (result.Profile is null)
        {
            ValidationError = result.Error ?? "Could not parse a host from that input.";
            return;
        }
        ValidationError = null;
        ParsedProfile   = result.Profile;
        Confirmed       = true;
        RequestClose?.Invoke(this, EventArgs.Empty);
    }

    private bool CanConnect() => !string.IsNullOrWhiteSpace(Input);

    /// <summary>Convenience wrapper around <see cref="Parse"/> returning only the parsed profile.</summary>
    internal static ConnectionProfile? ParseInput(string raw) => Parse(raw).Profile;

    /// <summary>
    /// Parses <c>[user@]host[:port]</c> (SSH by default) or <c>scheme://…</c> for every host-based
    /// protocol PolyTerm supports (issue #555). Unknown schemes, embedded passwords, and missing ports
    /// on <c>raw://</c> return an explicit error instead of falling back to SSH.
    /// </summary>
    internal static QuickConnectParseResult Parse(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return new QuickConnectParseResult(null, null);

        raw = raw.Trim();

        var schemeIdx = raw.IndexOf("://", StringComparison.Ordinal);
        if (schemeIdx >= 0)
        {
            var scheme = raw[..schemeIdx].ToLowerInvariant();
            var rest   = raw[(schemeIdx + 3)..];

            return scheme switch
            {
                "ssh"    => ParseHostBased(rest, protocolId: "ssh",    defaultPort: 22,   allowUsername: true,  allowDomain: false),
                "rdp"    => ParseHostBased(rest, protocolId: "rdp",    defaultPort: 3389, allowUsername: true,  allowDomain: true),
                "vnc"    => ParseHostBased(rest, protocolId: "vnc",    defaultPort: 5900, allowUsername: false, allowDomain: false),
                "telnet" => ParseHostBased(rest, protocolId: "telnet", defaultPort: 23,   allowUsername: false, allowDomain: false),
                "rlogin" => ParseHostBased(rest, protocolId: "rlogin", defaultPort: 513,  allowUsername: true,  allowDomain: false),
                "raw"    => ParseHostBased(rest, protocolId: "raw",    defaultPort: 0,    allowUsername: false, allowDomain: false),
                "http"   => ParseWeb(raw, "http",  defaultPort: 80),
                "https"  => ParseWeb(raw, "https", defaultPort: 443),
                "serial" => new QuickConnectParseResult(null,
                    "Serial connections aren't host-based and can't be opened from Quick Connect."),
                _        => new QuickConnectParseResult(null,
                    $"Unsupported protocol '{scheme}://'. Supported schemes: {SupportedSchemesList}."),
            };
        }

        return ParseHostBased(raw, protocolId: "ssh", defaultPort: 22, allowUsername: true, allowDomain: false);
    }

    private static QuickConnectParseResult ParseWeb(string raw, string scheme, int defaultPort)
    {
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host))
            return new QuickConnectParseResult(null, "Could not parse a valid web address.");

        if (uri.UserInfo.Contains(':'))
            return new QuickConnectParseResult(null, PasswordNotAllowedError);

        var port = uri.Port > 0 ? uri.Port : defaultPort;
        var hostDisplay = uri.HostNameType == UriHostNameType.IPv6 ? $"[{uri.Host.Trim('[', ']')}]" : uri.Host;
        var authority = uri.IsDefaultPort ? hostDisplay : $"{hostDisplay}:{port}";
        var path = uri.AbsolutePath is "/" or "" ? "" : uri.AbsolutePath;
        var label = authority + path;

        return new QuickConnectParseResult(
            new ConnectionProfile
            {
                Name       = label,
                ProtocolId = scheme,
                Host       = raw,
                Port       = port,
                Settings   = new Dictionary<string, JsonElement>(),
            },
            Error: null);
    }

    private static QuickConnectParseResult ParseHostBased(
        string rest, string protocolId, int defaultPort, bool allowUsername, bool allowDomain)
    {
        if (rest.EndsWith('/'))
            rest = rest[..^1];

        if (string.IsNullOrWhiteSpace(rest))
            return new QuickConnectParseResult(null, "Could not parse a host from that input.");

        if (rest.IndexOfAny(['/', '?', '#']) >= 0 || rest.Any(char.IsWhiteSpace))
            return new QuickConnectParseResult(null, $"Could not parse a host for {protocolId}://.");

        string? user = null;
        string? domain = null;
        string hostPort;

        var atIdx = rest.LastIndexOf('@');
        if (atIdx >= 0)
        {
            var userInfo = rest[..atIdx];
            hostPort = rest[(atIdx + 1)..];

            if (userInfo.Contains(':'))
                return new QuickConnectParseResult(null, PasswordNotAllowedError);

            if (string.IsNullOrWhiteSpace(userInfo))
                return new QuickConnectParseResult(null, "Enter a username before '@', or leave out '@'.");

            if (!allowUsername)
                return new QuickConnectParseResult(null, $"'{protocolId}://' doesn't take a username in Quick Connect.");

            if (allowDomain && userInfo.IndexOf('\\') is > 0 and var slashIdx)
            {
                domain = userInfo[..slashIdx];
                user   = userInfo[(slashIdx + 1)..];
                if (string.IsNullOrWhiteSpace(user))
                    return new QuickConnectParseResult(null, "Enter a username after '\\'.");
            }
            else
            {
                user = userInfo;
            }
        }
        else
        {
            hostPort = rest;
        }

        string host;
        var port = defaultPort;

        if (hostPort.StartsWith('['))
        {
            var closeIdx = hostPort.IndexOf(']');
            if (closeIdx <= 1)
                return new QuickConnectParseResult(null, "Invalid IPv6 address — expected [host] or [host]:port.");

            host = hostPort[1..closeIdx];
            var after = hostPort[(closeIdx + 1)..];
            if (after.Length > 0)
            {
                if (!after.StartsWith(':') || !int.TryParse(after[1..], out var p) || p is <= 0 or > 65535)
                    return new QuickConnectParseResult(null, "Invalid port number — expected a number from 1 to 65535.");
                port = p;
            }
        }
        else
        {
            var firstColon = hostPort.IndexOf(':');
            var lastColon  = hostPort.LastIndexOf(':');
            if (firstColon >= 0)
            {
                if (firstColon != lastColon)
                    return new QuickConnectParseResult(null, "Enclose IPv6 addresses in brackets (for example, [::1]:22).");

                host = hostPort[..lastColon];
                if (!int.TryParse(hostPort[(lastColon + 1)..], out var p) || p is <= 0 or > 65535)
                    return new QuickConnectParseResult(null, "Invalid port number — expected a number from 1 to 65535.");
                port = p;
            }
            else
            {
                host = hostPort;
            }
        }

        if (string.IsNullOrWhiteSpace(host))
            return new QuickConnectParseResult(null, "Could not parse a host from that input.");

        if (port <= 0)
            return new QuickConnectParseResult(null, $"Raw TCP requires a port (for example, raw://{host}:9000).");

        var settings = new Dictionary<string, JsonElement>();
        if (!string.IsNullOrEmpty(user))
            settings["username"] = JsonSerializer.SerializeToElement(user);
        if (!string.IsNullOrEmpty(domain))
            settings["domain"] = JsonSerializer.SerializeToElement(domain);

        var hostDisplay = host.Contains(':') ? $"[{host}]" : host;
        var userPrefix  = domain is not null ? $"{domain}\\{user}@" : user is not null ? $"{user}@" : "";
        var portSuffix  = defaultPort == 0 || port != defaultPort ? $":{port}" : "";
        var label       = $"{userPrefix}{hostDisplay}{portSuffix}";

        return new QuickConnectParseResult(
            new ConnectionProfile
            {
                Name       = label,
                ProtocolId = protocolId,
                Host       = host,
                Port       = port,
                Settings   = settings,
            },
            Error: null);
    }
}
