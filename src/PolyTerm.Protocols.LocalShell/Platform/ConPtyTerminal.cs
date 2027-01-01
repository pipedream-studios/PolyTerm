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
    private readonly ManualResetEvent _closing = new(false); // not disposed: the shell's thread may still be waiting on it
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

        // Don't call DisposeLocalCopyOfClientHandle() on these: the client stream uses the very SafeHandle
        // that ClientSafePipeHandle returns, not a copy, so its first read or write would throw.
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

        // As in Microsoft's ConPTY sample: once the child is created, close our copies of the pseudoconsole's
        // ends, so that our reads end when it closes its own. Only the handles, not the whole streams:
        // disposing those would also dispose the handles _inputWrite and _outputRead use (see above).
        _inputRead.SafePipeHandle.Dispose();
        _outputWrite.SafePipeHandle.Dispose();

        if (layer != ConsoleLayer.BuiltIn && !HasLayerStarted())
        {
            _ = NativeMethods.TerminateProcess(_procInfo, 1);
            Dispose();
            throw new IOException("The console layer ended as soon as it had started, or never answered.");
        }

        // A copy of the handle, because Dispose closes ours. And a thread of its own, because it's blocked for as long as
        // the shell runs: a few of those take every thread of the thread pool, which then ends closed shells far too
        // late (issue #921).
        var shellHandle = NativeMethods.CopyProcessHandle(_procInfo);
        _processExited = Task.Factory.StartNew(() => WaitForShell(shellHandle),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>
    /// Waits for the shell to end, and ends it if closing its console doesn't. A shell that hasn't attached to the console
    /// yet isn't told that it closed, and would wait for it forever (issue #903).
    /// </summary>
    private void WaitForShell(SafeProcessHandle shell)
    {
        using (shell)
        using (var ended = new ProcessWaitHandle(shell))
        {
            if (WaitHandle.WaitAny([ended, _closing]) == 0 || ended.WaitOne(s_endLimit)) return;

            _logger.LogDebug("The shell didn't end with its console, so it's being stopped.");
            if (!NativeMethods.TerminateProcess(shell, 1))
                _logger.LogDebug("Stopping the shell failed with error {Error}.", Marshal.GetLastPInvokeError());
            ended.WaitOne();
        }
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
        _closing.Set();
        _layer.Close(_pty);
        // A plain nint, so nothing else closes it. No test covers this: other tests running at the same time
        // change the process's handle count too.
        NativeMethods.CloseHandle(_procInfo);
        _inputWrite.Dispose();
        _outputRead.Dispose();
        // The constructor closed these two's handles already. Disposing them again is safe.
        _inputRead.Dispose();
        _outputWrite.Dispose();
    }

    /// <summary>Lets .NET wait for a process by its handle, which stays the caller's to close.</summary>
    private sealed class ProcessWaitHandle : WaitHandle
    {
        public ProcessWaitHandle(SafeProcessHandle process) =>
            SafeWaitHandle = new SafeWaitHandle(process.DangerousGetHandle(), ownsHandle: false);
    }

    private static class NativeMethods
    {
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

                // hPC goes in by value, as in Microsoft's C sample: the handle itself, not a pointer to it.
                // The attribute list keeps what it's given until CreateProcess reads it, so the address of
                // a local would be stale by then, and the shell would fail to start with
                // STATUS_DLL_INIT_FAILED, but only sometimes (issues #2 and #23).
                if (!UpdateProcThreadAttribute(attrList, 0, (nint)PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE, hPC, (nint)nint.Size, nint.Zero, nint.Zero))
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "UpdateProcThreadAttribute failed.");

                // STARTF_USESTDHANDLES with all three hStd* left null (issue #299). Without it, a
                // console child started into a pseudoconsole can still pick up the PARENT's standard
                // handles when those are redirected (a pipe or file, not a console): the shell's
                // output then lands on the parent's stdout instead of the pseudoconsole. Null handles here
                // make the child use the pseudoconsole for all three.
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

        [DllImport("kernel32", SetLastError = true)]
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
