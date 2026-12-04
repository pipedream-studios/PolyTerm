using AwesomeAssertions;
using PolyTerm.App.Vault;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// The status bar's keyring item (issue #489): the text, colour and actions for each Linux keyring problem, when the
/// monitor checks, and the parts of the check that need no D-Bus.
/// </summary>
public sealed class KeyringStatusTests
{
    private static readonly DateTimeOffset s_now = new(2026, 12, 4, 9, 30, 0, TimeSpan.Zero);

    private static VaultStatus? Describe(KeyringProblem problem, string? name = null, string? error = null) =>
        KeyringStatusDescriber.Describe(new KeyringState(problem, name, error), s_now);

    // ----- What each state shows -----

    [Theory]
    [InlineData(KeyringProblem.SecretToolMissing, "Keyring: secret-tool missing", VaultSeverity.Danger, "vault.problem", VaultAction.KeyringHelp)]
    [InlineData(KeyringProblem.NoSecretService, "Keyring: Not available", VaultSeverity.Danger, "vault.problem", VaultAction.KeyringHelp)]
    [InlineData(KeyringProblem.NoDefaultKeyring, "Keyring: Not set up", VaultSeverity.Warning, "vault.locked", VaultAction.KeyringHelp)]
    [InlineData(KeyringProblem.Locked, "Keyring: Locked", VaultSeverity.Warning, "vault.locked", VaultAction.KeyringUnlock)]
    public void EachProblem_HasItsText_Colour_Icon_AndClickAction(
        KeyringProblem problem, string text, VaultSeverity severity, string icon, VaultAction click)
    {
        var status = Describe(problem)!;

        status.Text.Should().Be(text);
        status.Severity.Should().Be(severity);
        status.IconId.Should().Be(icon);
        status.PrimaryAction.Should().Be(click);
        status.AccessibleName.Should().Be($"Linux keyring, {text}. Click: {VaultStatusDescriber.Label(click)}");
    }

    [Fact]
    public void Menus_OfferUnlockWhenLocked_AndWhatToDoOtherwise_EachWithRefresh()
    {
        Describe(KeyringProblem.Locked)!.MenuActions.Should().Equal(VaultAction.KeyringUnlock, VaultAction.Refresh);
        foreach (var problem in new[] { KeyringProblem.SecretToolMissing, KeyringProblem.NoSecretService, KeyringProblem.NoDefaultKeyring })
            Describe(problem)!.MenuActions.Should().Equal(VaultAction.KeyringHelp, VaultAction.Refresh);

        VaultStatusDescriber.Label(VaultAction.KeyringUnlock).Should().Be("Unlock Keyring…");
        VaultStatusDescriber.Label(VaultAction.KeyringHelp).Should().Be("What to Do…");
    }

    [Fact]
    public void IsHidden_WhenNothingIsWrong_OrBeforeTheFirstCheck()
    {
        Describe(KeyringProblem.None).Should().BeNull();
        KeyringStatusDescriber.Describe(null, s_now).Should().BeNull();
    }

    [Fact]
    public void Tooltip_NamesTheLockedKeyring_AndWhenItWasChecked()
    {
        var tooltip = Describe(KeyringProblem.Locked, name: "Login")!.Tooltip;

        tooltip.Should().Contain("The default keyring, “Login”, is locked");
        tooltip.Should().Contain("Unlock Keyring… asks now");
        tooltip.Should().Contain("Last checked");
    }

    [Fact]
    public void Tooltip_SaysWhatTheSystemReported_WhenTheCheckFailed()
    {
        Describe(KeyringProblem.NoSecretService, error: "There's no D-Bus session bus.")!.Tooltip
            .Should().Contain("The system reported: There's no D-Bus session bus.");
    }

    [Fact]
    public void Help_SaysWhatToInstall_OrHowToSetUpAKeyring()
    {
        KeyringStatusDescriber.Help(new KeyringState(KeyringProblem.SecretToolMissing)).Should().Contain("libsecret-tools");
        KeyringStatusDescriber.Help(new KeyringState(KeyringProblem.NoSecretService)).Should().Contain("gnome-keyring");
        KeyringStatusDescriber.Help(new KeyringState(KeyringProblem.NoDefaultKeyring))
            .Should().Contain("xrdp").And.Contain("blank password is stored unencrypted");
    }

    // ----- The monitor -----

    private sealed class FakeKeyring : IKeyringService
    {
        public KeyringState Next { get; set; } = new(KeyringProblem.Locked, "Login");
        public int Checks { get; private set; }
        public TaskCompletionSource? Gate { get; set; }
        public Exception? Throw { get; set; }

        public async Task<KeyringState> CheckAsync(CancellationToken ct = default)
        {
            Checks++;
            if (Gate is { } gate) await gate.Task.WaitAsync(ct);
            if (Throw is { } ex) throw ex;
            return Next;
        }

