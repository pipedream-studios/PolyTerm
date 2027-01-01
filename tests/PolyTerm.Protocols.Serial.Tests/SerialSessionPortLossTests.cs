using System.IO.Ports;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.Protocols.Serial.Tests;

/// <summary>
/// A serial session whose port goes away under it must leave Connected (issue #91: unplugging a USB
/// adapter left the tab showing a live session). A pseudo-terminal stands in for the adapter: the
/// session opens the pty's secondary side as its port. Unplugging an adapter on macOS fails the
/// pending read with ENXIO (checked with a PL2303); <c>revoke(2)</c> on the secondary has the same
/// effect, while closing the primary side does not (the read just stays pending). Linux has no
/// <c>revoke</c>, so the port-loss test is macOS only; Windows has no pty a SerialPort can open.
/// </summary>
public sealed class SerialSessionPortLossTests
{
    private const string SkipReason = "needs a Unix pseudo-terminal to stand in for a serial adapter.";
    private const string RevokeSkipReason = "needs revoke(2) on a pseudo-terminal to stand in for an unplugged adapter; Linux has no revoke.";
    private const string LateWriteSkipReason = "needs a paused pseudo-terminal that still buffers a write, as macOS does.";

    private sealed class UnusedHostKeyPolicy : IHostKeyPolicy
    {
        public Task<HostKeyDecision> EvaluateAsync(HostKeyInfo key, CancellationToken ct = default) =>
            throw new InvalidOperationException("Serial sessions never evaluate a host key policy.");
    }

    [Fact]
    public async Task PortLost_WhileConnected_FaultsTheSession_AndReportsAFatalError()
    {
        if (!OperatingSystem.IsMacOS()) { Assert.Skip(RevokeSkipReason); return; }

        var primary = Pty.Open(out var secondaryPath);
        var session = NewSession(secondaryPath);
        try
        {
            var errors = new List<SessionErrorEventArgs>();
            var stateAtError = SessionState.Created;
            session.ErrorOccurred += (_, e) => { lock (errors) { errors.Add(e); stateAtError = session.State; } };
            var output = new StringBuilder();
            await session.ConnectAsync(TestContext.Current.CancellationToken);
            session.Terminal!.OutputReceived += (_, data) => { lock (output) output.Append(Encoding.ASCII.GetString(data.Span)); };

            // Data flows first, so the failure below is the port going away and not a port that never worked.
            Pty.Write(primary, "hello");
            (await WaitForAsync(() => { lock (output) return output.ToString().Contains("hello", StringComparison.Ordinal); }))
                .Should().BeTrue("bytes written to the pty's primary side should reach the session");

            Pty.Revoke(secondaryPath);

            (await WaitForAsync(() => session.State == SessionState.Faulted))
                .Should().BeTrue($"losing the port should fault the session, but it stayed {session.State}");
            lock (errors)
            {
                errors.Should().ContainSingle();
                errors[0].IsFatal.Should().BeTrue();
                errors[0].Exception.Message.Should().Contain(secondaryPath);
                stateAtError.Should().Be(SessionState.Connected,
                    "the app stops listening once the session has ended, so the reason has to come first (issue #889)");
            }
        }
        finally
        {
            Pty.Close(primary);
            await session.DisposeAsync();
        }
    }

    [Fact]
    public async Task Disconnect_ByTheUser_ClosesTheSession_WithoutAnError()
    {
        if (OperatingSystem.IsWindows()) { Assert.Skip(SkipReason); return; }

        var primary = Pty.Open(out var secondaryPath);
        var session = NewSession(secondaryPath);
        try
        {
            var errors = 0;
            session.ErrorOccurred += (_, _) => Interlocked.Increment(ref errors);
            await session.ConnectAsync(TestContext.Current.CancellationToken);
            session.Terminal!.OutputReceived += (_, _) => { };

            await session.DisconnectAsync(TestContext.Current.CancellationToken);
            await session.DisconnectAsync(TestContext.Current.CancellationToken);

            session.State.Should().Be(SessionState.Closed);
            await Task.Delay(200, TestContext.Current.CancellationToken); // let the cancelled read loop finish
            Volatile.Read(ref errors).Should().Be(0, "closing the port ourselves is not a failure");
        }
        finally
        {
            Pty.Close(primary);
            await session.DisposeAsync();
        }
    }

