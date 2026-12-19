using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.App.Vault;
using PolyTerm.App.Views;
using PolyTerm.Engine.Credentials;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Covers how <see cref="BitwardenLoginDialog"/> opens for each session state.</summary>
public sealed class BitwardenLoginDialogTests
{
    /// <summary>
    /// Issue #384: the dialog is how to log in again from an unlocked session, so it mustn't call the vault locked.
    /// The email is already known, so only the password is asked for.
    /// </summary>
    [AvaloniaFact]
    public void WhenAlreadyUnlocked_OffersToLogInAgain_WithoutAskingForTheEmail()
    {
        using var client = new BitwardenApiClient(
            new BitwardenProviderOptions { BaseUrl = "http://localhost:1" },
            new OsKeychainProvider(NullLogger<OsKeychainProvider>.Instance),
            NullLogger<BitwardenApiClient>.Instance);

        var dialog = new BitwardenLoginDialog(client, BitwardenAuthStatus.Unlocked);

        dialog.FindControl<TextBlock>("HeadingText")!.Text.Should().Contain("already unlocked").And.Contain("log in again");
        dialog.FindControl<StackPanel>("EmailPanel")!.IsVisible.Should().BeFalse();
    }

    // The tests below use the real OS keychain, with a throwaway account. Same rule as the Engine's keychain tests:
    // Windows, and macOS outside CI.
    private static bool KeychainCanRun =>
        OperatingSystem.IsWindows()
        || (OperatingSystem.IsMacOS() && !string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase));

    private const string KeychainSkipReason = "uses the real OS keychain - only run on Windows, and on macOS outside CI.";

    /// <summary>
    /// Issue #553: after a refused auto-unlock, the dialog asks for the email again with the last one prefilled. A device
    /// still remembered for it starts the box ticked, and unticking it forgets the device after the login.
    /// </summary>
    [AvaloniaFact]
    public async Task WithARememberedDevice_StartsTicked_AndUntickingForgetsTheDevice()
    {
        Assert.SkipUnless(KeychainCanRun, KeychainSkipReason);

        using var client = MakeClient();
        var email = UniqueEmail();
        var target = client.BuildKeychainTarget(email);
        await new OsKeychainProvider(NullLogger<OsKeychainProvider>.Instance)
            .WriteAsync(target, email, "{}", TestContext.Current.CancellationToken);
        var lastEmail = App.Settings.Get(BitwardenVault.LastEmail);
        try
        {
            App.Settings.Set(BitwardenVault.LastEmail, email);
            var dialog = new BitwardenLoginDialog(client, BitwardenAuthStatus.Unauthenticated);
            var remember = dialog.FindControl<CheckBox>("RememberDeviceCheckBox")!;

            (await dialog.RememberedAtOpen).Should().BeTrue();
            remember.IsChecked.Should().BeTrue();

            remember.IsChecked = false;
            await dialog.ApplyRememberChoiceAsync();

            (await client.IsDeviceRememberedAsync(email, TestContext.Current.CancellationToken)).Should().BeFalse();
        }
        finally
        {
            App.Settings.Set(BitwardenVault.LastEmail, lastEmail);
            await OsKeychainProvider.DeleteAsync(target, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Issue #553: with nothing remembered, remembering stays opt-in, and an unticked login touches no entry.</summary>
    [AvaloniaFact]
    public async Task WithNoRememberedDevice_StartsUnticked()
    {
        Assert.SkipUnless(KeychainCanRun, KeychainSkipReason);

        using var client = MakeClient();
        var lastEmail = App.Settings.Get(BitwardenVault.LastEmail);
        try
        {
            App.Settings.Set(BitwardenVault.LastEmail, UniqueEmail());
            var dialog = new BitwardenLoginDialog(client, BitwardenAuthStatus.Unauthenticated);

            (await dialog.RememberedAtOpen).Should().BeFalse();
            dialog.FindControl<CheckBox>("RememberDeviceCheckBox")!.IsChecked.Should().BeFalse();
        }
        finally
        {
            App.Settings.Set(BitwardenVault.LastEmail, lastEmail);
        }
    }

    private static BitwardenApiClient MakeClient() =>
        new(new BitwardenProviderOptions { BaseUrl = "http://localhost:1" },
            new OsKeychainProvider(NullLogger<OsKeychainProvider>.Instance),
            NullLogger<BitwardenApiClient>.Instance);

    private static string UniqueEmail() => $"test-{Guid.NewGuid():N}@example.com";
}
