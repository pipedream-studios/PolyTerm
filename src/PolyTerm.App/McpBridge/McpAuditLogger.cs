using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PolyTerm.App.McpBridge;

/// <summary>
/// The record of what MCP clients did (spec §4.7 design rule 5), as JSON lines in <c>mcp-audit.log</c> in the app's
/// config directory, separate from the app log. Each call has an entry when it starts, with what was asked, and one
/// when it ends, with how that went, so that a crash in between leaves a trace (issue #831). Both have the same
/// <c>call</c>. It holds no session output, and what seems to be a secret is left out (see
/// <see cref="McpCallSecrets"/>).
/// <list type="bullet">
/// <item>Only the user can read it, on macOS and Linux. On Windows the config directory sees to that.</item>
/// <item>At <see cref="MaxFileBytes"/>, or when its first entry is older than <see cref="MaxFileAge"/>, it's renamed to
/// <c>mcp-audit-&lt;date&gt;.log</c> and a new one is started. The renamed ones are deleted once they haven't been written
/// for <see cref="MaxAge"/>, and the oldest sooner to keep all of it under <see cref="MaxTotalBytes"/>.</item>
/// <item>Nothing here throws: a failure to write it must not break the call it's recording.</item>
/// </list>
/// </summary>
internal sealed class McpAuditLogger
{
    internal const long MaxFileBytes = 10 * 1024 * 1024;
    internal const long MaxTotalBytes = 100 * 1024 * 1024;
    internal static readonly TimeSpan MaxFileAge = TimeSpan.FromDays(30);
    internal static readonly TimeSpan MaxAge = TimeSpan.FromDays(365);

    // Another copy of the app may be writing to the same file, which locks it for that moment.
    private const int WriteAttempts = 20;
    private static readonly TimeSpan WriteRetryDelay = TimeSpan.FromMilliseconds(10);

    private readonly string _path;
    private readonly TimeProvider _time;
    private readonly long _maxFileBytes;
    private readonly long _maxTotalBytes;
    private readonly object _lock = new();
    private bool _prepared;
    private DateTimeOffset _nextAgeCheck = DateTimeOffset.MinValue;

    /// <param name="path">Defaults to <c>mcp-audit.log</c> in the app's config directory. Tests give their own.</param>
    /// <param name="time">For tests.</param>
    /// <param name="maxFileBytes">For tests.</param>
    /// <param name="maxTotalBytes">For tests.</param>
    public McpAuditLogger(string? path = null, TimeProvider? time = null, long maxFileBytes = MaxFileBytes, long maxTotalBytes = MaxTotalBytes)
    {
        _path = path ?? Path.Combine(AppPaths.ConfigDirectory, "mcp-audit.log");
        _time = time ?? TimeProvider.System;
        _maxFileBytes = maxFileBytes;
        _maxTotalBytes = maxTotalBytes;
    }

    /// <summary>Writes the entry for a call that starts now. Its <see cref="McpAuditCall.End"/> writes the other one.</summary>
    public McpAuditCall Begin(string tool, string? sessionId, string? profile, string detail) =>
        Begin(new McpAuditCall(this, tool, sessionId, profile), detail);

    /// <summary>As above, for a call with parameters, of which <paramref name="secrets"/> leaves the secrets out.</summary>
    public McpAuditCall Begin(PendingCall call, McpCallSecrets secrets) =>
        Begin(new McpAuditCall(this, call.Method, call.SessionId, call.Profile, secrets), secrets.Detail);

    private McpAuditCall Begin(McpAuditCall call, string detail)
    {
        Write(new { timestamp = Now(), @event = "start", call = call.Id, tool = call.Tool, session_id = call.SessionId, profile = call.Profile, detail });
        return call;
    }

    /// <summary>Writes both entries at once, for something that is already over.</summary>
    public void Record(string tool, string? sessionId, string? profile, string detail, bool success, string? error = null) =>
        Begin(tool, sessionId, profile, detail).End(success, error);

    /// <summary>As above, for a call that wasn't run.</summary>
    public void Record(PendingCall call, McpCallSecrets secrets, string error) => Begin(call, secrets).End(success: false, error);

