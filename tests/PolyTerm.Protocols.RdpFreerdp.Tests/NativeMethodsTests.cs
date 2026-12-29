using System.Net;
using System.Net.Sockets;
using AwesomeAssertions;
using Xunit;

namespace PolyTerm.Protocols.RdpFreerdp.Tests;

/// <summary>
/// Exercises the real P/Invoke boundary into the native shim, so marshalling mistakes surface here
/// rather than on the first real connect (a <c>string[]</c> + <c>LPUTF8Str</c> drive array once
/// threw <see cref="System.Runtime.InteropServices.MarshalDirectiveException"/> on every RDP connect).
/// </summary>
public sealed class NativeMethodsTests
{
    [Fact]
    public void Connect_WithDriveArrays_MarshalsAndReachesTheShim()
    {
        if (!NativeMethods.TryLoadLibrary())
            Assert.Skip("The native RDP shim isn't built for this platform (see native/PolyTerm-rdp-shim).");

        // A negative drive_count is rejected by the shim before it touches FreeRDP, Winsock or any
        // thread - so this returns NULL straight away, having proved the call (and both UTF-8 arrays,
        // non-ASCII included) marshalled.
        var handle = NativeMethods.Connect("127.0.0.1", 3389, "user", "pass", "", 1024, 768,
            ["Projects", "Données"], ["/tmp/projects", "/tmp/données"], -1, true, 0,
            (_, _, _, _, _, _, _, _, _) => { }, (_, _, _, _, _) => { }, (_, _, _) => { }, (_, _, _, _, _) => 0, 0);

        handle.Should().Be(0);
    }

    [Fact]
    public void LegacyCrypto_Md4AndRc4_AreAvailable()
    {
        if (!NativeMethods.TryLoadLibrary())
            Assert.Skip("The native RDP shim isn't built for this platform (see native/PolyTerm-rdp-shim).");

        // On Windows they come from legacy.dll next to the shim, which OpenSSL didn't find (issue #425).
        // A machine with its own OpenSSL install could pass this regardless; the packaging smoke test
        // (packaging/windows/test-rdp-legacy-crypto.ps1) also checks which legacy.dll was loaded.
        NativeMethods.prdp_legacy_crypto_available().Should().Be(1);
    }

    [Fact]
    public void FreeRdpVersion_ReturnsRuntimeVersion()
    {
        if (!NativeMethods.TryLoadLibrary())
            Assert.Skip("The native RDP shim isn't built for this platform (see native/PolyTerm-rdp-shim).");

        NativeMethods.prdp_freerdp_version(out var major, out var minor, out var revision);

        major.Should().BeGreaterThanOrEqualTo(3);
        minor.Should().BeGreaterThanOrEqualTo(0);
        revision.Should().BeGreaterThanOrEqualTo(0);
        FreeRdpVersion.TryGetRuntimeVersion().Should().Be(new Version(major, minor, revision));
    }

    [Fact]
    public void SetClipboardText_MarshalsAndReachesTheShim()
    {
        if (!NativeMethods.TryLoadLibrary())
            Assert.Skip("The native RDP shim isn't built for this platform (see native/PolyTerm-rdp-shim).");

        // The shim ignores a null handle, so this only proves the entry point exists and the call marshals.
        var act = () => NativeMethods.prdp_set_clipboard_text(0, [0x41, 0, 0, 0], 4);

        act.Should().NotThrow();
    }

    /// <summary>
    /// The shim keeps its own copy of the text. On its own this only shows that nothing crashes; CI also
    /// runs it with AddressSanitizer, which checks what is copied and freed (issue #769).
    /// </summary>
    [Fact]
    public void SetClipboardText_BeforeTheConnectionIsUp_CanBeReplacedClearedAndFreed()
    {
        if (!NativeMethods.TryLoadLibrary())
            Assert.Skip("The native RDP shim isn't built for this platform (see native/PolyTerm-rdp-shim).");

        // Never accepted from: the OS completes the TCP connect, and then nothing answers.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        NativeMethods.FramebufferCallback onFramebuffer = (_, _, _, _, _, _, _, _, _) => { };
        NativeMethods.StateCallback onState = (_, _, _, _, _) => { };
        NativeMethods.ClipboardCallback onClipboard = (_, _, _) => { };
        NativeMethods.CertificateCallback onCertificate = (_, _, _, _, _) => 0;

        var handle = NativeMethods.Connect("127.0.0.1", port, "someone", "not-a-real-password", "", 1024, 768,
            [], [], 0, true, 0, onFramebuffer, onState, onClipboard, onCertificate, 0);
        handle.Should().NotBe(0);
        byte[][] texts = [[0x41, 0, 0, 0], [0x42, 0, 0x43, 0, 0, 0], [], [0x44, 0, 0, 0]];
        foreach (var text in texts)
            NativeMethods.prdp_set_clipboard_text(handle, text, text.Length);
        NativeMethods.prdp_free(handle);

        GC.KeepAlive(onFramebuffer);
        GC.KeepAlive(onState);
        GC.KeepAlive(onClipboard);
        GC.KeepAlive(onCertificate);
    }
}
