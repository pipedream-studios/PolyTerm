using System.Text;
using System.Text.Json;
using PolyTerm.App.McpBridge.Approval;
using PolyTerm.Engine;

namespace PolyTerm.App.McpBridge.Tools;

/// <summary>The <c>sftp_*</c> tools, for any session with a <see cref="IProtocolSession.FileTransfer"/> channel.</summary>
internal sealed class McpSftpTools(McpSessionTracker tracker, McpApprovalCheck approvals)
{
    public async Task<object> SftpListAsync(JsonElement @params, CancellationToken ct)
    {
        var sessionId = SessionIdParam.Get(@params);
        var path      = @params.TryGetProperty("path", out var p) ? p.GetString()! : "/";

        var entry = tracker.GetEntry(sessionId);
        if (entry.Session.FileTransfer is null)
            throw new InvalidOperationException("Session has no SFTP channel.");

        var entries = await entry.Session.FileTransfer.ListAsync(path, ct).ConfigureAwait(false);
        return new
        {
            path,
            entries = entries.Select(e => new
            {
                name     = e.Name,
                path     = e.FullPath,
                is_dir   = e.IsDirectory,
                size     = e.Size,
                modified = e.LastModified.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
            }).ToArray(),
        };
    }

    public async Task<object> SftpReadAsync(JsonElement @params, CancellationToken ct)
    {
        var sessionId = SessionIdParam.Get(@params);
        var path      = @params.GetProperty("path").GetString()!;

        var entry = tracker.GetEntry(sessionId);
        if (entry.Session.FileTransfer is null)
            throw new InvalidOperationException("Session has no SFTP channel.");

        using var ms = new MemoryStream();
        await entry.Session.FileTransfer.DownloadAsync(path, ms, null, ct).ConfigureAwait(false);

        if (ms.Length > 200_000)
            throw new InvalidOperationException(
                $"File is {ms.Length:N0} bytes — too large for sftp_read (max 200 KB). Download it instead.");

        string text;
        try   { text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(ms.ToArray()); }
        catch { throw new InvalidOperationException($"'{path}' contains non-UTF-8 bytes — it is likely a binary file."); }

        return new { path, text, size = ms.Length };
    }

    public async Task<object> SftpWriteAsync(JsonElement @params, CancellationToken callCt, CancellationToken shutdownCt)
    {
        var sessionId = SessionIdParam.Get(@params);
        var path      = @params.GetProperty("path").GetString()!;
        var content   = @params.GetProperty("content").GetString()!;

        var entry = tracker.GetEntry(sessionId);
        if (entry.Session.FileTransfer is null)
            throw new InvalidOperationException("Session has no SFTP channel.");

        var approval = await approvals.CheckAsync(McpAction.SftpWrite, entry, PromptText.ForFile(path, content), callCt).ConfigureAwait(false);
        callCt.ThrowIfCancellationRequested();

        // Once the upload starts, let it finish rather than risking a partial remote file (issue #423).
        var bytes = new UTF8Encoding(false).GetBytes(content);
        using var ms = new MemoryStream(bytes);
        await entry.Session.FileTransfer.UploadAsync(ms, path, null, shutdownCt).ConfigureAwait(false);

        return new { path, bytes_written = bytes.Length, approval = approval.ToResponse() };
    }

    public async Task<object> SftpDeleteAsync(JsonElement @params, CancellationToken callCt, CancellationToken shutdownCt)
    {
        var sessionId = SessionIdParam.Get(@params);
        var path      = @params.GetProperty("path").GetString()!;

        var entry = tracker.GetEntry(sessionId);
        if (entry.Session.FileTransfer is null)
            throw new InvalidOperationException("Session has no SFTP channel.");

        var approval = await approvals.CheckAsync(McpAction.SftpDelete, entry, $"delete {PromptText.OnOneLine(path)}", callCt).ConfigureAwait(false);
        callCt.ThrowIfCancellationRequested();

        await entry.Session.FileTransfer.DeleteAsync(path, shutdownCt).ConfigureAwait(false);

        return new { ok = true, path, approval = approval.ToResponse() };
    }

    public async Task<object> SftpRenameAsync(JsonElement @params, CancellationToken callCt, CancellationToken shutdownCt)
    {
        var sessionId   = SessionIdParam.Get(@params);
        var source      = @params.GetProperty("source").GetString()!;
        var destination = @params.GetProperty("destination").GetString()!;

        var entry = tracker.GetEntry(sessionId);
        if (entry.Session.FileTransfer is null)
            throw new InvalidOperationException("Session has no SFTP channel.");

        var approval = await approvals.CheckAsync(McpAction.SftpRename, entry, $"rename {PromptText.OnOneLine(source)} -> {PromptText.OnOneLine(destination)}", callCt).ConfigureAwait(false);
        callCt.ThrowIfCancellationRequested();

        await entry.Session.FileTransfer.RenameAsync(source, destination, shutdownCt).ConfigureAwait(false);

        return new { ok = true, source, destination, approval = approval.ToResponse() };
    }
}
