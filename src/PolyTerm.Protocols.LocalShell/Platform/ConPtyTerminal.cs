using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace PolyTerm.Protocols.LocalShell.Platform;

/// <summary>
/// Windows ConPTY implementation.
/// Requires Windows 10 1809+ (build 17763).
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class ConPtyTerminal : IPseudoTerminal
{
    private static readonly TimeSpan s_startLimit = TimeSpan.FromSeconds(10);

    // As long as Windows gives a program to end after telling it that its console is closing.
    private static readonly TimeSpan s_endLimit = TimeSpan.FromSeconds(5);

    private readonly ConsoleLayer _layer;
    private readonly ILogger _logger;
    private readonly AnonymousPipeServerStream _inputRead;
    private readonly AnonymousPipeClientStream _inputWrite;
    private readonly AnonymousPipeServerStream _outputWrite;
    private readonly AnonymousPipeClientStream _outputRead;
    private readonly nint _pty;
    private readonly nint _procInfo;
    private readonly SafeProcessHandle? _shell; // a copy of _procInfo that stays open until the shell has ended
    private readonly Task _processExited;
    private volatile bool _disposed;

    /// <inheritdoc/>
    public Stream Input => _inputWrite;

    /// <inheritdoc/>
    public Stream Output => _outputRead;

    /// <summary>
    /// Starts <paramref name="shell"/> in the console layer that ships beside PolyTerm, or in the one built into Windows
    /// if that one doesn't work here, for example where a computer's policy blocks programs it doesn't know (issue #884).
    /// </summary>
    /// <param name="shipped">The one that ships beside PolyTerm: <see cref="ConsoleLayer.Shipped"/>, except in tests.</param>
    public static ConPtyTerminal Start(
        string shell, string? arguments, string? workingDir, int cols, int rows, ILogger logger, ConsoleLayer? shipped)
    {
        Exception? problem = null;
        if (shipped is { HasFailed: false })
        {
            try
            {
                return Start(shipped);
            }
            catch (Exception ex)
            {
                problem = ex;
            }
        }

        // If the shell itself can't start, this fails too, and the layer isn't to blame.
        var terminal = Start(ConsoleLayer.BuiltIn);
        if (problem is not null)
        {
            shipped!.HasFailed = true;
            logger.LogWarning(problem, "{Layer} console layer doesn't work here. Local shells use {Other} until PolyTerm restarts.",
                shipped.Name, ConsoleLayer.BuiltIn.Name);
        }
        return terminal;

        ConPtyTerminal Start(ConsoleLayer layer)
        {
            var started = new ConPtyTerminal(layer, shell, arguments, workingDir, cols, rows, logger);
            logger.LogDebug("The shell runs in {Layer} console layer.", layer.Name);
            return started;
        }
    }

    /// <summary>Creates the ConPTY, starts <paramref name="shell"/> with <paramref name="arguments"/> inside it, and begins tracking process exit.</summary>
    private ConPtyTerminal(
        ConsoleLayer layer, string shell, string? arguments, string? workingDir, int cols, int rows, ILogger logger)
    {
        _layer = layer;
        _logger = logger;

        // NOTE: do not call DisposeLocalCopyOfClientHandle() here — AnonymousPipeClientStream's
        // constructor adopts the exact SafeHandle object returned by ClientSafePipeHandle (no
        // duplication) for this same-process usage, so disposing the server's "local copy" also
        // disposes the client stream's handle, guaranteeing an ObjectDisposedException on the
        // very first read/write. Confirmed by direct reproduction — see PR discussion.
        _inputRead   = new AnonymousPipeServerStream(PipeDirection.In,  HandleInheritability.Inheritable);
        _inputWrite  = new AnonymousPipeClientStream(PipeDirection.Out, _inputRead.ClientSafePipeHandle);

        _outputWrite = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        _outputRead  = new AnonymousPipeClientStream(PipeDirection.In,  _outputWrite.ClientSafePipeHandle);

        try
        {
            Marshal.ThrowExceptionForHR(layer.Create(cols, rows,
                _inputRead.SafePipeHandle.DangerousGetHandle(),
                _outputWrite.SafePipeHandle.DangerousGetHandle(),
                out _pty));
            _procInfo = NativeMethods.StartProcessInPseudoConsole(shell, arguments, workingDir, _pty);
        }
        catch
        {
            if (_pty != 0) layer.Close(_pty);
            _inputWrite.Dispose();
            _outputRead.Dispose();
            _inputRead.Dispose();
            _outputWrite.Dispose();
            throw;
        }

        // Per Microsoft's documented ConPTY sample ("Creating a Pseudoconsole session"): once the
        // child is created, the PTY-side handles we passed to CreatePseudoConsole should be closed
        // on our side, decreasing the reference count so I/O can properly detect a broken channel
        // once the pseudoconsole closes its own copy. Only the raw SafePipeHandle is closed here,
        // not the full AnonymousPipeServerStream (not _inputRead.Dispose()/_outputWrite.Dispose())
        // - per this class's own note above on ClientSafePipeHandle sharing, disposing the full
        // stream also tears down its internally-tracked "local copy of the client handle", which
        // is the exact same SafeHandle object _inputWrite/_outputRead adopted, killing our own
        // read/write handles.
        _inputRead.SafePipeHandle.Dispose();
        _outputWrite.SafePipeHandle.Dispose();

        if (layer != ConsoleLayer.BuiltIn && !HasLayerStarted())
        {
            _ = NativeMethods.TerminateProcess(_procInfo, 1);
            Dispose();
            throw new IOException("The console layer ended as soon as it had started, or never answered.");
        }

        var shellHandle = _shell = NativeMethods.CopyProcessHandle(_procInfo);
        _processExited = Task.Run(() =>
        {
            _ = NativeMethods.WaitForSingleObject(shellHandle, 0xFFFFFFFF /*INFINITE*/);
        });
    }

    /// <summary>
    /// Ends the shell if closing its console doesn't. A shell that hasn't attached to the console yet isn't told that it
    /// closed, and would wait for it forever (issue #903).
    /// </summary>
    private async Task EndShellAsync(SafeProcessHandle shell)
    {
        await Task.WhenAny(_processExited, Task.Delay(s_endLimit)).ConfigureAwait(false);
        if (!_processExited.IsCompleted)
        {
            _logger.LogDebug("The shell didn't end with its console, so it's being stopped.");
            _ = NativeMethods.TerminateProcess(shell, 1);
            await _processExited.ConfigureAwait(false);
        }
        shell.Dispose();
    }

    /// <summary>
    /// Waits for the layer's first output, an escape sequence it sends before anything of the shell's. False if it ended
    /// instead, which can take seconds on a busy computer, or says nothing for longer than that. Nothing may be reading the output yet: looking into a pipe waits for a read that's under way.
    /// </summary>
    private bool HasLayerStarted()
    {
        for (var waited = Stopwatch.StartNew(); waited.Elapsed < s_startLimit; Thread.Sleep(5))
        {
            if (!NativeMethods.PeekNamedPipe(_outputRead.SafePipeHandle, out var first, 1, out var read, 0, 0)) return false;
            if (read > 0 && first == 0x1B) return true;
        }
        return false;
    }

    /// <summary>
    /// The layer keeps running after its shell has ended, until <see cref="Dispose"/>. So if its output ends before that,
    /// the layer itself did, and took the shell with it.
    /// </summary>
    public void OutputEnded()
    {
        if (_disposed || _layer == ConsoleLayer.BuiltIn || _layer.HasFailed) return;
        _layer.HasFailed = true;
        _logger.LogWarning("{Layer} console layer ended by itself. New local shells use {Other} until PolyTerm restarts.",
            _layer.Name, ConsoleLayer.BuiltIn.Name);
    }

    /// <inheritdoc/>
    public void Resize(int cols, int rows)
    {
        _layer.Resize(_pty, cols, rows);
    }

    /// <inheritdoc/>
    public Task WaitForExitAsync(CancellationToken ct) => _processExited.WaitAsync(ct);

    /// <summary>Closes the pseudo-console handle, the hosted process's own handle, and disposes the pipe streams. Safe to call more than once.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_shell is not null) _ = EndShellAsync(_shell);
        _layer.Close(_pty);
        // A real, confirmed leak until this line: pi.hProcess (the hosted shell process's own kernel
        // HANDLE, captured into _procInfo by StartProcessInPseudoConsole) was never closed anywhere —
        // a bare nint field gets no automatic cleanup the way a SafeHandle would. Found auditing this
        // class's disposal path for issue #2 (the intermittent STATUS_DLL_INIT_FAILED crash) - this
        // leaks a *process* handle specifically, a different (much larger) kernel resource than the
        // desktop heap that issue's own leading theory points at, so fixing this alone likely doesn't
        // fix that crash, but it's a real bug regardless: every local-shell tab opened and closed
        // during one PolyTerm.exe run leaked one handle, for the process's entire remaining lifetime.
        // Verified directly, not assumed: Process.GetCurrentProcess().HandleCount grew by exactly 15
        // for 15 create+dispose cycles with this line removed (a precise 1:1 leak), and stayed flat
        // with it restored. Deliberately not a permanent xunit test - a global process-handle-count
        // delta is inherently contaminated by whatever else is running concurrently in the same
        // process, and this project's test suite parallelizes across ~175 other tests in this same
        // assembly (confirmed: this exact check passed 4/4 in isolation, then failed under a full
        // suite run with unrelated growth from other tests). Matches this file's own established
        // precedent for this category of check - the original STATUS_DLL_INIT_FAILED investigation
        // (see issue #2) used a throwaway isolated standalone harness for the same reason, not a
        // permanent CI-integrated test.
        NativeMethods.CloseHandle(_procInfo);
        _inputWrite.Dispose();
        _outputRead.Dispose();
        // _inputRead/_outputWrite's own SafePipeHandle is already closed in the constructor right
        // after StartProcessInPseudoConsole succeeds (see the comment there) - disposing the streams
        // themselves here is still safe (SafeHandle.Dispose is idempotent) and keeps their managed
        // state consistent.
        _inputRead.Dispose();
        _outputWrite.Dispose();
    }

    private static class NativeMethods
    {
        [DllImport("kernel32", SetLastError = true)]
        public static extern uint WaitForSingleObject(SafeProcessHandle hHandle, uint dwMilliseconds);

        public static SafeProcessHandle CopyProcessHandle(nint process)
        {
            const uint DUPLICATE_SAME_ACCESS = 2;
            var self = GetCurrentProcess();
            return DuplicateHandle(self, process, self, out var copy, 0, false, DUPLICATE_SAME_ACCESS)
                ? copy
                : throw new Win32Exception(Marshal.GetLastPInvokeError(), "DuplicateHandle failed.");
        }

        [DllImport("kernel32")]
        private static extern nint GetCurrentProcess();

        [DllImport("kernel32", SetLastError = true)]
        private static extern bool DuplicateHandle(nint hSourceProcessHandle, nint hSourceHandle, nint hTargetProcessHandle,
            out SafeProcessHandle lpTargetHandle, uint dwDesiredAccess, bool bInheritHandle, uint dwOptions);

        public static nint StartProcessInPseudoConsole(string shell, string? arguments, string? workingDir, nint hPC)
        {
            // Use PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE via extended startup info
            const int EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
            const int PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = 0x00020016;

            var attrListSize = nint.Zero;
            InitializeProcThreadAttributeList(nint.Zero, 1, 0, ref attrListSize);
            var attrList = Marshal.AllocHGlobal(attrListSize);

            try
            {
                if (!InitializeProcThreadAttributeList(attrList, 1, 0, ref attrListSize))
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "InitializeProcThreadAttributeList failed.");

                // hPC is passed BY VALUE here, not by ref - this is the pseudoconsole HANDLE itself,
                // not a pointer to a variable holding it, matching Microsoft's own C sample exactly
                // ("UpdateProcThreadAttribute(..., hpc, sizeof(hpc), ...)", not "&hpc"). This was
                // previously `ref hpcVal` (a pointer to a local copy), which is wrong: this specific
                // attribute's lpValue slot is documented to be read again later, when CreateProcess
                // itself processes the attribute list - so the attribute list ends up holding the
                // ADDRESS of a stack-local variable rather than the handle value. Whether that stale
                // address still happens to contain the right bits by the time CreateProcess reads it
                // depends entirely on what the JIT does with that stack slot/register in between,
                // which is exactly why this bug was intermittent (see issue #2's own "intermittent
                // STATUS_DLL_INIT_FAILED" report) and why extracting this logic into this very method
                // made it fail consistently instead of by chance succeeding - confirmed by direct A/B
                // repro (see issue #23): the `ref` version crashed the hosted process at 0ms with
                // STATUS_DLL_INIT_FAILED (0xC0000142) every time once isolated in its own method;
                // switching to passing hPC by value fixed it immediately, with the shell producing
                // real output right away.
                if (!UpdateProcThreadAttribute(attrList, 0, (nint)PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE, hPC, (nint)nint.Size, nint.Zero, nint.Zero))
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "UpdateProcThreadAttribute failed.");

                // STARTF_USESTDHANDLES with all three hStd* left null (issue #299). Without it, a
                // console child started into a pseudoconsole can still pick up the PARENT's standard
                // handles when those are redirected (a pipe or file, not a console): the shell's
                // output then lands on the parent's stdout instead of the pseudoconsole. In an xUnit v3
                // test process that stdout carries the test results, so the leak dropped a result (the
                // same failure as #223); #276 saw the PowerShell banner leak the same way. Null handles
                // here make the child use the pseudoconsole for all three.
                const int STARTF_USESTDHANDLES = 0x00000100;
                var si = new STARTUPINFOEX
                {
                    StartupInfo = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFOEX>(), dwFlags = STARTF_USESTDHANDLES },
                    lpAttributeList = attrList,
                };

                if (!CreateProcess(null, ShellCommand.ToCommandLine(shell, arguments), nint.Zero, nint.Zero, false,
                        EXTENDED_STARTUPINFO_PRESENT, nint.Zero, workingDir,
                        ref si, out var pi))
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), $"Failed to start '{shell}'.");

                CloseHandle(pi.hThread);
                return pi.hProcess;
            }
            finally
            {
                Marshal.FreeHGlobal(attrList);
            }
        }

        [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CreateProcess(string? lpApplicationName, string lpCommandLine,
            nint lpProcessAttributes, nint lpThreadAttributes, bool bInheritHandles,
            int dwCreationFlags, nint lpEnvironment, string? lpCurrentDirectory,
            ref STARTUPINFOEX lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("kernel32", SetLastError = true)]
        private static extern bool InitializeProcThreadAttributeList(nint lpAttributeList, int dwAttributeCount, int dwFlags, ref nint lpSize);

        [DllImport("kernel32", SetLastError = true)]
        private static extern bool UpdateProcThreadAttribute(nint lpAttributeList, uint dwFlags, nint Attribute, nint lpValue, nint cbSize, nint lpPreviousValue, nint lpReturnSize);

        [DllImport("kernel32")]
        public static extern bool CloseHandle(nint hObject);

        [DllImport("kernel32")]
        public static extern bool TerminateProcess(nint hProcess, uint uExitCode);

        [DllImport("kernel32")]
        public static extern bool TerminateProcess(SafeProcessHandle hProcess, uint uExitCode);

        [DllImport("kernel32")]
        public static extern bool PeekNamedPipe(Microsoft.Win32.SafeHandles.SafePipeHandle hNamedPipe, out byte lpBuffer,
            uint nBufferSize, out uint lpBytesRead, nint lpTotalBytesAvail, nint lpBytesLeftThisMessage);

        [StructLayout(LayoutKind.Sequential)]
        private struct STARTUPINFO { public int cb; private nint _reserved1; private nint _desktop; private nint _title; private int _x, _y, _xSize, _ySize, _xCountChars, _yCountChars, _fillAttribute; public int dwFlags; private short _showWindow, _reserved2; private nint _reserved3; private nint _hStdInput, _hStdOutput, _hStdError; }
        [StructLayout(LayoutKind.Sequential)]
        private struct STARTUPINFOEX { public STARTUPINFO StartupInfo; public nint lpAttributeList; }
        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION { public nint hProcess; public nint hThread; public int dwProcessId; public int dwThreadId; }
    }
}