    /// <summary>
    /// Issue #342: with output held off by flow control, closing the port waited for it to drain, which
    /// never happened. XOFF from the primary side stands in for the device pausing us; a pty has no
    /// CTS line, so RTS/CTS can't be stalled this way.
    /// </summary>
    [Theory]
    [InlineData(5)]
    [InlineData(65536)]
    public async Task Disconnect_WhileTheDeviceHasPausedOutput_DoesNotHang(int bytes)
    {
        if (OperatingSystem.IsWindows()) { Assert.Skip(SkipReason); return; }

        var primary = Pty.Open(out var secondaryPath);
        var session = NewSession(secondaryPath, flowControl: "XOnXOff");
        try
        {
            await session.ConnectAsync(TestContext.Current.CancellationToken);
            session.Terminal!.OutputReceived += (_, _) => { };

            Pty.Write(primary, "\x13"); // XOFF
            await Task.Delay(300, TestContext.Current.CancellationToken); // let the tty act on it
            // Not awaited yet: a paused tty may buffer the bytes (macOS, for a small write) or leave
            // the write pending (Linux, or any write too big to buffer).
            var send = session.Terminal.SendInputAsync(new byte[bytes], TestContext.Current.CancellationToken).AsTask();

            // On another thread: a close that hangs blocks its caller, not just the returned task.
            var disconnect = Task.Run(() => session.DisconnectAsync(), TestContext.Current.CancellationToken);
            await disconnect.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            session.State.Should().Be(SessionState.Closed);
            // A write abandoned by the close ends without an error: nobody is left to handle one.
            await send.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        finally
        {
            // Closing the primary first also releases a close that is still stuck.
            Pty.Close(primary);
        }

        await session.DisposeAsync();
    }

    /// <summary>
    /// Issue #396: a write that lands just after the first discard has to be thrown away too, as a Linux
    /// serial driver's close waits (30 s by default) for output a paused device won't take.
    /// </summary>
    [Fact]
    public async Task Disconnect_WhenAWriteLandsAfterTheFirstDiscard_DiscardsItToo()
    {
        if (!OperatingSystem.IsMacOS()) { Assert.Skip(LateWriteSkipReason); return; }

        var primary = Pty.Open(out var secondaryPath);
        var session = NewSession(secondaryPath, flowControl: "XOnXOff");
        try
        {
            await session.ConnectAsync(TestContext.Current.CancellationToken);
            session.Terminal!.OutputReceived += (_, _) => { };
            nint lateBytes = 0;
            var queuedAtClose = -1;
            var channel = (SerialTerminalChannel)session.Terminal;
            channel.FirstDiscardDone = port => lateBytes = Pty.WriteBehindThePortsBack(port);
            channel.OutputDiscarded = port => queuedAtClose = port.BytesToWrite;

            Pty.Write(primary, "\x13"); // XOFF
            await Task.Delay(300, TestContext.Current.CancellationToken); // let the tty act on it

            var disconnect = Task.Run(() => session.DisconnectAsync(), TestContext.Current.CancellationToken);
            await disconnect.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            lateBytes.Should().Be(1, "the paused tty has to take the late byte, or this tests nothing");
            queuedAtClose.Should().Be(0, "nothing should be left for the close to wait on");
        }
        finally
        {
            Pty.Close(primary);
        }

        await session.DisposeAsync();
    }

    /// <summary>
    /// Issue #396: cancelling a write doesn't wait for the thread System.IO.Ports writes on, so a write
    /// already under way can land after the unsent output was discarded, even the second time if it is
    /// held up long enough. A paused device never takes those bytes, so a close that waits for output to
    /// drain hangs. The race is too rare to run into on demand, so the test writes the late byte itself.
    /// </summary>
    [Fact]
    public async Task Disconnect_WhenAWriteLandsAfterTheDiscard_DoesNotHang()
    {
        if (!OperatingSystem.IsMacOS()) { Assert.Skip(LateWriteSkipReason); return; }

        var primary = Pty.Open(out var secondaryPath);
        var session = NewSession(secondaryPath, flowControl: "XOnXOff");
        try
        {
            await session.ConnectAsync(TestContext.Current.CancellationToken);
            session.Terminal!.OutputReceived += (_, _) => { };
            nint lateBytes = 0;
            ((SerialTerminalChannel)session.Terminal).OutputDiscarded = port => lateBytes = Pty.WriteBehindThePortsBack(port);

            Pty.Write(primary, "\x13"); // XOFF
            await Task.Delay(300, TestContext.Current.CancellationToken); // let the tty act on it

            var disconnect = Task.Run(() => session.DisconnectAsync(), TestContext.Current.CancellationToken);
            await disconnect.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            lateBytes.Should().Be(1, "the paused tty has to be holding a byte when the port closes, or this tests nothing");
            session.State.Should().Be(SessionState.Closed);
        }
        finally
        {
            Pty.Close(primary);
        }

        await session.DisposeAsync();
    }

    private static SerialSession NewSession(string portName, string? flowControl = null)
    {
        var settings = new Dictionary<string, JsonElement> { ["portName"] = JsonSerializer.SerializeToElement(portName) };
        if (flowControl is not null)
            settings["flowControl"] = JsonSerializer.SerializeToElement(flowControl);
        var profile = new ConnectionProfile { Name = "serial-pty-test", ProtocolId = "serial", Settings = settings };
        var ctx = new SessionContext { SessionId = Guid.NewGuid(), Profile = profile, HostKeyPolicy = new UnusedHostKeyPolicy() };
        return new SerialSession(ctx, NullLogger<SerialSession>.Instance);
    }

    private static async Task<bool> WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(50);
        }
        return condition();
    }

    /// <summary>Minimal libc pty calls: open a primary, unlock its secondary and return its path.</summary>
    private static class Pty
    {
        private const int ORdWr = 0x2;

        public static int Open(out string secondaryPath)
        {
            var noCtty = OperatingSystem.IsMacOS() ? 0x20000 : 0x100;
            var fd = posix_openpt(ORdWr | noCtty);
            if (fd < 0) throw new InvalidOperationException($"posix_openpt failed: errno {Marshal.GetLastPInvokeError()}");
            if (grantpt(fd) != 0 || unlockpt(fd) != 0)
                throw new InvalidOperationException($"grantpt/unlockpt failed: errno {Marshal.GetLastPInvokeError()}");
            secondaryPath = Marshal.PtrToStringUTF8(ptsname(fd))
                ?? throw new InvalidOperationException("ptsname returned null.");
            return fd;
        }

        public static void Write(int fd, string text)
        {
            var bytes = Encoding.ASCII.GetBytes(text);
            if (write(fd, bytes, bytes.Length) != bytes.Length)
                throw new InvalidOperationException($"write failed: errno {Marshal.GetLastPInvokeError()}");
        }

        public static void Close(int fd) => _ = close(fd);

        /// <summary>
        /// Writes one byte straight to the open port's file descriptor, as System.IO.Ports' own thread does.
        /// The port is opened exclusively, so the device can't be opened a second time for this.
        /// </summary>
        public static nint WriteBehindThePortsBack(SerialPort port)
        {
            var stream = port.BaseStream;
            var handle = (SafeHandle?)stream.GetType().GetField("_handle", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(stream)
                ?? throw new InvalidOperationException("SerialStream no longer has a _handle field.");
            return write((int)handle.DangerousGetHandle(), [(byte)'x'], 1);
        }

        /// <summary>Invalidates every open handle to the device, as macOS does to a USB serial port's handles when the adapter is unplugged.</summary>
        public static void Revoke(string path)
        {
            if (revoke(Encoding.UTF8.GetBytes(path + "\0")) != 0)
                throw new InvalidOperationException($"revoke failed: errno {Marshal.GetLastPInvokeError()}");
        }

        [DllImport("libc", SetLastError = true)] private static extern int revoke(byte[] path);

        [DllImport("libc", SetLastError = true)] private static extern int posix_openpt(int flags);
        [DllImport("libc", SetLastError = true)] private static extern int grantpt(int fd);
        [DllImport("libc", SetLastError = true)] private static extern int unlockpt(int fd);
        [DllImport("libc", SetLastError = true)] private static extern IntPtr ptsname(int fd);
        [DllImport("libc", SetLastError = true)] private static extern nint write(int fd, byte[] buf, nint count);
        [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
    }
}
