namespace PolyTerm.App.Updates;

/// <summary>
/// Installs an update on one platform (issue #690). Each has its own: #691 for Windows, #692 for macOS and #693 for
/// Linux. Where none is registered, PolyTerm offers the download page in place of updating itself.
/// </summary>
internal interface IUpdateInstaller
{
    /// <summary>The end of the name of the file it installs, which depends on how PolyTerm was installed: <c>.msi</c>, for example.</summary>
    string FileExtension { get; }

    /// <summary>
    /// Why this copy of PolyTerm can't update itself, for the user, such as a folder that can't be written to. Null
    /// when it can.
    /// </summary>
    string? Obstacle { get; }

    /// <summary>What the user should know before choosing to update, such as what else it will close. Null when there's nothing.</summary>
    string? Notice => null;

    /// <summary>
    /// Gets everything ready and starts what will install the update once PolyTerm has closed, which the caller sees
    /// to. It owns <paramref name="update"/> from when it returns, and has to delete it. If it throws, nothing
    /// has been started or changed.
    /// </summary>
    Task StartAsync(VerifiedUpdate update, CancellationToken cancel);
}
