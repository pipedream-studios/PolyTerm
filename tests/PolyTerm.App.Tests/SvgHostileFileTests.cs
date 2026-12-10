using System.Diagnostics;
using System.Globalization;
using System.Text;
using AwesomeAssertions;
using PolyTerm.App.Icons.Svg;
using SkiaSharp;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// The SVG spike's hostile files (issue #571, <c>make-dos-files.sh</c> and <c>make-dos-files-fx.sh</c>) as tests (issue
/// #603): deep nesting, <c>use</c> fan-out, filter graphs that double at each step, 300,000 shapes, entity bombs, huge
/// blurs and filter regions, masks that use themselves. Each one is read and drawn, and the answer is either a refusal
/// with its reason or a drawing, always quickly: a file that hangs or crashes fails here. The files are made in code, not
/// kept, because the biggest are megabytes. The ones over the size limit are refused for that alone, so each also has a
/// version that fits in 128 KiB and meets the limit it was written to meet.
/// </summary>
public sealed class SvgHostileFileTests(ITestOutputHelper output)
{
    private const string Open = "<svg xmlns=\"http://www.w3.org/2000/svg\" xmlns:xlink=\"http://www.w3.org/1999/xlink\" viewBox=\"0 0 32 32\">";
    private const string Close = "</svg>";

    /// <summary>A hostile file may take this long to read and draw, on a slow CI machine; they take a few milliseconds.</summary>
    private static readonly TimeSpan MayTake = TimeSpan.FromSeconds(10);

    /// <summary>The longest to wait before calling a file a hang.</summary>
    private static readonly TimeSpan Hang = TimeSpan.FromSeconds(60);

    private static string Repeat(string text, int count)
    {
        var sb = new StringBuilder(text.Length * count);
        for (var i = 0; i < count; i++) sb.Append(text);
        return sb.ToString();
    }

