using System.Diagnostics;

namespace SvgSpike;

/// <summary>One file through one engine, for the denial-of-service tests: the shell runs this under a timeout and reads peak memory.</summary>
public static class One
{
    public static int Run(string engine, string file)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var size = int.TryParse(Environment.GetEnvironmentVariable("SPIKE_SIZE"), out var sz) ? sz : 64;
            if (engine.StartsWith("skia")) SvgSkiaRunner.Render(file, size, size, engine == "skia-hard");
            else
            {
                // "own-fx" adds masks and filters and draws through the Skia painter; "own" is the earlier reader.
                var fx = engine == "own-fx";
                if (fx) SvgDrawing.UseSkia = true;
                var options = new SvgOptions { Gradients = true, Use = true, ClipPath = true, Masks = fx, Filters = fx, FileColorWins = true };
                // SPIKE_FG is the theme colour (the control's Foreground); SPIKE_OUT writes the picture, to check which colour won.
                var fg = Environment.GetEnvironmentVariable("SPIKE_FG") is { Length: > 0 } hex ? new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Avalonia.Media.Color.Parse(hex)) : null;
                var png = OwnRenderer.Render(new SvgReader(options).Read(File.ReadAllText(file)), size, size, fg);
                if (Environment.GetEnvironmentVariable("SPIKE_OUT") is { Length: > 0 } outPath) File.WriteAllBytes(outPath, png);
            }
            Console.WriteLine($"{engine}: drew in {sw.ElapsedMilliseconds} ms");
            return 0;
        }
        catch (SvgRefused r) { Console.WriteLine($"{engine}: refused in {sw.ElapsedMilliseconds} ms ({r.Message})"); return 10; }
        catch (Exception e) { Console.WriteLine($"{engine}: {e.GetType().Name} in {sw.ElapsedMilliseconds} ms ({(e.Message.Length > 80 ? e.Message[..80] : e.Message)})"); return 11; }
    }
}
