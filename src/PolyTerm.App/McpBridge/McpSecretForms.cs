using System.Text.RegularExpressions;

namespace PolyTerm.App.McpBridge;

/// <summary>
/// Recognises secrets by how they're written, for the audit log (issue #831): <c>PGPASSWORD=…</c>, <c>user:…@host</c>,
/// private keys and the like. It can't know them all. The patterns can't backtrack, so that no text takes long to check.
/// </summary>
internal static class McpSecretForms
{
    // A value that is quoted, quoted within a quoted string, or a word. "$" first would be a variable, which is no secret.
    private const string Value = """(?:\\"(?<s>[^"\\\r\n]+)\\"|"(?<s>(?:\\.|[^"\\\r\n])+)"|'(?<s>[^'\r\n]+)'|(?<s>[^\s"'`;&|<>(){}\[\]$=\\-][^\s"'`;&|<>()]*))""";
    private const string SameCommand = @"\b[^|;&\r\n]*?\s";

    private static readonly Regex[] Forms =
    [
        Form(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY(?: BLOCK)?-----(?<s>[\s\S]*?)(?:-----END|\z)"),
        Form("""[a-z][a-z0-9+.-]*://[^\s/:@'"]*:(?<s>[^\s/@'"]+)@"""),
        Form("""authorization['"\\]*\s*[:=]\s*['"\\]*(?:basic|bearer|digest|token)\s+(?<s>[^\s'"\\]+)"""),

        // password=…, "api_key": "…", #password').value = '…'
        Form("""(?:password|passwd|passphrase|passcode|passwort|secret|token|credential|api[-_]?key|access[-_]?key|private[-_]?key|_pwd|dbpwd|userpwd|;\s*pwd|_pass|_pw)[\w-]*[\\'"\])]*(?:\.value)?\s*[=:]\s*""" + Value),
        Form(@"(?:^|\s)--?(?:password|passwd|passphrase|pass|secret|token|api-?key|secret-?key|access-?token|auth-?token)\s+" + Value),

        Form(@"\bsshpass\s+(?:-[a-z]+\s+)*?-p\s*" + Value),
        Form(@"\b(?:mysql|mysqldump|mysqladmin|mariadb|mariadb-dump|mariadb-admin)" + SameCommand + "-p" + Value),
        Form(@"\b(?:docker|podman|helm|oc|az)" + SameCommand + "login" + SameCommand + @"-p\s+" + Value),
        Form(@"\bcurl" + SameCommand + """(?:-u|--user|--proxy-user)[\s=]*["']?[^\s:"']*:(?<s>[^\s"']+)"""),
        Form(@"freerdp[0-9]*" + SameCommand + "/p:" + Value),
        Form(@"\bnet\s+user\s+[^\s/]+\s+(?<s>[^\s/*]\S*)"),
        Form(@"\bConvertTo-SecureString\s+(?:-String\s+)?" + Value),

        // echo … | sudo -S, and sudo -S … <<< …
        Form("""\b(?:echo|printf|Write-Output)\s+(?:-[a-z]+\s+|["']%s(?:\\n)?["']\s+)*""" + Value + @"\s*\|[^|;&\r\n]*(?:\s-[a-z]*S\b|-stdin\b|\bchpasswd\b)", ignoreCase: false),
        Form(@"\bsudo" + SameCommand + @"-[a-z]*S\b[^|;&\r\n]*<<<\s*" + Value, ignoreCase: false),

        // Tokens with a form of their own
        Form(@"\b(?<s>gh[pousr]_[a-z0-9]{20,}|github_pat_\w{20,}|glpat-[\w-]{16,}|xox[abeoprs]-[\w-]{10,}|sk-[\w-]{20,}|[rs]k_(?:live|test)_\w{10,}|AIza[\w-]{30,}|npm_\w{30,}|hv[sb]\.[\w-]{20,}|eyJ[\w-]{10,}\.[\w-]{10,}\.[\w-]*)"),
    ];

    private static readonly Regex NotASecret = Form(
        @"^(?:\$\w+|\$\{[^}]*\}|\$\([^)]*\)|\$env:\w+|%\w+%|\{\{.*\}\}|true|false|null|none|undefined|string)$");

    // The end of the line, as the terminal shows it: "[sudo] password for jo: ", "Enter passphrase for key '/x': ".
    // Some show a star for each key, and the rest of the password may come in another call.
    private static readonly Regex Prompt = Form(
        "(?:password|passphrase|passcode|passwort|kennwort|mot de passe|contraseña|senha|wachtwoord|lösenord|adgangskode|passord|salasana|hasło|heslo|parola|пароль|密码|密碼|パスワード|암호" +
        @"|\bPIN\b|\bOTP\b|one-time|verification code|secret|\btoken\b)[^:：]*(?:'[^']*'[^:：]*)?[:：]\s*[*•●]*\s*$");

    /// <summary>Where <paramref name="text"/> has something that looks like a secret.</summary>
    public static IEnumerable<(int Start, int Length)> Find(string text) =>
        from form in Forms
        from Match match in form.Matches(text)
        let secret = match.Groups["s"]
        where secret.Length > 0 && !NotASecret.IsMatch(secret.Value)
        select (secret.Index, secret.Length);

    /// <summary>Whether a terminal whose last line this is seems to be asking for a password.</summary>
    public static bool IsPasswordPrompt(string? line) => line is { Length: <= 300 } && Prompt.IsMatch(line);

    private static Regex Form(string pattern, bool ignoreCase = true) =>
        new(pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None));
}
