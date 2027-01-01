using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using PolyTerm.App.Updates;
using PolyTerm.App.Views;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Removing the PolyTerm that's installed for everyone, from one that's for just this user (issue #717).</summary>
public sealed class EveryoneCopyTests
{
    private static readonly string s_everyone = Path.Combine(Path.GetTempPath(), "Program Files", "PolyTerm");
    private static readonly string s_mine = Path.Combine(Path.GetTempPath(), "Programs", "PolyTerm");

    private readonly Dictionary<string, string?[]> _running = [];
    private readonly List<string> _msiexec = [];
    private string? _product = "{PRODUCT}";

    private EveryoneCopy Copy(int code = 0, bool removes = true) => new(
        s_mine, s_everyone + Path.DirectorySeparatorChar, () => _product, name => _running.GetValueOrDefault(name) ?? [],
        arguments =>
        {
            _msiexec.Add(arguments);
            if (removes) _product = null;
            return Task.FromResult(code);
        });

    [Theory]
    [InlineData(0)]
    [InlineData(3010)] // Some files go when Windows next restarts.
    public async Task ItIsUninstalled(int code)
    {
        // This copy's own programs don't stop it.
        _running["PolyTerm"] = [Path.Combine(s_mine, "PolyTerm.exe")];
        _running["polyterm-mcp"] = [Path.Combine(s_mine, "mcp", "polyterm-mcp.exe"), null];
        var copy = Copy(code);
        copy.IsInstalled().Should().BeTrue();

        (await copy.RemoveAsync()).Should().BeNull();

        _msiexec.Should().Equal("/x {PRODUCT} /passive REBOOT=ReallySuppress");
        copy.IsInstalled().Should().BeFalse();
        copy.McpServer.Should().Be(Path.Combine(s_mine, "mcp", "polyterm-mcp.exe"));
    }

    [Theory]
    [InlineData(1602, "didn't get permission")]
    [InlineData(1618, "busy installing something else")]
    [InlineData(1603, "(error 1603)")]
    public async Task WhenItIsStillThere_ItSaysWhy(int code, string words) =>
        (await Copy(code, removes: false).RemoveAsync()).Should().Contain(words);

    [Theory]
    [InlineData("PolyTerm", "PolyTerm.exe", "It's open")]
    [InlineData("PolyTerm", "cli/polyterm.exe", "It's open")]
    [InlineData("polyterm-mcp", "mcp/polyterm-mcp.exe", "An AI tool is using")]
    [InlineData("PolyTerm", null, "another user")]
    public async Task WhileItIsRunning_ItIsLeftAlone(string name, string? file, string words)
    {
        _running[name] = [file is null ? null : Path.Combine(s_everyone, file).ToUpperInvariant()];

        (await Copy().RemoveAsync()).Should().Contain(words);

        _msiexec.Should().BeEmpty();
    }

    [Fact]
    public async Task OneThatHasGoneMeanwhile_NeedsNothing()
    {
        _product = null;

        (await Copy().RemoveAsync()).Should().BeNull();

        _msiexec.Should().BeEmpty();
    }

    [Fact]
    public void OnlyACopyForJustThisUser_LooksForTheOther()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows Installer");
        if (!OperatingSystem.IsWindows()) return; // for the platform analyzer

        EveryoneCopy.For(s_mine, s_everyone, s_mine + Path.DirectorySeparatorChar).Should().NotBeNull();
        EveryoneCopy.For(s_mine, null, s_mine)!.Folder.Should().EndWith(@"\PolyTerm");
        EveryoneCopy.For(s_everyone, s_everyone, s_mine).Should().BeNull();
        EveryoneCopy.For(s_mine, s_everyone, null).Should().BeNull("a portable copy isn't a move to another install");
        EveryoneCopy.For(s_mine, s_mine, s_mine).Should().BeNull();
        FluentActions.Invoking(EveryoneCopy.For(s_mine, s_everyone, s_mine)!.IsInstalled).Should().NotThrow();
    }

    // The offer.

    private sealed class FakeCopy : IEveryoneCopy
    {
        public string Folder => @"C:\Program Files\PolyTerm";
        public string McpServer => @"C:\Mine\mcp\polyterm-mcp.exe";
        public bool Installed { get; set; } = true;
        public TaskCompletionSource<string?> Answer { get; set; } = new();
        public bool IsInstalled() => Installed;
        public Task<string?> RemoveAsync() => Answer.Task;
    }

    private readonly AppSettings _settings = new();
    private readonly FakeCopy _copy = new();
    private int _saves;

    private Task Offer(MainWindow main) => main.Updates.OfferToRemoveEveryoneCopyAsync(_settings, () => _saves++);

    private static MainWindow ShowMain(IEveryoneCopy? copy)
    {
        var main = new MainWindow { Updates = { EveryoneCopy = copy } };
        main.Show();
        return main;
    }

    private static async Task<RemoveEveryoneCopyDialog> Dialog(MainWindow main)
    {
        for (var i = 0; i < 500 && !main.OwnedWindows.Any(); i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        return main.OwnedWindows.OfType<RemoveEveryoneCopyDialog>().Single();
    }

    private static T Find<T>(Window window, string name) where T : Control => window.FindControl<T>(name)!;
    private static string? Text(Window window, string name) => Find<TextBlock>(window, name).Text;
    private static void Click(Window window, string button) => Find<Button>(window, button).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [AvaloniaFact]
    public async Task ItIsOfferedOnce_AndNotNowLeavesItAlone()
    {
        var main = ShowMain(_copy);
        var offer = Offer(main);
        var dialog = await Dialog(main);

        Text(dialog, "DetailLabel").Should().Contain(_copy.Folder);
        Text(dialog, "OthersLabel").Should().Contain("would lose PolyTerm too");
        Find<TextBox>(dialog, "McpServerBox").Text.Should().Be(_copy.McpServer);
        Click(dialog, "CloseButton");
        await offer;

        (_settings.OfferedToRemoveEveryoneCopy, _saves).Should().Be((true, 1));
        await Offer(main);
        main.OwnedWindows.Should().BeEmpty();
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithNoOtherCopy_NothingIsAsked(bool couldBeOne)
    {
        _copy.Installed = false;
        var main = ShowMain(couldBeOne ? _copy : null);

        await Offer(main);

        main.OwnedWindows.Should().BeEmpty();
        _settings.OfferedToRemoveEveryoneCopy.Should().BeFalse("there may be one later");
    }

    [AvaloniaFact]
    public async Task AFailure_IsSaid_AndItCanBeTriedAgain()
    {
        var main = ShowMain(_copy);
        var offer = Offer(main);
        var dialog = await Dialog(main);

        Click(dialog, "RemoveButton");
        dialog.Close();
        dialog.IsVisible.Should().BeTrue("it's still being removed");
        _copy.Answer.SetResult("It's open.");
        Dispatcher.UIThread.RunJobs();
        Text(dialog, "HeadlineLabel").Should().Be("The copy for everyone wasn't removed");
        Text(dialog, "DetailLabel").Should().Be("It's open. Both copies are still installed.");
        dialog.Removed.Should().BeFalse();

        _copy.Answer = new();
        Find<Button>(dialog, "RemoveButton").Content.Should().Be("Try Again");
        Click(dialog, "RemoveButton");
        _copy.Answer.SetResult(null);
        Dispatcher.UIThread.RunJobs();
        Text(dialog, "HeadlineLabel").Should().Be("The copy for everyone has been removed");
        Find<Button>(dialog, "RemoveButton").IsVisible.Should().BeFalse();
        Find<TextBox>(dialog, "McpServerBox").IsVisible.Should().BeTrue("it's needed now");
        dialog.Removed.Should().BeTrue();

        dialog.Close();
        await offer;
    }

    [AvaloniaFact]
    public async Task QuittingWithTheOfferOpen_IsNoAnswer_SoItComesBack()
    {
        var main = ShowMain(_copy);
        var offer = Offer(main);

        QuitQuestionTests.CloseFor(await Dialog(main), WindowCloseReason.ApplicationShutdown);
        await offer;

        (_settings.OfferedToRemoveEveryoneCopy, _saves).Should().Be((false, 0));
        offer = Offer(main);
        (await Dialog(main)).Close();
        await offer;
    }

    [AvaloniaFact]
    public async Task TheHelpMenu_HasIt_WhileThereIsACopyToRemove()
    {
        const string id = "action.help.removeEveryoneCopy";
        using var host = new MainWindowHost(s => s.AddSingleton<IEveryoneCopy>(_copy));
        host.Item(id).IsVisible.Should().BeFalse("nothing has looked for a copy yet");

        var offer = Offer(host.Window);
        (await Dialog(host.Window)).Close();
        await offer;
        host.Item(id).IsVisible.Should().BeTrue();

        host.Choose(id);
        (await Dialog(host.Window)).Close();
        host.Settle();
        host.Item(id).IsVisible.Should().BeTrue("it's still there");

        host.Choose(id);
        var dialog = await Dialog(host.Window);
        Click(dialog, "RemoveButton");
        _copy.Answer.SetResult(null);
        host.Settle();
        dialog.Close();
        host.Settle();
        host.Item(id).IsVisible.Should().BeFalse();
    }
}
