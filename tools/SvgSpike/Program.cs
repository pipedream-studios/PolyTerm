// Spike for #571. Commands:
//   own   <tsv> <refdir> <outdir> <results> <level>   own safe-subset reader, drawn through Avalonia (Skia, headless)
//   skia  <tsv> <refdir> <outdir> <results>           Svg.Skia
// Both render each file to the size of the reference PNG (resvg), then compare to it.

using System.Diagnostics;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using SkiaSharp;
using SvgSpike;

if (args.Length > 1 && args[0] == "probe") { OwnRenderer.EnsureStarted(); return Probe.Run(args[1]); }
if (args.Length > 2 && args[0] == "one") { OwnRenderer.EnsureStarted(); return One.Run(args[1], args[2]); }
if (args.Length > 1 && args[0] == "api") return Api.Run(args[1]);
if (args.Length > 1 && args[0] == "apitype") return ApiType.Run(args[1]);
if (args.Length > 0 && args[0] == "defaults") return Defaults.Run();
if (args.Length > 1 && args[0] == "stats") return Stats.Run(args[1]);
if (args.Length > 0 && args[0] == "recolour") return Recolour.Run();
if (args.Length > 0 && args[0] == "montage") { Montage.Make(args[1], args[2].Split(','), args[3..]); return 0; }
if (args.Length > 2 && args[0] == "fxcost") { OwnRenderer.EnsureStarted(); return FxStats.Cost(args[1], int.Parse(args[2])); }
if (args.Length > 1 && args[0] == "fxstats") { OwnRenderer.EnsureStarted(); return FxStats.Run(args[1]); }
if (args.Length > 3 && args[0] == "compare")
{
    // compare <dirA> <dirB> <id>...: the share of pixels that differ by more than 48, for PNGs of the same name in two folders.
    foreach (var id in args[3..])
    {
        using var a = SKBitmap.Decode(Path.Combine(args[1], id + ".png"));
        using var b = SKBitmap.Decode(Path.Combine(args[2], id + ".png"));
        var (d, m) = Compare(a, b);
        Console.WriteLine($"{d:0.00}\t{m:0.00}\t{id}");
    }
    return 0;
}
if (args.Length < 5) { Console.Error.WriteLine("usage: own|skia <tsv> <refdir> <outdir> <results> [level]"); return 2; }
var (mode, tsv, refDir, outDir, results) = (args[0], args[1], args[2], args[3], args[4]);
Directory.CreateDirectory(outDir);

if (mode == "own")
    OwnRenderer.EnsureStarted();

var level = args.Length > 5 ? int.Parse(args[5]) : 3;
var options = new SvgOptions { Gradients = level >= 1, Use = level >= 2, ClipPath = level >= 3, Masks = level >= 4, Filters = level >= 5, CurrentColorFromFile = Environment.GetEnvironmentVariable("SPIKE_THEME_COLOUR") != "1" };

using var log = new StreamWriter(results);
log.WriteLine("id\tstatus\tms\tdiffPct\tmeanDiff\tdetail");
foreach (var line in File.ReadLines(tsv))
{
    var parts = line.Split('\t');
    var (id, file) = (parts[0], parts[1]);
    var refPng = Path.Combine(refDir, id + ".png");
    if (!File.Exists(refPng)) continue;                    // resvg couldn't draw it either
    using var reference = SKBitmap.Decode(refPng);
    var sw = Stopwatch.StartNew();
    try
    {
        byte[] png;
        string detail = "";
        if (mode == "own")
        {
            var doc = new SvgReader(options).Read(File.ReadAllText(file));
            png = OwnRenderer.Render(doc, reference.Width, reference.Height);
            detail = string.Join(',', doc.Features.Order()) + (doc.HadDoctype ? ",doctype" : "") + (doc.BudgetExceeded ? ",BUDGET-EXCEEDED" : "");
        }
        else png = SvgSkiaRunner.Render(file, reference.Width, reference.Height);
        sw.Stop();
        File.WriteAllBytes(Path.Combine(outDir, id + ".png"), png);
        using var candidate = SKBitmap.Decode(png);
        var (diff, mean) = Compare(reference, candidate);
        log.WriteLine($"{id}\tok\t{sw.Elapsed.TotalMilliseconds:0.0}\t{diff:0.00}\t{mean:0.00}\t{detail}");
    }
    catch (SvgRefused r) { log.WriteLine($"{id}\trefused\t{sw.Elapsed.TotalMilliseconds:0.0}\t\t\t{Clean(r.Message)}"); }
    catch (Exception e) { log.WriteLine($"{id}\terror\t{sw.Elapsed.TotalMilliseconds:0.0}\t\t\t{Clean(e.GetType().Name + ": " + e.Message)}"); }
}
return 0;

static string Clean(string s) => s.Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ') is { Length: > 160 } t ? t[..160] : s.Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ');

static byte[] RenderOwn(SvgDocument doc, int w, int h)
{
    var control = new SvgDrawing { Document = doc, Width = w, Height = h };
    control.Measure(new Size(w, h));
    control.Arrange(new Rect(0, 0, w, h));
    using var rtb = new RenderTargetBitmap(new PixelSize(w, h), new Vector(96, 96));
    rtb.Render(control);
    using var ms = new MemoryStream();
    rtb.Save(ms);
    return ms.ToArray();
}

/// <summary>Both drawn over mid grey. Returns the share of pixels (%) that differ by more than 48 in some channel, and the mean difference.</summary>
static (double Diff, double Mean) Compare(SKBitmap a, SKBitmap b)
{
    if (a.Width != b.Width || a.Height != b.Height) return (100, 255);
    long bad = 0; double sum = 0; var n = a.Width * a.Height;
    for (var y = 0; y < a.Height; y++)
        for (var x = 0; x < a.Width; x++)
        {
            var (ar, ag, ab) = OverGrey(a.GetPixel(x, y));
            var (br, bg, bb) = OverGrey(b.GetPixel(x, y));
            var d = Math.Max(Math.Abs(ar - br), Math.Max(Math.Abs(ag - bg), Math.Abs(ab - bb)));
            if (d > 48) bad++;
            sum += (Math.Abs(ar - br) + Math.Abs(ag - bg) + Math.Abs(ab - bb)) / 3.0;
        }
    return (100.0 * bad / n, sum / n);
}

static (int R, int G, int B) OverGrey(SKColor c)
{
    var a = c.Alpha / 255.0;
    return ((int)(c.Red * a + 128 * (1 - a)), (int)(c.Green * a + 128 * (1 - a)), (int)(c.Blue * a + 128 * (1 - a)));
}
