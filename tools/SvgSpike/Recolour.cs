using System.Diagnostics;
using Avalonia.Media;
using SkiaSharp;

namespace SvgSpike;

/// <summary>Does currentColor follow a changed colour while the file's own colours stay, and what does each change cost?</summary>
public static class Recolour
{
    public static int Run()
    {
        OwnRenderer.EnsureStarted();
        const string Svg = "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 24 24'>" +
                           "<rect x='2' y='2' width='8' height='8' fill='currentColor'/>" +                  // follows the theme
                           "<rect x='14' y='2' width='8' height='8' fill='#00aa00'/>" +                      // fixed green
                           "<circle cx='6' cy='18' r='4' fill='none' stroke='currentColor' stroke-width='2'/>" + // stroke follows
                           "<rect x='14' y='14' width='8' height='8' fill='currentColor' fill-opacity='.5'/></svg>";
        var colours = new[] { ("black", Colors.Black), ("red", Colors.Red), ("white", Colors.White) };
        Console.WriteLine("Pixels: (a) square that follows currentColor, (b) square fixed #00aa00, (c) 50% currentColor square");
        // Own reader: parse once, change the Foreground, draw again.
        var doc = new SvgReader(new SvgOptions { Gradients = true, Use = true, ClipPath = true }).Read(Svg);
        foreach (var (name, c) in colours)
        {
            using var bmp = SKBitmap.Decode(OwnRenderer.Render(doc, 48, 48, new SolidColorBrush(c)));
            Console.WriteLine($"own   parse once, Foreground={name,-5}  a={Px(bmp, 12, 12)}  b={Px(bmp, 40, 12)}  c={Px(bmp, 40, 40)}");
        }
        // Svg.Skia: the colour is a load parameter, so each colour is a fresh load.
        foreach (var (name, c) in colours)
        {
            using var bmp = SKBitmap.Decode(SvgSkiaRunner.RenderText(Svg, 48, 48, hardened: true, currentColor: new SKColor(c.R, c.G, c.B, c.A)));
            Console.WriteLine($"skia  reload, CurrentColor={name,-5}  a={Px(bmp, 12, 12)}  b={Px(bmp, 40, 12)}  c={Px(bmp, 40, 40)}");
        }
        // Does a colour the file sets itself win over the parameter?
        const string Own = "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 24 24' style='color:#0000ff'><rect width='24' height='24' fill='currentColor'/></svg>";
        using (var bmp = SKBitmap.Decode(SvgSkiaRunner.RenderText(Own, 24, 24, true, new SKColor(255, 0, 0))))
            Console.WriteLine($"skia  file says color:#0000ff, parameter red -> {Px(bmp, 12, 12)}");
        using (var bmp = SKBitmap.Decode(OwnRenderer.Render(new SvgReader(new SvgOptions { Gradients = true }).Read(Own), 24, 24, new SolidColorBrush(Colors.Red))))
            Console.WriteLine($"own   file says color:#0000ff, Foreground red (theme wins) -> {Px(bmp, 12, 12)}");

        // Cost of one icon, from text to pixels, and of a colour change.
        var lucide = Directory.EnumerateFiles(Environment.GetEnvironmentVariable("SPIKE_CORPUS") ?? ".", "*.svg", SearchOption.AllDirectories).Take(200).ToList();
        if (lucide.Count > 0)
        {
            var texts = lucide.Select(File.ReadAllText).ToList();
            foreach (var t in texts) { OwnRenderer.Render(new SvgReader(new SvgOptions { Gradients = true, Use = true, ClipPath = true }).Read(t), 24, 24); }   // warm up
            var sw = Stopwatch.StartNew();
            foreach (var t in texts) new SvgReader(new SvgOptions { Gradients = true, Use = true, ClipPath = true }).Read(t);
            var parse = sw.Elapsed.TotalMilliseconds / texts.Count;
            var docs = texts.Select(t => new SvgReader(new SvgOptions { Gradients = true, Use = true, ClipPath = true }).Read(t)).ToList();
            sw.Restart();
            foreach (var d in docs) OwnRenderer.Render(d, 24, 24, new SolidColorBrush(Colors.Red));
            var draw = sw.Elapsed.TotalMilliseconds / docs.Count;
            Console.WriteLine($"own   {texts.Count} icons: parse {parse:0.000} ms each; draw to a 24 px bitmap {draw:0.000} ms each (a recolour re-draws, no re-parse)");
            foreach (var t in texts.Take(20)) SvgSkiaRunner.RenderText(t, 24, 24, true);
            sw.Restart();
            foreach (var t in texts) SvgSkiaRunner.RenderText(t, 24, 24, true);
            Console.WriteLine($"skia  {texts.Count} icons: load + draw to a 24 px bitmap {sw.Elapsed.TotalMilliseconds / texts.Count:0.000} ms each (a recolour reloads)");
        }
        return 0;
    }

    private static string Px(SKBitmap b, int x, int y) { var c = b.GetPixel(x, y); return $"#{c.Alpha:X2}{c.Red:X2}{c.Green:X2}{c.Blue:X2}"; }
}
