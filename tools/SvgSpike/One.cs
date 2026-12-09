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
            if (engine.StartsWith("skia")) SvgSkiaRunner.Render(file, 64, 64, engine == "skia-hard");
            else
            {
                var options = new SvgOptions { Gradients = true, Use = true, ClipPath = true };
                OwnRenderer.Render(new SvgReader(options).Read(File.ReadAllText(file)), 64, 64);
            }
            Console.WriteLine($"{engine}: drew in {sw.ElapsedMilliseconds} ms");
            return 0;
        }
        catch (SvgRefused r) { Console.WriteLine($"{engine}: refused in {sw.ElapsedMilliseconds} ms ({r.Message})"); return 10; }
        catch (Exception e) { Console.WriteLine($"{engine}: {e.GetType().Name} in {sw.ElapsedMilliseconds} ms ({(e.Message.Length > 80 ? e.Message[..80] : e.Message)})"); return 11; }
    }
}
