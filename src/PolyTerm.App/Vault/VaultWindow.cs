using Avalonia.Controls;

namespace PolyTerm.App.Vault;

// What Vault Provider and a vault definition say to each other (issue #646), so the window names no vault.

/// <summary>A line about a vault for Vault Provider to show.</summary>
/// <param name="Ok">Whether it's good news.</param>
/// <param name="Message">The line.</param>
internal sealed record VaultReport(bool Ok, string Message);

/// <summary>A button Vault Provider shows for a vault.</summary>
/// <param name="Id">Names the button, such as <c>keepass.pair</c>.</param>
/// <param name="Label">What the button says.</param>
/// <param name="RunAsync">What it does, on the UI thread. Returns the line to show, or null to say nothing.</param>
internal sealed record VaultWindowAction(string Id, string Label, Func<Task<VaultReport?>> RunAsync)
{
    /// <summary>Starts the message shown if it throws; "<c>Label</c> failed" when not set.</summary>
    public string? Failure { get; init; }
}

/// <summary>What a definition can reach from Vault Provider.</summary>
/// <param name="owner">The window, to open a dialog over.</param>
/// <param name="services">This run's services; null without them.</param>
/// <param name="settings">The saved settings.</param>
/// <param name="vault">The vault asking.</param>
/// <param name="typed">What's typed in a setting's box.</param>
internal sealed class VaultWindowContext(
    Window owner, IServiceProvider? services, AppSettings settings, VaultDefinition vault,
    Func<VaultSetting, string?> typed)
{
    public Window Owner => owner;

    public IServiceProvider? Services => services;

    public AppSettings Settings => settings;

    /// <summary>Whether this is the saved choice. A vault chosen but not saved and restarted has no provider yet.</summary>
    public bool IsChosen => string.Equals(settings.VaultProvider, vault.Id, StringComparison.OrdinalIgnoreCase);

    /// <summary>The value typed for <paramref name="setting"/>, saved or not; false if it isn't one.</summary>
    public bool TryRead<T>(VaultSetting<T> setting, out T value) => setting.TryParse(typed(setting), out value);
}