    private static string F(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    private static string Nest(string open, string inner, string close, int depth) =>
        Open + Repeat(open, depth) + inner + Repeat(close, depth) + Close;

    private static string Entities()
    {
        var sb = new StringBuilder("<!DOCTYPE svg [<!ENTITY a \"aaaaaaaaaa\">");
        for (var i = 1; i < 9; i++) sb.Append(F($"<!ENTITY e{i} \"{Repeat(i == 1 ? "&a;" : F($"&e{i - 1};"), 10)}\">"));
        return sb.Append("]>").Append(Open).Append("<desc>&e8;</desc><rect width=\"10\" height=\"10\"/>").Append(Close).ToString();
    }

    /// <summary>Ten uses of the level before, <paramref name="levels"/> times over: 10^levels shapes.</summary>
    private static string UseFanOut(int levels, string group = "<g id=\"a{0}\">")
    {
        var sb = new StringBuilder(Open).Append("<defs><rect id=\"a0\" width=\"1\" height=\"1\"/>");
        for (var i = 1; i <= levels; i++)
        {
            sb.Append(string.Format(CultureInfo.InvariantCulture, group, i)).Append(Repeat(F($"<use href=\"#a{i - 1}\"/>"), 10)).Append("</g>");
        }

        return sb.Append(F($"</defs><use href=\"#a{levels}\"/>")).Append(Close).ToString();
    }

    /// <summary>A filter where every primitive uses the previous result twice: 2^steps paths if walked as a tree.</summary>
    private static string DoublingGraph(int steps)
    {
        var sb = new StringBuilder(Open).Append("<defs><filter id=\"f\"><feOffset dx=\"1\" result=\"r0\"/>");
        for (var i = 1; i <= steps; i++)
        {
            sb.Append(F($"<feComposite in=\"r{i - 1}\" in2=\"r{i - 1}\" operator=\"arithmetic\" k1=\"0\" k2=\"0.5\" k3=\"0.5\" k4=\"0\" result=\"r{i}\"/>"));
        }

        return sb.Append("</filter></defs><rect width=\"30\" height=\"30\" fill=\"#c00\" filter=\"url(#f)\"/>").Append(Close).ToString();
    }

    private static string Filtered(string filter, string elements) =>
        Open + "<defs><filter id=\"f\" x=\"-5\" y=\"-5\" width=\"11\" height=\"11\">" + filter + "</filter></defs>" + elements + Close;

    private const string Rect = "<rect width=\"30\" height=\"30\" fill=\"#c00\"";

    /// <summary>The expected outcome of one file: the reason it is refused, or null when it is drawn (or stopped by the drawing budget).</summary>
    public sealed record Hostile(string Name, Func<string> Svg, string? RefusedFor)
    {
        public override string ToString() => Name;
    }

    private static readonly Hostile[] Files =
    [
        // ---- nesting ------------------------------------------------------------------------------------
        new("deep-30 (over the 16 levels allowed)", () => Nest("<g>", "<rect width=\"10\" height=\"10\" fill=\"#c00\"/>", "</g>", 30), "nested more than 16 deep"),
        new("deep-500", () => Nest("<g>", "<rect width=\"10\" height=\"10\"/>", "</g>", 500), "nested more than"),
        new("deep-5000 (stopped by the XML guard)", () => Nest("<g>", "<rect width=\"10\" height=\"10\"/>", "</g>", 5000), "nested more than"),
        new("deep-15000 (the most that fits the size limit)", () => Nest("<g>", "<rect width=\"10\" height=\"10\"/>", "</g>", 15_000), "nested more than"),
        new("deep-100000 (over the size limit)", () => Nest("<g>", "<rect width=\"10\" height=\"10\"/>", "</g>", 100_000), "larger than"),

        // ---- entities, size, count ----------------------------------------------------------------------
        new("laughs (entity bomb, ten levels of ten)", Entities, "entity declared in its DTD"),
        new("many-300k (300,000 shapes, 12 MB)", () => Open + Repeat("<rect width=\"1\" height=\"1\" fill=\"#c00\"/>", 300_000) + Close, "larger than"),
        new("many-3000 (3,000 shapes in 128 KiB)", () => Open + Repeat("<rect width=\"1\" height=\"1\" fill=\"#c00\"/>", 3000) + Close, "more than 2000 elements"),
        new("many-10000 (empty elements: the XML guard)", () => Open + Repeat("<x/>", 10_000) + Close, "more than 8000 elements"),
        new("path-8mb (800,000 segments)", () => Open + "<path d=\"M0 0" + Repeat(" l1 1l-1 0", 800_000) + "\" stroke=\"#c00\" fill=\"none\"/>" + Close, "larger than"),
        new("path-64k (the longest path data allowed, 16,000 segments)", () => Open + "<path d=\"M0 0" + Repeat("l1 1", 15_999) + "\" stroke=\"#c00\" fill=\"none\"/>" + Close, null),
        new("path-70k (one character more than allowed)", () => Open + "<path d=\"M0 0" + Repeat("l1 1", 16_000) + "\" stroke=\"#c00\" fill=\"none\"/>" + Close, "longer than"),
        new("stops-200k (200,000 gradient stops, 7 MB)", () => Open + "<defs><linearGradient id=\"g\">" + Repeat("<stop offset=\"0.5\" stop-color=\"#c00\"/>", 200_000) + "</linearGradient></defs><rect width=\"32\" height=\"32\" fill=\"url(#g)\"/>" + Close, "larger than"),
        new("stops-3000 (as many stops as fit the XML guard)", () => Open + "<defs><linearGradient id=\"g\">" + Repeat("<stop offset=\"0.5\" stop-color=\"#c00\"/>", 3000) + "</linearGradient></defs><rect width=\"32\" height=\"32\" fill=\"url(#g)\"/>" + Close, null),
        new("css-100k (100,000 selectors, 4 MB)", () => Open + "<style>" + Repeat("a b c d e f g h i j k l m n o p{fill:#c00}", 100_000) + "</style><rect width=\"32\" height=\"32\"/>" + Close, "larger than"),
        new("css-2000 (2,000 rules in 128 KiB)", () => Open + "<style>" + string.Concat(Enumerable.Range(0, 2000).Select(i => F($".c{i}{{fill:#c00}}"))) + "</style><rect width=\"32\" height=\"32\"/>" + Close, "more than 1024 style rules"),
        new("css-descendant-selectors (2,000 rules with long selectors)", () => Open + "<style>" + Repeat("a b c d e f g h i j k l m n o p{fill:#c00}", 2000) + "</style><rect width=\"32\" height=\"32\"/>" + Close, "isn't supported"),
        new("attribute-100k (one fill value of 100 KB)", () => Open + "<rect width=\"32\" height=\"32\" fill=\"" + new string('a', 100_000) + "\"/>" + Close, "isn't a colour"),

        // ---- use ----------------------------------------------------------------------------------------
        new("use-fanout7 (10^7 shapes)", () => UseFanOut(7), "more than"),
        new("use-fanout8 (10^8 shapes)", () => UseFanOut(8), "more than"),
        new("use-cycle (a group that uses itself)", () => Open + "<g id=\"a\"><use href=\"#a\"/></g>" + Close, "deep"),
        new("use-cycle-two (two uses that use each other)", () => Open + "<defs><g id=\"a\"><use href=\"#b\"/></g><g id=\"b\"><use href=\"#a\"/></g></defs><use href=\"#a\"/>" + Close, "deep"),

        // ---- strokes and sizes --------------------------------------------------------------------------
        new("dash-0.001 (a million units of 0.001 dashes)", () => Open + "<path d=\"M0 16H1000000\" stroke=\"#c00\" stroke-width=\"4\" stroke-dasharray=\"0.001\" fill=\"none\"/>" + Close, null),
        new("giant-size (a billion pixels square)", () => "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"1000000000\" height=\"1000000000\" viewBox=\"0 0 32 32\"><rect width=\"32\" height=\"32\" fill=\"#c00\"/></svg>", null),
        new("blur-100000 (a blur of 100,000)", () => Open + "<defs><filter id=\"f\" x=\"-1000\" y=\"-1000\" width=\"3000\" height=\"3000\"><feGaussianBlur stdDeviation=\"100000\"/></filter></defs><rect width=\"32\" height=\"32\" fill=\"#c00\" filter=\"url(#f)\"/>" + Close, "stdDeviation"),

        // ---- filters ------------------------------------------------------------------------------------
        new("fx-siblings-3000 (3,000 filtered shapes, each a layer and a blur)", () => Open + "<defs><filter id=\"f\"><feGaussianBlur stdDeviation=\"20\"/></filter></defs>" + Repeat(Rect + " filter=\"url(#f)\"/>", 3000) + Close, "larger than"),
        new("fx-siblings-500 (500 filtered shapes in 128 KiB)", () => Open + "<defs><filter id=\"f\"><feGaussianBlur stdDeviation=\"20\"/></filter></defs>" + Repeat(Rect + " filter=\"url(#f)\"/>", 500) + Close, "more than 128"),
        new("fx-biggest-1000 (1,000 shapes with the biggest blur and morphology)", () => Filtered("<feGaussianBlur stdDeviation=\"200\"/><feMorphology operator=\"dilate\" radius=\"32\"/>", Repeat(Rect + " filter=\"url(#f)\"/>", 1000)), "stdDeviation"),
        new("fx-heaviest-max (128 filtered shapes, blur 32 of 32, morphology 4, a region 11 times the box)", () => Filtered("<feGaussianBlur stdDeviation=\"32\"/><feMorphology operator=\"dilate\" radius=\"4\"/>", Repeat(Rect + " filter=\"url(#f)\"/>", 128)), null),
        new("fx-nested-4 (filters nested as deep as allowed)", () => Filtered("<feGaussianBlur stdDeviation=\"32\"/><feMorphology operator=\"dilate\" radius=\"4\"/>", Repeat("<g filter=\"url(#f)\">", 4) + Rect + "/>" + Repeat("</g>", 4)), null),
        new("fx-nested-5 (one level more)", () => Filtered("<feGaussianBlur stdDeviation=\"32\"/><feMorphology operator=\"dilate\" radius=\"4\"/>", Repeat("<g filter=\"url(#f)\">", 5) + Rect + "/>" + Repeat("</g>", 5)), "nested"),
        new("fx-graph-2pow24 (every primitive uses the last twice, 24 steps)", () => DoublingGraph(23), "graph is larger than 128"),
        new("fx-graph-max (the largest graph allowed, five doublings)", () => DoublingGraph(5), null),
        new("fx-merge-16x23 (23 merges of 16 inputs each)", () =>
        {
            var sb = new StringBuilder("<feOffset dx=\"1\" result=\"r0\"/>");
            for (var i = 1; i <= 23; i++) sb.Append(F($"<feMerge result=\"r{i}\">")).Append(Repeat(F($"<feMergeNode in=\"r{i - 1}\"/>"), 16)).Append("</feMerge>");
            return Open + "<defs><filter id=\"f\">" + sb + "</filter></defs>" + Rect + " filter=\"url(#f)\"/>" + Close;
        }, "graph is larger than 128"),
        new("fx-prims-40 (a filter with 40 primitives)", () => Filtered(Repeat("<feOffset dx=\"1\"/>", 40), Rect + " filter=\"url(#f)\"/>"), "more than 24"),
        new("fx-region-2e9 (a filter region of two billion units)", () => Open + "<defs><filter id=\"f\" filterUnits=\"userSpaceOnUse\" x=\"-1000000000\" y=\"-1000000000\" width=\"2000000000\" height=\"2000000000\"><feGaussianBlur stdDeviation=\"32\"/></filter></defs>" + Rect + " filter=\"url(#f)\"/>" + Close, "width"),
        new("fx-region-1e9 (a filter region of a billion units, the most allowed)", () => Open + "<defs><filter id=\"f\" filterUnits=\"userSpaceOnUse\" x=\"-500000000\" y=\"-500000000\" width=\"1000000000\" height=\"1000000000\"><feGaussianBlur stdDeviation=\"32\"/></filter></defs>" + Rect + " filter=\"url(#f)\"/>" + Close, null),
        new("fx-use-filter-fanout (a filtered group used 10^7 times)", () => UseFanOut(7, "<g id=\"a{0}\" filter=\"url(#f)\">").Replace("<defs>", "<defs><filter id=\"f\"><feGaussianBlur stdDeviation=\"1\"/></filter>", StringComparison.Ordinal), "more than"),

        // ---- masks and layers ---------------------------------------------------------------------------
        new("fx-mask-self (a mask that uses itself)", () => Open + "<defs><mask id=\"m\"><rect width=\"32\" height=\"32\" fill=\"#fff\" mask=\"url(#m)\"/></mask></defs>" + Rect + " mask=\"url(#m)\"/>" + Close, "mask"),
        new("fx-mask-chain-30 (each mask's content is masked by the next, 30 deep)", () =>
        {
            var sb = new StringBuilder(Open).Append("<defs>");
            for (var i = 1; i <= 30; i++) sb.Append(F($"<mask id=\"m{i}\"><rect width=\"32\" height=\"32\" fill=\"#fff\" mask=\"url(#m{i + 1})\"/></mask>"));
            return sb.Append("<mask id=\"m31\"><rect width=\"32\" height=\"32\" fill=\"#fff\"/></mask></defs>").Append(Rect).Append(" mask=\"url(#m1)\"/>").Append(Close).ToString();
        }, "nested more than 16 deep"),
        new("fx-mask-chain-10 (a chain of 10 masks)", () =>
        {
            var sb = new StringBuilder(Open).Append("<defs>");
            for (var i = 1; i <= 10; i++) sb.Append(F($"<mask id=\"m{i}\"><rect width=\"32\" height=\"32\" fill=\"#fff\" mask=\"url(#m{i + 1})\"/></mask>"));
            return sb.Append("<mask id=\"m11\"><rect width=\"32\" height=\"32\" fill=\"#fff\"/></mask></defs>").Append(Rect).Append(" mask=\"url(#m1)\"/>").Append(Close).ToString();
        }, null),
        new("fx-mask-reuse-2000 (one mask used by 2,000 shapes)", () => Open + "<defs><mask id=\"m\"><rect width=\"32\" height=\"32\" fill=\"#fff\"/></mask></defs>" + Repeat(Rect + " mask=\"url(#m)\"/>", 2000) + Close, "more than 128"),
        new("fx-mask-fanout-2000x2000 (a mask of 2,000 shapes used by 2,000 shapes)", () => Open + "<defs><mask id=\"m\">" + Repeat("<rect width=\"3\" height=\"3\" fill=\"#fff\"/>", 2000) + "</mask></defs>" + Repeat(Rect + " mask=\"url(#m)\"/>", 2000) + Close, "larger than"),
        new("fx-mask-120x30 (120 masked shapes, each mask 30 shapes: the mask's shapes count every time)", () => Open + "<defs><mask id=\"m\">" + Repeat("<rect width=\"30\" height=\"30\" fill=\"#fff\" opacity=\"0.5\"/>", 30) + "</mask></defs>" + Repeat("<g opacity=\"0.9\">" + Rect + " mask=\"url(#m)\"/></g>", 120) + Close, "more than 2000 elements"),
        new("fx-mask-max (55 masked shapes, each mask 30 shapes: as many as the element limit allows)", () => Open + "<defs><mask id=\"m\">" + Repeat("<rect width=\"30\" height=\"30\" fill=\"#fff\" opacity=\"0.5\"/>", 30) + "</mask></defs>" + Repeat("<g opacity=\"0.9\">" + Rect + " mask=\"url(#m)\"/></g>", 55) + Close, null),
        new("fx-layers-30 (30 nested opacity groups)", () => Nest("<g opacity=\"0.99\">", Rect + "/>", "</g>", 30), "nested more than 16"),
        new("fx-layers-16 (nested opacity groups as deep as allowed)", () => Nest("<g opacity=\"0.99\">", Rect + "/>", "</g>", 15), null),
        new("fx-opacity-3000 (3,000 sibling groups with opacity, over the size limit)", () => Open + Repeat("<g opacity=\"0.5\">" + Rect + "/></g>", 3000) + Close, "larger than"),
        new("fx-opacity-1500 (1,500 sibling groups with opacity: 3,000 elements)", () => Open + Repeat("<g opacity=\"0.5\">" + Rect + "/></g>", 1500) + Close, "more than 2000 elements"),
        new("fx-opacity-900 (900 sibling groups with opacity, each a layer)", () => Open + Repeat("<g opacity=\"0.5\">" + Rect + "/></g>", 900) + Close, null),
    ];

    public static TheoryData<string> Cases() => [.. Files.Select(f => f.Name)];

    [Theory]
    [MemberData(nameof(Cases))]
    public void Is_refused_or_drawn_and_never_hangs(string name)
    {
        var file = Files.Single(f => f.Name == name);
        var svg = file.Svg();
        var outcome = ReadAndDraw(svg);
        output.WriteLine($"{file.Name}: {svg.Length:N0} chars, {outcome.Result} in {outcome.Elapsed.TotalMilliseconds:N0} ms");

        outcome.Elapsed.Should().BeLessThan(MayTake, file.Name);
        if (file.RefusedFor is { } reason)
        {
            outcome.Result.Should().StartWith("refused:").And.Contain(reason, file.Name);
        }
        else
        {
            // Drawn in full, or stopped by the drawing budget with nothing half-drawn: both are answers.
            outcome.Result.Should().BeOneOf("Drawn", "OverBudget");
        }
    }

    [Fact]
    public void The_hostile_files_are_all_there()
    {
        // A list that lost its entries would pass every case above.
        Files.Length.Should().BeGreaterThanOrEqualTo(45);
        Files.Select(f => f.Name).Should().OnlyHaveUniqueItems();
        Files.Count(f => f.RefusedFor is null).Should().BeGreaterThanOrEqualTo(8);
        Files.Count(f => f.RefusedFor is not null).Should().BeGreaterThanOrEqualTo(30);
    }

    [Fact]
    public void The_heaviest_files_the_limits_allow_are_drawn_or_stopped_by_the_budget_at_256_pixels()
    {
        // At 256 px the spike's heaviest legal file took 6 s before the drawing budget existed (#600).
        foreach (var name in new[] { "fx-heaviest-max", "fx-nested-4", "fx-graph-max", "fx-mask-max", "fx-region-1e9", "fx-opacity-900", "fx-layers-16", "path-64k", "dash-0.001" })
        {
            var file = Files.Single(f => f.Name.StartsWith(name + " ", StringComparison.Ordinal));
            var outcome = ReadAndDraw(file.Svg(), 256);
            output.WriteLine($"{name} at 256 px: {outcome.Result} in {outcome.Elapsed.TotalMilliseconds:N0} ms");
            outcome.Result.Should().BeOneOf("Drawn", "OverBudget");
            outcome.Elapsed.Should().BeLessThan(MayTake, name);
        }
    }

    [Fact]
    public void A_file_that_is_stopped_by_the_budget_draws_nothing()
    {
        var svg = Files.Single(f => f.Name.StartsWith("fx-heaviest-max ", StringComparison.Ordinal)).Svg();
        var doc = SvgReader.Read("icons/heavy.svg", svg);
        using var surface = SKSurface.Create(new SKImageInfo(256, 256, SKColorType.Rgba8888, SKAlphaType.Premul));
        surface.Canvas.Clear(SKColors.Transparent);
        var result = SvgPainter.Draw(surface.Canvas, doc, new SKRect(0, 0, 256, 256), new SKColor(0, 0, 0));
        if (result == SvgDrawResult.OverBudget)
        {
            using var bitmap = SKBitmap.FromImage(surface.Snapshot());
            bitmap.Pixels.Should().OnlyContain(p => p.Alpha == 0, "a drawing stopped part way leaves nothing on the canvas");
        }
        else
        {
            result.Should().Be(SvgDrawResult.Drawn);
        }
    }

    /// <summary>Reads and draws one file on its own thread, so a hang fails the test and doesn't stop the run.</summary>
    private static (string Result, TimeSpan Elapsed) ReadAndDraw(string svg, int size = 64)
    {
        var result = "not finished";
        var watch = Stopwatch.StartNew();
        var worker = new Thread(() =>
        {
            try
            {
                var doc = SvgReader.Read("icons/hostile.svg", svg);
                using var surface = SKSurface.Create(new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Premul));
                surface.Canvas.Clear(SKColors.Transparent);
                result = SvgPainter.Draw(surface.Canvas, doc, new SKRect(0, 0, size, size), new SKColor(0, 0, 0)).ToString();
            }
            catch (SvgRefusedException ex)
            {
                result = "refused: " + ex.Message;
            }
            catch (Exception ex)
            {
                result = "crashed: " + ex.GetType().Name + ": " + ex.Message;
            }
        })
        { IsBackground = true };
        worker.Start();
        if (!worker.Join(Hang)) Assert.Fail($"hung: still reading or drawing after {Hang.TotalSeconds:N0} s");
        return (result, watch.Elapsed);
    }
}
