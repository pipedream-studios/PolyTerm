using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using AwesomeAssertions;

namespace PolyTerm.App.Tests;

/// <summary>
/// Records a limit of the test platform: <c>WriteableBitmap.Save()</c> writes no bytes under
/// <c>Avalonia.Headless</c>'s stub renderer, though it does in the real app. That's why
/// <c>McpBridgeServiceFramebufferToolsTests</c> can't check a screenshot's PNG. If this test starts failing,
/// that one can.
/// </summary>
public sealed class WriteableBitmapHeadlessSaveDiagnosticTests
{
    [AvaloniaFact]
    public void WriteableBitmap_Save_ProducesZeroBytes_UnderTheHeadlessTestPlatform()
    {
        using var bitmap = new WriteableBitmap(new PixelSize(2, 2), new Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Unpremul);
        using var ms = new MemoryStream();
        bitmap.Save(ms, PngBitmapEncoderOptions.Default);
        ms.Length.Should().Be(0, "Avalonia.Headless's stub renderer doesn't encode PNGs");
    }
}
