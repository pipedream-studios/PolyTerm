using System.IO;

namespace PolyTerm.App.Updates;

/// <summary>The folders <c>install.sh</c> used, which it writes into the install folder (issue #693). See docs/packaging.md.</summary>
internal sealed record InstallRecord(bool System, string InstallFolder, string BinFolder, string DataFolder)
{
    public const string FileName = "install-record.txt";

    /// <summary>What to give the new version's <c>install.sh</c>, so that it uses the same folders.</summary>
    public string[] Arguments =>
        [.. System ? ["--system"] : Array.Empty<string>(), "--install-dir", InstallFolder, "--bin-dir", BinFolder, "--data-dir", DataFolder];

    /// <summary>
    /// The record in <paramref name="folder"/>. Null when there's none, or when it's for another folder because this one
    /// was moved or copied: the links and the menu entry then don't lead here.
    /// </summary>
    public static InstallRecord? Read(string folder)
    {
        string text;
        try
        {
            text = File.ReadAllText(Path.Combine(folder, FileName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        var values = new Dictionary<string, string>();
        foreach (var line in text.Split('\n'))
        {
            var equals = line.IndexOf('=');
            if (equals > 0 && line[0] != '#') values[line[..equals]] = line[(equals + 1)..];
        }
        if (values.GetValueOrDefault("format") != "1"
            || values.GetValueOrDefault("install-dir") is not ['/', ..] install
            || values.GetValueOrDefault("bin-dir") is not ['/', ..] bin
            || values.GetValueOrDefault("data-dir") is not ['/', ..] data)
            return null;

        // PolyTerm knows its own folder with the symlinks followed, and install.sh writes it down as it was given.
        return UnixUpdate.RealPath(install) is { } real && real == UnixUpdate.RealPath(folder)
            ? new InstallRecord(values.GetValueOrDefault("system") == "1", install, bin, data)
            : null;
    }
}
