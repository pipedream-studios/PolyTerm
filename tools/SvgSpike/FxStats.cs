namespace SvgSpike;

/// <summary>For every file in a list that reads with masks and filters on and loose limits: how many filtered and masked elements,
/// the largest filter graph, blur and morphology radius. Used to choose the limits from real icons.</summary>
public static class FxStats
{
    /// <summary>Draws each file at a size with no budget and prints its layer cost and the time, to choose the budget.</summary>
    public static int Cost(string tsv, int size)
    {
        SkiaPainter.BudgetFactor = 1e12; SkiaPainter.BudgetMax = long.MaxValue;
        SvgDrawing.UseSkia = true;
        var options = new SvgOptions { Gradients = true, Use = true, ClipPath = true, Masks = true, Filters = true };
        Console.WriteLine("id\tcost\tcostPerArea\tms");
        foreach (var line in File.ReadLines(tsv))
        {
            var parts = line.Split('\t');
            try
            {
                var doc = new SvgReader(options).Read(File.ReadAllText(parts[1]));
                if (doc.FilterUses + doc.MaskUses == 0) continue;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                OwnRenderer.Render(doc, size, size);
                Console.WriteLine($"{parts[0]}\t{doc.LayerCost}\t{(double)doc.LayerCost / (size * size):0.0}\t{sw.ElapsedMilliseconds}");
            }
            catch (Exception e) when (e is SvgRefused or IOException) { }
        }
        return 0;
    }

    public static int Run(string tsv)
    {
        var options = new SvgOptions
        {
            Gradients = true, Use = true, ClipPath = true, Masks = true, Filters = true,
            MaxBlur = 1e9, MaxMorphology = 1e9, MaxFilterPrimitives = 10_000, MaxBytes = 100_000_000, MaxElements = 1_000_000,
        };
        Console.WriteLine("id\tfilterUses\tmaskUses\tfilterGraph\tmaxBlur\tmaxMorph\telements\tblurPerViewBox");
        foreach (var line in File.ReadLines(tsv))
        {
            var parts = line.Split('\t');
            try
            {
                var doc = new SvgReader(options).Read(File.ReadAllText(parts[1]));
                if (doc.FilterUses + doc.MaskUses > 0)
                    Console.WriteLine($"{parts[0]}\t{doc.FilterUses}\t{doc.MaskUses}\t{doc.MaxFilterGraph}\t{doc.MaxBlur}\t{doc.MaxMorph}\t{doc.Elements}\t{doc.MaxBlur / Math.Max(doc.ViewBox.Width, doc.ViewBox.Height):0.000}");
            }
            catch (Exception e) when (e is SvgRefused or IOException) { }
        }
        return 0;
    }
}
