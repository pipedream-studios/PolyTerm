using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Microsoft.Extensions.DependencyInjection;
using PolyTerm.App.Import;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;

namespace PolyTerm.App.Views;

/// <summary>Importing connections into the main window's tree, from mRemoteNG and MobaXterm.</summary>
/// <param name="window">The main window, which the file picker and the question for a master password open over.</param>
internal sealed class WindowImports(Window window)
{
    /// <summary>
    /// Prompts for an mRemoteNG confCons.xml file, imports it via <see cref="MRemoteNgImporter"/>
    /// (trying mRemoteNG's default master password first, then prompting for a real one if that
    /// fails to decrypt anything), writes any decrypted passwords to the OS keychain, persists the
    /// resulting profiles (folders before their children), reloads the tree, and reports a summary.
    /// </summary>
    internal async Task ImportMRemoteNgAsync()
    {
        if (window.DataContext is not MainViewModel vm) return;

        var files = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title          = "Import mRemoteNG Connections",
            AllowMultiple  = false,
            FileTypeFilter =
            [
                new FilePickerFileType("mRemoteNG XML") { Patterns = ["confCons.xml", "*.xml"] },
                new FilePickerFileType("All files")     { Patterns = ["*"] },
            ],
        });

        if (files.Count == 0) return;

        var path       = files[0].Path.LocalPath;
        var store      = App.Services.GetRequiredService<IProfileStore>();
        var credWriter = App.Services.GetService<ICredentialWriter>();

        ImportResult result;
        try { result = MRemoteNgImporter.Import(path); }
        catch (Exception ex)
        {
            vm.ConnectionError = $"Import failed: {ex.Message}";
            return;
        }

        if (result.PasswordDecryptFailedCount > 0)
        {
            var masterPassword = await new InputDialog(
                $"mRemoteNG Master Password ({result.PasswordDecryptFailedCount} password(s) need it — blank to skip)",
                "").ShowDialog<string?>(window);

            if (!string.IsNullOrEmpty(masterPassword))
            {
                try { result = MRemoteNgImporter.Import(path, masterPassword); }
                catch (Exception ex)
                {
                    vm.ConnectionError = $"Import failed: {ex.Message}";
                    return;
                }
            }
        }

        // Persist — parents are always before children in the list (depth-first walk).
        // Attach a decrypted password's credential before saving so it's written in one pass.
        var importedPasswordCount = await PersistMRemoteNgImportAsync(result, store, credWriter);

        await vm.ConnectionTree.LoadCommand.ExecuteAsync(null);

        var msg = result.Summarise("protocol");
        if (importedPasswordCount > 0)
            msg += $" · {importedPasswordCount} password{(importedPasswordCount == 1 ? "" : "s")} imported";
        if (result.PasswordDecryptFailedCount > 0)
            msg += $" · {result.PasswordDecryptFailedCount} password{(result.PasswordDecryptFailedCount == 1 ? "" : "s")} could not be decrypted (wrong master password?)";
        vm.ImportResult = msg;
    }

    /// <summary>
    /// Persists imported profiles (folders before children), writing any decrypted connection or
    /// folder passwords to <paramref name="credWriter"/> and attaching the resulting
    /// <see cref="CredentialReference"/> before saving each profile.
    /// </summary>
    internal static async Task<int> PersistMRemoteNgImportAsync(
        ImportResult result,
        IProfileStore store,
        ICredentialWriter? credWriter,
        CancellationToken ct = default)
    {
        var importedPasswordCount = 0;
        foreach (var profile in result.Profiles)
        {
            if (credWriter is not null && result.DecryptedPasswords.TryGetValue(profile.Id, out var password))
            {
                var username = ProfileInheritance.TryGetNonEmptyUsername(profile.Settings, out var u) ? u : "";
                profile.Credential = await credWriter.WriteAsync($"PolyTerm/{profile.Id}", username, password, ct);
                importedPasswordCount++;
            }
            await store.SaveAsync(profile, ct);
        }
        return importedPasswordCount;
    }

    /// <summary>
    /// Prompts for a MobaXterm .mxtsessions file, imports it via <see cref="MobaXtermImporter"/>,
    /// persists the resulting profiles (folders before their children), reloads the tree, and
    /// reports a summary (imported/skipped counts; passwords are never imported).
    /// </summary>
    internal async Task ImportMobaXtermAsync()
    {
        if (window.DataContext is not MainViewModel vm) return;

        var files = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title          = "Import MobaXterm Sessions",
            AllowMultiple  = false,
            FileTypeFilter =
            [
                new FilePickerFileType("MobaXterm Sessions") { Patterns = ["*.mxtsessions"] },
                new FilePickerFileType("All files")           { Patterns = ["*"] },
            ],
        });

        if (files.Count == 0) return;

        var store = App.Services.GetRequiredService<IProfileStore>();
        ImportResult result;
        try
        {
            var path = files[0].Path.LocalPath;
            result = MobaXtermImporter.Import(path);
        }
        catch (Exception ex)
        {
            vm.ConnectionError = $"Import failed: {ex.Message}";
            return;
        }

        foreach (var profile in result.Profiles)
            await store.SaveAsync(profile);

        await vm.ConnectionTree.LoadCommand.ExecuteAsync(null);

        vm.ImportResult = result.Summarise("session type") + " · Passwords were not imported";
    }
}
