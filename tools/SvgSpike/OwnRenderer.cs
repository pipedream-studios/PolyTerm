using Avalonia;
using Avalonia.Headless;
using Avalonia.Media.Imaging;

namespace SvgSpike;

public static class OwnRenderer
{
    private static bool s_started;

    public static void EnsureStarted()
    {
        if (s_started) return;
        s_started = true;
        AppBuilder.Configure<Application>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
    }

    public static byte[] Render(SvgDocument doc, int w, int h, Avalonia.Media.IBrush? foreground = null)
    {
        EnsureStarted();
        var control = new SvgDrawing { Document = doc, Width = w, Height = h };
        if (foreground is not null) control.Foreground = foreground;
        control.Measure(new Size(w, h));
        control.Arrange(new Rect(0, 0, w, h));
        using var rtb = new RenderTargetBitmap(new PixelSize(w, h), new Vector(96, 96));
        rtb.Render(control);
        using var ms = new MemoryStream();
        rtb.Save(ms);
        return ms.ToArray();
    }
}