        public Task<bool> UnlockAsync(CancellationToken ct = default) => Task.FromResult(true);
    }

    private static KeyringStatusMonitor Monitor(IKeyringService? keyring) =>
        new(keyring, () => s_now, action => action());

    [Fact]
    public async Task Monitor_WithNoKeyringToCheck_NeverShows()
    {
        using var monitor = Monitor(null);

        await monitor.StartAsync();
        await monitor.OnWindowActivatedAsync();
        await monitor.RefreshAsync();

        monitor.HasStatus.Should().BeFalse();
        monitor.State.Should().BeNull();
    }

    [Fact]
    public async Task Monitor_ShowsAProblem_AndHidesOnceItsFixed()
    {
        var keyring = new FakeKeyring();
        using var monitor = Monitor(keyring);

        await monitor.StartAsync();
        monitor.Status!.Text.Should().Be("Keyring: Locked");
        monitor.State.Should().Be(new KeyringState(KeyringProblem.Locked, "Login"));

        keyring.Next = new KeyringState(KeyringProblem.None);
        await monitor.OnWindowActivatedAsync();
        monitor.HasStatus.Should().BeFalse();
    }

    [Fact]
    public async Task Monitor_ChecksOnEveryFocus_AfterAFailedConnection_AndOnRefresh()
    {
        var keyring = new FakeKeyring();
        using var monitor = Monitor(keyring);

        await monitor.StartAsync();
        await monitor.OnWindowActivatedAsync();
        await monitor.OnWindowActivatedAsync();
        await monitor.OnConnectionFailedAsync();
        await monitor.RefreshAsync();

        keyring.Checks.Should().Be(5);
    }

    [Fact]
    public async Task Monitor_JoinsACheckAlreadyRunning_AndRefreshChecksAgainAfterIt()
    {
        var keyring = new FakeKeyring { Gate = new TaskCompletionSource() };
        using var monitor = Monitor(keyring);

        var first = monitor.StartAsync();
        var focus = monitor.OnWindowActivatedAsync();
        var refresh = monitor.RefreshAsync();
        keyring.Checks.Should().Be(1);

        keyring.Gate.SetResult();
        await Task.WhenAll(first, focus, refresh);

        keyring.Checks.Should().Be(2);
    }

    [Fact]
    public async Task Monitor_ACheckThatThrows_ReadsAsNotAvailable_WithTheReason()
    {
        var keyring = new FakeKeyring { Throw = new InvalidOperationException("bus went away") };
        using var monitor = Monitor(keyring);

        await monitor.StartAsync();

        monitor.Status!.Text.Should().Be("Keyring: Not available");
        monitor.Status.Tooltip.Should().Contain("bus went away");
    }

    // ----- The check's parts that need no D-Bus -----

    [Fact]
    public void IsOnPath_FindsAProgramInAnyPathFolder_AndNotOtherwise()
    {
        var empty = Directory.CreateTempSubdirectory("polyterm-path-");
        var withTool = Directory.CreateTempSubdirectory("polyterm-path-");
        try
        {
            File.WriteAllText(Path.Combine(withTool.FullName, "secret-tool"), "");
            var path = string.Join(Path.PathSeparator, empty.FullName, withTool.FullName);

            LinuxKeyring.IsOnPath("secret-tool", path).Should().BeTrue();
            LinuxKeyring.IsOnPath("secret-tool", empty.FullName).Should().BeFalse();
            LinuxKeyring.IsOnPath("secret-tool", "").Should().BeFalse();
            LinuxKeyring.IsOnPath("secret-tool", null).Should().BeFalse();
        }
        finally
        {
            empty.Delete(recursive: true);
            withTool.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Check_WithoutSecretTool_SaysSo_BeforeTryingDBus()
    {
        var keyring = new LinuxKeyring(path: () => "", sessionBus: () => throw new InvalidOperationException("D-Bus was asked"));

        (await keyring.CheckAsync(TestContext.Current.CancellationToken)).Should().Be(new KeyringState(KeyringProblem.SecretToolMissing));
    }

    [Fact]
    public async Task Check_WithNoSessionBus_ReadsAsNotAvailable()
    {
        var folder = Directory.CreateTempSubdirectory("polyterm-path-");
        try
        {
            File.WriteAllText(Path.Combine(folder.FullName, "secret-tool"), "");
            var keyring = new LinuxKeyring(path: () => folder.FullName, sessionBus: () => null);

            var state = await keyring.CheckAsync(TestContext.Current.CancellationToken);

            state.Problem.Should().Be(KeyringProblem.NoSecretService);
            state.Error.Should().Be("There's no D-Bus session bus.");
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}
