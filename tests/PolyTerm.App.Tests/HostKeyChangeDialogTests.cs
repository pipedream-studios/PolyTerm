using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using AwesomeAssertions;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>The changed-key dialog, for SSH keys and RDP certificates (issue #350).</summary>
public sealed class HostKeyChangeDialogTests
{
    // The bytes 1, 2, 255 and 3, 4, 254.
    private const string Known = "AQL/";
    private const string New = "AwT+";

    private static HostKeyChangeInfo Info(string algorithm, string? knownAlgorithm = null, string known = Known) =>
        new("example.test", 3389, algorithm, knownAlgorithm ?? algorithm, known, DateTimeOffset.UtcNow, New);

    private static string? Text(Window dialog, string name) => dialog.FindControl<TextBlock>(name)!.Text;

    private static string? Fingerprint(Window dialog, string name) => dialog.FindControl<TextBox>(name)!.Text;

    [AvaloniaFact]
    public void ACertificate_IsCalledOneAndShownInHex()
    {
        var dialog = new HostKeyChangeDialog(Info(HostKeyInfo.TlsCertificateAlgorithm));

        dialog.Title.Should().Be("Certificate changed");
        Text(dialog, "HeadlineLabel").Should().Be("The certificate for example.test:3389 has changed.");
        Text(dialog, "ExplanationLabel").Should().Contain("different certificate").And.Contain("intercepting");
        Text(dialog, "NewHeaderLabel").Should().Be("New certificate (presented now)");
        Fingerprint(dialog, "KnownFingerprintBox").Should().Be("SHA256:01:02:FF");
        Fingerprint(dialog, "NewFingerprintBox").Should().Be("SHA256:03:04:FE");
    }

    [AvaloniaFact]
    public void AnSshKey_IsCalledAKeyAndShownInBase64()
    {
        var dialog = new HostKeyChangeDialog(Info("ssh-ed25519"));

        dialog.Title.Should().Be("Host key changed");
        Text(dialog, "HeadlineLabel").Should().Be("The host key for example.test:3389 has changed (ssh-ed25519).");
        Text(dialog, "ExplanationLabel").Should().Contain("different key").And.NotContain("certificate");
        Fingerprint(dialog, "NewFingerprintBox").Should().Be($"SHA256:{New}");
    }

    [AvaloniaFact]
    public void AKeyOfAnotherType_SaysSo_AndShowsBothTypes()
    {
        var dialog = new HostKeyChangeDialog(Info("ssh-rsa", knownAlgorithm: "ssh-ed25519"));

        Text(dialog, "HeadlineLabel").Should().Be("The host key for example.test:3389 has changed, and so has its type.");
        Text(dialog, "ExplanationLabel").Should().Contain("different type of key").And.Contain("intercepting");
        Text(dialog, "KnownHeaderLabel").Should().StartWith("Known ssh-ed25519 key (first seen ");
        Text(dialog, "NewHeaderLabel").Should().Be("New ssh-rsa key (presented now)");
    }

    /// <summary>An RSA key saved by an earlier version, under the name of the signature it made.</summary>
    [AvaloniaFact]
    public void AnRsaKeyRecordedUnderASignatureName_IsTheSameType()
    {
        var dialog = new HostKeyChangeDialog(Info("ssh-rsa", knownAlgorithm: "rsa-sha2-512"));

        Text(dialog, "HeadlineLabel").Should().Be("The host key for example.test:3389 has changed (ssh-rsa).");
        Text(dialog, "NewHeaderLabel").Should().Be("New key (presented now)");
    }

    /// <summary>Issue #431: an earlier version's record is MD5, and mustn't be labelled as anything else.</summary>
    [AvaloniaFact]
    public void AKnownKeySavedAsMd5_IsShownAsMd5()
    {
        // The bytes 0 to 15.
        var dialog = new HostKeyChangeDialog(Info("ssh-ed25519", known: "AAECAwQFBgcICQoLDA0ODw=="));

        Fingerprint(dialog, "KnownFingerprintBox").Should().Be("MD5:00:01:02:03:04:05:06:07:08:09:0a:0b:0c:0d:0e:0f");
        Fingerprint(dialog, "NewFingerprintBox").Should().Be($"SHA256:{New}");
        Text(dialog, "KnownHeaderLabel").Should().EndWith("; saved as MD5 by an earlier version)");
    }

    [AvaloniaFact]
    public async Task TheAnswer_IsWhatWasClicked()
    {
        var owner = new Window();
        owner.Show();
        var dialog = new HostKeyChangeDialog(Info(HostKeyInfo.TlsCertificateAlgorithm));

        var answer = HostKeyChangePromptService.ShowAsync(dialog, owner, TestContext.Current.CancellationToken);
        dialog.FindControl<Button>("TrustOnceButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        (await answer).Should().Be(HostKeyChangeChoice.TrustOnce);
    }

    [AvaloniaFact]
    public async Task GivingUpOnTheConnect_ClosesTheDialogAsDisconnect()
    {
        var owner = new Window();
        owner.Show();
        var dialog = new HostKeyChangeDialog(Info(HostKeyInfo.TlsCertificateAlgorithm));
        var closed = false;
        dialog.Closed += (_, _) => closed = true;
        using var connect = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var answer = HostKeyChangePromptService.ShowAsync(dialog, owner, connect.Token);
        // From another thread, as the session's cancellation comes.
        await Task.Run(connect.Cancel, TestContext.Current.CancellationToken);

        (await answer.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken))
            .Should().Be(HostKeyChangeChoice.Disconnect);
        closed.Should().BeTrue();
    }

    [AvaloniaFact]
    public async Task AConnectAlreadyGivenUp_ShowsNoDialog()
    {
        var owner = new Window();
        owner.Show();
        var dialog = new HostKeyChangeDialog(Info(HostKeyInfo.TlsCertificateAlgorithm));
        var opened = false;
        dialog.Opened += (_, _) => opened = true;

        var choice = await HostKeyChangePromptService.ShowAsync(dialog, owner, new CancellationToken(canceled: true));

        choice.Should().Be(HostKeyChangeChoice.Disconnect);
        opened.Should().BeFalse();
    }
}
