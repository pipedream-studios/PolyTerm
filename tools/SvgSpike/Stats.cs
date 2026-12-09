using System.Xml;

namespace SvgSpike;

/// <summary>File size, element count, nesting depth and longest path data for every SVG under a folder, to choose limits from real icons.</summary>
public static class Stats
{
    public static int Run(string root)
    {
        var rows = new List<(string Pack, long Bytes, int Elements, int Depth, int PathChars, int Gradients)>();
        foreach (var file in Directory.EnumerateFiles(root, "*.svg", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(root, file);
            var pack = rel.Split(Path.DirectorySeparatorChar)[0];
            long bytes; try { bytes = new FileInfo(file).Length; } catch { continue; }
            int el = 0, depth = 0, maxDepth = 0, maxPath = 0, grads = 0;
            try
            {
                using var r = XmlReader.Create(file, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
                while (r.Read())
                    if (r.NodeType == XmlNodeType.Element)
                    {
                        el++; if (!r.IsEmptyElement) { depth++; maxDepth = Math.Max(maxDepth, depth); }
                        if (r.LocalName is "linearGradient" or "radialGradient") grads++;
                        if (r.LocalName == "path" && r.GetAttribute("d") is { } d) maxPath = Math.Max(maxPath, d.Length);
                    }
                    else if (r.NodeType == XmlNodeType.EndElement) depth--;
            }
            catch (Exception) { continue; }
            rows.Add((pack, bytes, el, maxDepth, maxPath, grads));
        }
        static long P(IEnumerable<long> v, double p) { var a = v.Order().ToArray(); return a.Length == 0 ? 0 : a[Math.Min(a.Length - 1, (int)(p * a.Length))]; }
        Console.WriteLine($"{"pack",-22} {"files",6} | bytes p50/p99/max | elements p50/p99/max | depth p99/max | longest path p99/max");
        foreach (var g in rows.GroupBy(r => r.Pack).OrderBy(g => g.Key).Append(null!))
        {
            var set = g is null ? rows : g.ToList();
            Console.WriteLine($"{(g is null ? "ALL" : g.Key),-22} {set.Count,6} | {P(set.Select(r => r.Bytes), .5),7}/{P(set.Select(r => r.Bytes), .99),7}/{P(set.Select(r => r.Bytes), 1),8} | {P(set.Select(r => (long)r.Elements), .5),4}/{P(set.Select(r => (long)r.Elements), .99),5}/{P(set.Select(r => (long)r.Elements), 1),6} | {P(set.Select(r => (long)r.Depth), .99),3}/{P(set.Select(r => (long)r.Depth), 1),3} | {P(set.Select(r => (long)r.PathChars), .99),6}/{P(set.Select(r => (long)r.PathChars), 1),7}");
        }
        Console.WriteLine();
        foreach (var (name, pick, limits) in new (string, Func<(string Pack, long Bytes, int Elements, int Depth, int PathChars, int Gradients), long>, long[])[] { ("bytes", r => r.Bytes, [32768, 65536, 131072, 262144, 524288]), ("elements", r => r.Elements, [500, 1000, 2000, 4000]), ("depth", r => r.Depth, [12, 16, 32]), ("longest path", r => r.PathChars, [16384, 65536, 131072, 262144]) })
            Console.WriteLine($"within limit, {name}: " + string.Join("   ", limits.Select(l => $"<= {l}: {100.0 * rows.Count(r => pick(r) <= l) / rows.Count:0.00}% ({rows.Count(r => pick(r) > l)} over)")));
        return 0;
    }
}
