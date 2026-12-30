using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Moq;
using PolyTerm.App.Serial;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Local shell in the connection editor (issue #860).</summary>
public sealed class NewConnectionViewModelLocalShellTests
{
    private sealed class FakeComPortWatcher : IComPortWatcher
    {
        public IReadOnlyList<PolyTerm.Protocols.Serial.DetectedComPort> CurrentPorts { get; } = [];
#pragma warning disable CS0067
        public event EventHandler? PortsChanged;
#pragma warning restore CS0067
    }

    private static IProtocolDescriptor Protocol(string id, string name, int port)
    {
        string? reason = null;
        var protocol = new Mock<IProtocolDescriptor>();
        protocol.Setup(d => d.Id).Returns(id);
        protocol.Setup(d => d.DisplayName).Returns(name);
        protocol.Setup(d => d.DefaultPort).Returns(port);
        protocol.Setup(d => d.IsAvailable(out reason)).Returns(true);
        return protocol.Object;
    }

    private static (NewConnectionViewModel Vm, Func<ConnectionProfile?> Saved) MakeEditor(ConnectionProfile? existing = null)
    {
        ConnectionProfile? saved = null;
        var store = new Mock<IProfileStore>();
        store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ConnectionProfile>());
        store.Setup(s => s.SaveAsync(It.IsAny<ConnectionProfile>(), It.IsAny<CancellationToken>()))
            .Callback<ConnectionProfile, CancellationToken>((p, _) => saved = p)
            .Returns<ConnectionProfile, CancellationToken>((p, _) => Task.FromResult(p));
        var registry = new Mock<IProtocolRegistry>();
        registry.Setup(r => r.All).Returns([Protocol("ssh", "SSH", 22), Protocol("local-shell", "Local Shell", 0)]);
        registry.Setup(r => r.Find(It.IsAny<string>())).Returns((IProtocolDescriptor?)null);

        var tree = new ConnectionTreeViewModel(store.Object, new Mock<ISessionManager>().Object, registry.Object, new FakeComPortWatcher());
        return (new NewConnectionViewModel(store.Object, tree, registry.Object, existing, credentialProviders: []), () => saved);
    }

    private static void Choose(NewConnectionViewModel vm, string id) => vm.SelectedProtocol = vm.Protocols.Single(p => p.Id == id);

    [AvaloniaFact]
    public async Task ANewOne_NeedsOnlyAName_AndSavesWhatWasFilledIn()
    {
        var (vm, saved) = MakeEditor();
        vm.SelectedProtocol!.Id.Should().Be("ssh", "that is still what a new connection starts as");
        Choose(vm, "local-shell");
        vm.SaveCommand.CanExecute(null).Should().BeFalse();
        vm.Name = "htop";
        vm.SaveCommand.CanExecute(null).Should().BeTrue();
        vm.ShellProgram = " /usr/bin/htop ";
        vm.ShellArguments = "-d 10";

        await vm.SaveCommand.ExecuteAsync(null);

        var profile = saved()!;
        profile.ProtocolId.Should().Be("local-shell");
        profile.Host.Should().BeNull();
        profile.Port.Should().BeNull();
        profile.Settings.Should().HaveCount(2);
        profile.Settings["shell"].GetString().Should().Be("/usr/bin/htop");
        profile.Settings["arguments"].GetString().Should().Be("-d 10");
    }

    [AvaloniaFact]
    public void HostAndLogin_AreOnlyShownForAProtocolThatHasThem()
    {
        var (vm, _) = MakeEditor();
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        vm.HasHost.Should().BeTrue();

        Choose(vm, "local-shell");

        vm.HasHost.Should().BeFalse();
        vm.IsLocalShellSelected.Should().BeTrue();
        vm.SupportsCredential.Should().BeFalse();
        vm.ShowCredentialWarning.Should().BeFalse();
        changed.Should().Contain([nameof(vm.HasHost), nameof(vm.IsLocalShellSelected)]);
    }

    [AvaloniaFact]
    public async Task Editing_ShowsAndKeepsWhatWasSaved()
    {
        var existing = new ConnectionProfile
        {
            Name = "ps", ProtocolId = "local-shell",
            Settings = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                """{"shell":"powershell.exe -NoExit","arguments":"-NoLogo","workingDir":"C:\\work"}""")!,
        };
        var (vm, saved) = MakeEditor(existing);
        vm.WindowTitle.Should().Be("Edit Local Shell");
        (vm.ShellProgram, vm.ShellArguments, vm.ShellWorkingDirectory).Should().Be(("powershell.exe -NoExit", "-NoLogo", "C:\\work"));

        await vm.SaveCommand.ExecuteAsync(null);

        saved()!.Settings.ToDictionary(s => s.Key, s => s.Value.GetString()).Should().BeEquivalentTo(new Dictionary<string, string>
            { ["shell"] = "powershell.exe -NoExit", ["arguments"] = "-NoLogo", ["workingDir"] = "C:\\work" });
    }

    [AvaloniaFact]
    public async Task ChangingAConnectionToALocalShell_DropsItsHostAndLogin()
    {
        var (vm, saved) = MakeEditor(new ConnectionProfile
        {
            Name = "was ssh", ProtocolId = "ssh", Host = "server01", Port = 22, Credential = new CredentialReference("bitwarden", "item"),
        });
        Choose(vm, "local-shell");

        await vm.SaveCommand.ExecuteAsync(null);

        saved()!.Host.Should().BeNull();
        saved()!.Port.Should().BeNull();
        saved()!.Credential.Should().BeNull();
    }

    private static readonly ShellPreset Remote = new("Remote", "pwsh", "-Command 'Enter-X -ComputerName your-server -Credential your-user'");

    [AvaloniaFact]
    public void APreset_FillsInTheFields_AndCantBeSavedUntilItsNamesAreReplaced()
    {
        var (vm, _) = MakeEditor();
        Choose(vm, "local-shell");
        vm.Name = "remote";
        vm.SelectedShellPreset.Should().Be(ShellPreset.Usual);
        vm.ShellWorkingDirectory = "/work";

        vm.SelectedShellPreset = Remote;

        (vm.ShellProgram, vm.ShellArguments, vm.ShellWorkingDirectory).Should().Be((Remote.Program, Remote.Arguments, "/work"));
        vm.SaveCommand.CanExecute(null).Should().BeFalse();
        vm.ShellArguments = vm.ShellArguments.Replace("your-server", "server01");
        vm.SaveCommand.CanExecute(null).Should().BeFalse("the user is still to be replaced");
        vm.ShellArguments = vm.ShellArguments.Replace("your-user", "admin");
        vm.SaveCommand.CanExecute(null).Should().BeTrue();

        vm.SelectedShellPreset = ShellPreset.Usual;
        (vm.ShellProgram, vm.ShellArguments).Should().Be(("", ""));
    }

    [AvaloniaFact]
    public void APlaceholderLeftBehind_DoesntStopAnotherProtocolFromBeingSaved()
    {
        var (vm, _) = MakeEditor();
        vm.Name = "x";
        vm.Host = "server01";
        vm.SelectedShellPreset = Remote;

        vm.SaveCommand.CanExecute(null).Should().BeTrue();
    }

    [AvaloniaFact]
    public void ASavedConnection_StartsFromNone_AndKeepsItsFields()
    {
        var (vm, _) = MakeEditor(new ConnectionProfile
        {
            Name = "x", ProtocolId = "local-shell",
            Settings = new() { ["shell"] = JsonSerializer.SerializeToElement("/bin/zsh") },
        });

        vm.SelectedShellPreset.Should().BeNull();
        vm.ShellProgram.Should().Be("/bin/zsh");
    }

    private static string Listed(bool windows, string? path, bool wsl, params string[] files) =>
        string.Join("; ", ShellPreset.Find(windows, files.Contains, path, "/home/me", @"C:\Program Files", wsl).Select(p => $"{p.Name}={p.Program}"));

    [Fact]
    public void OnlyWhatIsThere_IsListed()
    {
        Listed(false, "/usr/bin:/bin", false).Should().Be("Your usual shell=");
        Listed(false, "/usr/bin:/bin", false, "/opt/homebrew/bin/pwsh").Should().Be(
            "Your usual shell=; Remote PowerShell (WinRM)=/opt/homebrew/bin/pwsh; PowerShell 7=/opt/homebrew/bin/pwsh");
        Listed(false, "/my/tools/:/usr/bin", false, "/my/tools/pwsh", "/usr/bin/pwsh").Should().EndWith("PowerShell 7=/my/tools/pwsh", "PATH comes first");
        Listed(false, null, false, "/home/me/.dotnet/tools/pwsh").Should().EndWith("PowerShell 7=/home/me/.dotnet/tools/pwsh");
        Listed(true, @"C:\Windows", false).Should().Be(
            "Your usual shell=; Remote PowerShell (WinRM)=powershell.exe; Command Prompt=cmd.exe");
        Listed(true, @"C:\Windows", true, @"C:\Program Files\PowerShell\7\pwsh.exe").Should().Be(
            @"Your usual shell=; Remote PowerShell (WinRM)=powershell.exe; PowerShell 7=C:\Program Files\PowerShell\7\pwsh.exe; Command Prompt=cmd.exe; WSL=wsl.exe");
    }

    [AvaloniaFact]
    public async Task ChoosingFromTheOpenList_SelectsTheServerToTypeOver_ButTheArrowKeysDont()
    {
        var (vm, _) = MakeEditor();
        Choose(vm, "local-shell");
        ThemeTestHost.FluentApp(); // Without a theme, the box has no list to open.
        var window = new Views.NewConnectionWindow { DataContext = vm };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var combo = window.GetVisualDescendants().OfType<ComboBox>().Single(c => c.Name == "ShellPresetCombo");
            var arguments = window.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "ShellArgumentsInput");
            combo.ItemsSource = new[] { ShellPreset.Usual, Remote };

            combo.Focus();
            combo.SelectedItem = Remote;
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            arguments.IsFocused.Should().BeFalse();

            combo.SelectedItem = ShellPreset.Usual;
            combo.IsDropDownOpen = true;
            Dispatcher.UIThread.RunJobs(); // The list takes the focus once it's open.
            window.UpdateLayout();
            combo.SelectedItem = Remote;
            combo.IsDropDownOpen = false;
            Dispatcher.UIThread.RunJobs();
            arguments.IsFocused.Should().BeTrue();
            arguments.SelectedText.Should().Be("your-server");
        }
        finally { window.Close(); }
    }
}
