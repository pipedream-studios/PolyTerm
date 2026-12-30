using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using AwesomeAssertions;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>The dialog that asks for an SSH key's passphrase (issue #858).</summary>
public sealed class KeyPassphraseDialogTests
{
    private static T Find<T>(Window dialog, string name) where T : Control => dialog.FindControl<T>(name)!;

    private static (Window Owner, KeyPassphraseDialog Dialog, Task<KeyPassphraseAnswer?> Result) Show()
    {
        var owner = new Window();
        owner.Show();
        var dialog = new KeyPassphraseDialog(new KeyPassphraseRequest("web", "The key file /keys/id needs a passphrase."));
        var result = dialog.ShowDialog<KeyPassphraseAnswer?>(owner);
        Dispatcher.UIThread.RunJobs();
        return (owner, dialog, result);
    }

    private static void Click(Window dialog, string button) =>
        Find<Button>(dialog, button).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [AvaloniaFact]
    public void SaysWhichKey_HidesWhatIsTyped_AndNeverOffersToSave()
    {
        var (owner, dialog, _) = Show();
        var box = Find<TextBox>(dialog, "PassphraseBox");

        Find<TextBlock>(dialog, "HeadingText").Text.Should().Be("Unlock an SSH key for web");
        Find<TextBlock>(dialog, "MessageText").Text.Should().Be("The key file /keys/id needs a passphrase.");
        box.PasswordChar.Should().NotBe('\0');
        box.IsFocused.Should().BeTrue();
        dialog.GetLogicalDescendants().OfType<CheckBox>().Should().BeEmpty("PolyTerm doesn't save passphrases (decided on issue #858)");
        dialog.Close();
        owner.Close();
    }

    [AvaloniaFact]
    public async Task PressingEnter_ReturnsThePassphraseAsTyped_OnceThereIsOne()
    {
        var (owner, dialog, result) = Show();
        Find<Button>(dialog, "UnlockButton").IsEnabled.Should().BeFalse();

        Find<TextBox>(dialog, "PassphraseBox").Text = " a passphrase ";
        Dispatcher.UIThread.RunJobs();
        dialog.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);

        (await result)!.Passphrase.Should().Be(" a passphrase ");
        owner.Close();
    }

    [AvaloniaFact]
    public async Task Skipping_IsntCancelling()
    {
        var (owner, dialog, result) = Show();
        Click(dialog, "SkipButton");
        (await result).Should().NotBeNull();
        (await result)!.Passphrase.Should().BeNull();
        owner.Close();

        (owner, dialog, result) = Show();
        Click(dialog, "CancelButton");
        (await result).Should().BeNull();
        owner.Close();
    }
}
