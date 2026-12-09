using System.Diagnostics;
using System.Net;
using System.Text;
using SkiaSharp;

namespace SvgSpike;

/// <summary>
/// Security probe: feeds hostile files to Svg.Skia and to the own reader and reports what each did. A local
/// HttpListener (127.0.0.1 only) records any request a file makes. Nothing leaves this machine.
/// </summary>
public static class Probe
{
    public static int Run(string folder)
    {
        folder = Path.GetFullPath(folder);
        Directory.CreateDirectory(folder);
        using var listener = new HttpListener();
        int port;
        // Pick a free port.
        var tmp = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); tmp.Start(); port = ((IPEndPoint)tmp.LocalEndpoint).Port; tmp.Stop();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var hits = new List<string>();
        var serve = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                try
                {
                    var ctx = await listener.GetContextAsync();
                    lock (hits) hits.Add(ctx.Request.HttpMethod + " " + ctx.Request.RawUrl);
                    var body = Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg' width='32' height='32'><rect width='32' height='32' fill='red'/></svg>");
                    ctx.Response.ContentType = "image/svg+xml";
                    ctx.Response.OutputStream.Write(body); ctx.Response.Close();
                }
                catch { break; }
            }
        });

        // A red canary image on disk, to see whether a file: reference gets read.
        var canaryPng = Path.Combine(folder, "canary.png");
        using (var bmp = new SKBitmap(8, 8)) { bmp.Erase(new SKColor(255, 0, 0)); File.WriteAllBytes(canaryPng, SKImage.FromBitmap(bmp).Encode(SKEncodedImageFormat.Png, 100).ToArray()); }
        var canaryTxt = Path.Combine(folder, "canary.txt");
        File.WriteAllText(canaryTxt, "CANARY");
        var canarySvg = Path.Combine(folder, "canary.svg");
        File.WriteAllText(canarySvg, "<svg xmlns='http://www.w3.org/2000/svg' width='32' height='32'><rect width='32' height='32' fill='#ff0000'/></svg>");
        string F(string p) => new Uri(p).AbsoluteUri;
        var u = $"http://127.0.0.1:{port}";
        const string Ns = "xmlns='http://www.w3.org/2000/svg' xmlns:xlink='http://www.w3.org/1999/xlink'";

        var cases = new (string Name, string Svg)[]
        {
            ("entity-http",   $"<!DOCTYPE svg [<!ENTITY x SYSTEM \"{u}/entity\">]><svg {Ns} viewBox='0 0 32 32'><rect width='32' height='32' fill='#00f'/><desc>&x;</desc></svg>"),
            ("entity-file",   $"<!DOCTYPE svg [<!ENTITY x SYSTEM \"{F(canaryTxt)}\">]><svg {Ns} viewBox='0 0 32 32'><desc>&x;</desc><rect width='32' height='32' fill='#00f'/></svg>"),
            ("dtd-external",  $"<!DOCTYPE svg SYSTEM \"{u}/dtd\"><svg {Ns} viewBox='0 0 32 32'><rect width='32' height='32' fill='#00f'/></svg>"),
            ("image-http",    $"<svg {Ns} viewBox='0 0 32 32'><image href='{u}/img.png' width='32' height='32'/></svg>"),
            ("image-file",    $"<svg {Ns} viewBox='0 0 32 32'><image xlink:href='{F(canaryPng)}' width='32' height='32'/></svg>"),
            ("image-relative","<svg " + Ns + " viewBox='0 0 32 32'><image xlink:href='canary.png' width='32' height='32'/></svg>"),
            ("image-svg-file",$"<svg {Ns} viewBox='0 0 32 32'><image xlink:href='{F(canarySvg)}' width='32' height='32'/></svg>"),
            ("use-http",      $"<svg {Ns} viewBox='0 0 32 32'><use xlink:href='{u}/other.svg#a'/></svg>"),
            ("use-file",      $"<svg {Ns} viewBox='0 0 32 32'><use xlink:href='{F(canarySvg)}#a'/></svg>"),
            ("css-import",    $"<svg {Ns} viewBox='0 0 32 32'><style>@import url({u}/style.css); rect{{fill:#00f}}</style><rect width='32' height='32'/></svg>"),
            ("fill-url-http", $"<svg {Ns} viewBox='0 0 32 32'><rect width='32' height='32' fill='url({u}/p.svg#g) #00f'/></svg>"),
            ("filter-http",   $"<svg {Ns} viewBox='0 0 32 32'><rect width='32' height='32' fill='#00f' filter='url({u}/f.svg#f)'/></svg>"),
            ("font-face-http",$"<svg {Ns} viewBox='0 0 32 32'><style>@font-face{{font-family:x;src:url({u}/font.woff)}}</style><text x='2' y='20' font-family='x'>Hi</text></svg>"),
            ("script",        $"<svg {Ns} viewBox='0 0 32 32' onload=\"fetch('{u}/script')\"><script>fetch('{u}/script2')</script><rect width='32' height='32' fill='#00f'/></svg>"),
            ("a-href-http",   $"<svg {Ns} viewBox='0 0 32 32'><a xlink:href='{u}/link'><rect width='32' height='32' fill='#00f'/></a></svg>"),
        };

        Console.WriteLine($"{"case",-16} {"engine",-8} {"outcome",-22} {"http hits",-9} detail");
        foreach (var (name, svg) in cases)
        {
            var file = Path.Combine(folder, name + ".svg");
            File.WriteAllText(file, svg);
            foreach (var engine in new[] { "skia", "skia-hard", "own" })
            {
                int before; lock (hits) before = hits.Count;
                string outcome, detail = "";
                try
                {
                    byte[] png;
                    if (engine.StartsWith("skia")) png = SvgSkiaRunner.Render(file, 32, 32, engine == "skia-hard");
                    else { var doc = new SvgReader(new SvgOptions { Gradients = true, Use = true, ClipPath = true }).Read(svg); png = OwnRenderer.Render(doc, 32, 32); }
                    using var bmp = SKBitmap.Decode(png);
                    var c = bmp.GetPixel(16, 16);
                    outcome = c.Alpha == 0 ? "drew nothing" : c.Red > 200 && c.Blue < 50 ? "drew RED (the referenced file)" : c.Blue > 200 ? "drew blue (own content)" : $"drew {c}";
                }
                catch (SvgRefused r) { outcome = "refused"; detail = r.Message; }
                catch (Exception e) { outcome = "exception"; detail = e.GetType().Name + ": " + (e.Message.Length > 70 ? e.Message[..70] : e.Message); }
                Thread.Sleep(150);
                string[] newHits; lock (hits) newHits = hits.Skip(before).ToArray();
                Console.WriteLine($"{name,-16} {engine,-8} {outcome,-22} {newHits.Length,-9} {detail} {string.Join(' ', newHits)}");
            }
        }
        listener.Stop();
        return 0;
    }
}