    internal void WriteEnd(McpAuditCall call, bool success, string? error) => Write(new
    {
        timestamp  = Now(),
        @event     = "end",
        call       = call.Id,
        tool       = call.Tool,
        session_id = call.SessionId,
        profile    = call.Profile,
        success,
        error,
        approval   = call.Approval is { } a ? new { allowed = a.Allowed, policy = a.Policy, decided_by = a.DecidedBy } : null,
        exit_code  = call.Command?.ExitCode,
        timed_out  = call.Command?.TimedOut,
        interrupted = call.Command?.Interrupted,
    });

    private string Now() => _time.GetUtcNow().ToString("o", CultureInfo.InvariantCulture);

    private void Write(object entry)
    {
        try
        {
            var line = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entry) + Environment.NewLine);
            lock (_lock)
            {
                Prepare();
                Append(line);
            }
        }
        catch { /* best effort, see the summary */ }
    }

    private void Append(byte[] line)
    {
        // Read keeps other writers out on Windows, and lets someone have the log open. Elsewhere it's only a shared lock,
        // under which two copies of the app would write over each other, and None doesn't affect other programs.
        var options = new FileStreamOptions { Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.Read };
        if (!OperatingSystem.IsWindows())
        {
            options.Share = FileShare.None;
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var file = new FileStream(_path, options);
                file.Write(line);
                return;
            }
            catch (IOException ex) when (attempt < WriteAttempts && ex is not (DirectoryNotFoundException or PathTooLongException))
            {
                Thread.Sleep(WriteRetryDelay);
            }
        }
    }

    // ── Keeping it private and small ────────────────────────────────────────

    /// <summary>Starts a new file if it's time to. Whatever fails here, the entry is still written.</summary>
    private void Prepare()
    {
        try
        {
            var file = new FileInfo(_path);
            if (!_prepared && file.Exists && !OperatingSystem.IsWindows())
                file.UnixFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite; // versions up to 1.7.0 made it with the default permissions

            var rolled = file.Exists && file.Length > 0 && (file.Length >= _maxFileBytes || IsOld(file)) && TryRoll(file);
            if (rolled || !_prepared)
                DeleteOld();
        }
        catch { /* best effort */ }
        _prepared = true;
    }

    /// <summary>Whether its first entry is too old. Checked once an hour, as it means reading the file.</summary>
    private bool IsOld(FileInfo file)
    {
        var now = _time.GetUtcNow();
        if (now < _nextAgeCheck) return false;
        _nextAgeCheck = now + TimeSpan.FromHours(1);

        try
        {
            using var reader = new StreamReader(new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            using var first = JsonDocument.Parse(reader.ReadLine() ?? "");
            return now - first.RootElement.GetProperty("timestamp").GetDateTimeOffset() > MaxFileAge;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return false; // not ours to judge; its size still counts
        }
    }

    private bool TryRoll(FileInfo file)
    {
        var stamp = _time.GetUtcNow().ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
        try { File.Move(file.FullName, Path.Combine(file.DirectoryName!, $"{Path.GetFileNameWithoutExtension(_path)}-{stamp}.log")); }
        catch (IOException) { return false; } // open in another copy of the app, which Windows refuses. The next entry tries again
        _nextAgeCheck = DateTimeOffset.MinValue;
        return true;
    }

    private void DeleteOld()
    {
        var full = Path.GetFullPath(_path);
        var ours = new Regex($@"\A{Regex.Escape(Path.GetFileNameWithoutExtension(full))}-[0-9]{{8}}-[0-9]{{9}}\.log\z", RegexOptions.CultureInvariant);
        var left = _maxTotalBytes - _maxFileBytes; // room for the current one to fill up
        foreach (var file in new DirectoryInfo(Path.GetDirectoryName(full)!).EnumerateFiles().Where(f => ours.IsMatch(f.Name)).OrderByDescending(f => f.Name, StringComparer.Ordinal).ToList())
        {
            try
            {
                left -= file.Length;
                if (left < 0 || _time.GetUtcNow() - file.LastWriteTimeUtc > MaxAge)
                    file.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* gone already, or in use */ }
        }
    }
}
