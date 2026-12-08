using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using AwesomeAssertions;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>The dialog that asks for a login when one is missing or rejected (issue #412).</summary>
public sealed class LoginDialogTests
{
    private const string Rejected = "The server rejected the username or password.";

    private static T Find<T>(LoginDialog dialog, string name) where T : Control => dialog.FindControl<T>(name)!;

    private static (Window Owner, LoginDialog Dialog, Task<LoginPromptResult?> Result) Show(
        string? username, string? domain, bool canSave = false, bool save = false,
        bool passwordOnly = false, bool showDomain = true)
    {
        var owner = new Window();
        owner.Show();
        var dialog = new LoginDialog(new LoginPromptRequest("win", Rejected, username, domain, canSave, save, passwordOnly, showDomain));
        var result = dialog.ShowDialog<LoginPromptResult?>(owner);
        Dispatcher.UIThread.RunJobs();
        return (owner, dialog, result);
    }

    // TextBox raises TextChanged through the dispatcher, so the queued jobs have to run.
    private static void TypeUsername(LoginDialog dialog, string text)
    {
        Find<TextBox>(dialog, "UsernameBox").Text = text;
        Dispatcher.UIThread.RunJobs();
    }

    private static void TypePassword(LoginDialog dialog, string text)
    {
        Find<TextBox>(dialog, "PasswordBox").Text = text;
        Dispatcher.UIThread.RunJobs();
    }

    private static void Click(LoginDialog dialog, string button) =>
        Find<Button>(dialog, button).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [AvaloniaFact]
    public void ShowsWhyItsAsking_AndWhatWasTried_ButNoPassword()
    {
        var (owner, dialog, _) = Show("bob", "CORP");

        Find<TextBlock>(dialog, "HeadingText").Text.Should().Be("Sign in to win");
        Find<TextBlock>(dialog, "MessageText").Text.Should().Be(Rejected);
        Find<TextBox>(dialog, "UsernameBox").Text.Should().Be("bob");
        Find<TextBox>(dialog, "DomainBox").Text.Should().Be("CORP");
        Find<TextBox>(dialog, "PasswordBox").Text.Should().BeNullOrEmpty();
        Find<TextBox>(dialog, "PasswordBox").PasswordChar.Should().NotBe('\0');
        Find<TextBox>(dialog, "PasswordBox").IsFocused.Should().BeTrue("the username is already there");
        dialog.Close();
        owner.Close();
    }

    [AvaloniaFact]
    public void WithNoUsername_StartsThere_AndCantConnectUntilThereIsOne()
    {
        var (owner, dialog, _) = Show(username: null, domain: null);
        var connect = Find<Button>(dialog, "ConnectButton");

        Find<TextBox>(dialog, "UsernameBox").IsFocused.Should().BeTrue();
        connect.IsEnabled.Should().BeFalse();

        TypeUsername(dialog, "   ");
        connect.IsEnabled.Should().BeFalse();

        TypeUsername(dialog, "alice");
        connect.IsEnabled.Should().BeTrue();
        dialog.Close();
        owner.Close();
    }

    [AvaloniaFact]
    public async Task Connect_ReturnsWhatWasTyped_LeavingThePasswordAsIs()
    {
        var (owner, dialog, result) = Show(username: null, domain: null);
        Find<TextBox>(dialog, "UsernameBox").Text = " alice ";
        Find<TextBox>(dialog, "PasswordBox").Text = " not a real password ";
        Find<TextBox>(dialog, "DomainBox").Text = "  ";

        Click(dialog, "ConnectButton");

        var login = (await result)!.Login;
        login.Username.Should().Be("alice");
        login.Password.Should().Be(" not a real password ");
        login.Domain.Should().BeNull();
        owner.Close();
    }

    [AvaloniaTheory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task SaveIsOfferedOnlyWhenItCanBe_StartingAsAsked(bool canSave, bool save)
    {
        var (owner, dialog, result) = Show("bob", null, canSave, save);
        var box = Find<CheckBox>(dialog, "SaveBox");

        box.IsVisible.Should().Be(canSave);
        box.IsChecked.Should().Be(canSave && save);
        Click(dialog, "ConnectButton");

        (await result)!.Save.Should().Be(canSave && save);
        owner.Close();
    }

    [AvaloniaFact]
    public async Task TickingSave_ReturnsIt()
    {
        var (owner, dialog, result) = Show("bob", null, canSave: true);

        Find<CheckBox>(dialog, "SaveBox").IsChecked = true;
        Click(dialog, "ConnectButton");

        (await result)!.Save.Should().BeTrue();
        owner.Close();
    }

    [AvaloniaFact]
    public async Task PressingEnter_Connects()
    {
        var (owner, dialog, result) = Show("bob", "CORP");

        dialog.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);

        (await result)!.Login.Domain.Should().Be("CORP");
        owner.Close();
    }

    [AvaloniaFact]
    public async Task Cancel_ReturnsNothing()
    {
        var (owner, dialog, result) = Show("bob", null);

        Click(dialog, "CancelButton");

        (await result).Should().BeNull();
        owner.Close();
    }

    [AvaloniaFact]
    public async Task ClosingTheWindow_ReturnsNothing()
    {
        var (owner, dialog, result) = Show("bob", null);

        dialog.Close();

        (await result).Should().BeNull();
        owner.Close();
    }

    [AvaloniaFact]
    public async Task PasswordOnly_HidesUsernameAndDomain_FocusesPassword_AndRequiresNonEmptyPassword()
    {
        var (owner, dialog, result) = Show(username: null, domain: null, canSave: true, passwordOnly: true);
        var connect = Find<Button>(dialog, "ConnectButton");

        Find<StackPanel>(dialog, "UsernamePanel").IsVisible.Should().BeFalse();
        Find<StackPanel>(dialog, "DomainPanel").IsVisible.Should().BeFalse();
        Find<TextBox>(dialog, "PasswordBox").IsFocused.Should().BeTrue();
        Find<CheckBox>(dialog, "SaveBox").Content.Should().Be("Save this password to the connection");
        connect.IsEnabled.Should().BeFalse("password-only prompts require a password");

        TypePassword(dialog, " vnc-secret ");
        connect.IsEnabled.Should().BeTrue();
        Click(dialog, "ConnectButton");

        var login = (await result)!.Login;
        login.Username.Should().BeEmpty();
        login.Password.Should().Be(" vnc-secret ");
        login.Domain.Should().BeNull();
        owner.Close();
    }

    [AvaloniaFact]
    public async Task WithoutDomain_HidesDomainBox_AndReturnsNullDomain()
    {
        var (owner, dialog, result) = Show(username: "alice", domain: "IGNORED", showDomain: false);

        Find<StackPanel>(dialog, "UsernamePanel").IsVisible.Should().BeTrue();
        Find<StackPanel>(dialog, "DomainPanel").IsVisible.Should().BeFalse();

        TypePassword(dialog, "ssh-secret");
        Click(dialog, "ConnectButton");

        var login = (await result)!.Login;
        login.Username.Should().Be("alice");
        login.Password.Should().Be("ssh-secret");
        login.Domain.Should().BeNull();
        owner.Close();
    }
}
