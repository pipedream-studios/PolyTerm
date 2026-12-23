using System.IO;

namespace PolyTerm.App.Updates;

/// <summary>A downloaded update that has passed every check in <see cref="Updater.DownloadAsync"/>. Disposing it deletes it.</summary>
/// <param name="FilePath">The package, alone in a temporary folder that only this user can use.</param>
internal sealed record VerifiedUpdate(ReleaseVersion Version, string FilePath) : IDisposable
{
    public void Dispose() => Updater.DeleteFolder(Path.GetDirectoryName(FilePath)!);
}
