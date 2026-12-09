using System.Reflection;

namespace SvgSpike;

public static class Api
{
    public static int Run(string pattern)
    {
        var rx = new System.Text.RegularExpressions.Regex(pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        foreach (var name in new[] { "Svg.Skia", "Svg.Model", "Svg.Custom", "Svg.SceneGraph", "ShimSkiaSharp" })
        {
            Assembly asm;
            try { asm = Assembly.Load(name); } catch { continue; }
            Console.WriteLine($"== {asm.GetName().Name} {asm.GetName().Version}");
            foreach (var t in asm.GetTypes().Where(t => t.IsPublic || t.IsNestedPublic))
            {
                foreach (var m in t.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                    if (rx.IsMatch(m.Name) || (m is MethodBase mb && mb.GetParameters().Any(p => rx.IsMatch(p.Name ?? ""))))
                        Console.WriteLine($"{t.FullName}.{m.Name} ({m.MemberType})");
            }
        }
        return 0;
    }
}

public static class ApiType
{
    public static int Run(string typePattern)
    {
        var rx = new System.Text.RegularExpressions.Regex(typePattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        foreach (var name in new[] { "Svg.Skia", "Svg.Model", "Svg.Custom" })
        {
            var asm = Assembly.Load(name);
            foreach (var t in asm.GetTypes().Where(t => rx.IsMatch(t.Name)))
            {
                Console.WriteLine($"== {t.FullName}" + (t.IsEnum ? " enum: " + string.Join(", ", Enum.GetNames(t)) : ""));
                if (t.IsEnum) continue;
                foreach (var m in t.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly).Where(m => m is PropertyInfo or FieldInfo))
                    Console.WriteLine($"   {m.MemberType} {m.Name}" + (m is PropertyInfo p ? $" : {p.PropertyType.Name}" : ""));
            }
        }
        return 0;
    }
}
