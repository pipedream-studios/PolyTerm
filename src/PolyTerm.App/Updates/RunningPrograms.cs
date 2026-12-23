using System.ComponentModel;
using System.Diagnostics;

namespace PolyTerm.App.Updates;

/// <summary>Finds running programs that an update would get in the way of.</summary>
internal static class RunningPrograms
{
    /// <summary>The paths of the running programs called <paramref name="name"/>. Null for one that can't be read.</summary>
    public static List<string?> Paths(string name, bool exceptThis = false)
    {
        var paths = new List<string?>();
        foreach (var process in Process.GetProcessesByName(name))
        {
            using (process)
            {
                if (exceptThis && process.Id == Environment.ProcessId) continue;
                try
                {
                    paths.Add(process.MainModule?.FileName);
                }
                catch (InvalidOperationException)
                {
                    // It has just ended.
                }
                catch (Win32Exception)
                {
                    paths.Add(null);
                }
            }
        }
        return paths;
    }
}
