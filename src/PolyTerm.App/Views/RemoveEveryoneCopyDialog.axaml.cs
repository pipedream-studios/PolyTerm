using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using PolyTerm.App.Updates;

namespace PolyTerm.App.Views;

/// <summary>Offers to remove the PolyTerm that's installed for everyone, from one installed for just this user (issue #717).</summary>
public sealed partial class RemoveEveryoneCopyDialog : Window
{
    private readonly IEveryoneCopy? _copy;
    private bool _removing;

    /// <summary>For the XAML loader.</summary>
    public RemoveEveryoneCopyDialog()
    {
        InitializeComponent();
        // Windows Installer carries on without this window, and nobody would hear how it went.
        Closing += (_, e) => e.Cancel |= _removing;
    }

    internal RemoveEveryoneCopyDialog(IEveryoneCopy copy) : this()
    {
        _copy = copy;
        DetailLabel.Text = $"This computer has two copies of PolyTerm: this one, which is just for you, and one in {copy.Folder}. "
            + "You only need this one, and your connections and settings stay.\n\n"
            // Its prompt has only the name of the copy of the MSI that Windows keeps.
            + "Windows will ask for an administrator's permission. It shows a file in C:\\WINDOWS\\Installer, and not PolyTerm's name.";
        McpLabel.Text = "AI tools that use the other copy's MCP server will stop working. Give them this path:";
        McpServerBox.Text = copy.McpServer;
    }

    /// <summary>The other copy is gone.</summary>
    internal bool Removed { get; private set; }

    /// <summary>The user has seen it and closed it. False if PolyTerm quit with it still open.</summary>
    internal bool Answered { get; private set; }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (e.CloseReason is WindowCloseReason.WindowClosing or WindowCloseReason.Undefined) Answered = true;
    }

    private async void Remove_Click(object? sender, RoutedEventArgs e)
    {
        _removing = true;
        RemoveButton.IsEnabled = CloseButton.IsEnabled = false;
        LaterLabel.IsVisible = false;
        HeadlineLabel.Text = "Removing the copy for everyone…";
        Progress.IsVisible = true;

        string? problem;
        try
        {
            problem = await _copy!.RemoveAsync();
        }
        catch (Exception ex)
        {
            problem = ex.Message;
        }

        _removing = false;
        Progress.IsVisible = false;
        CloseButton.IsEnabled = true;
        CloseButton.Content = "Close";
        if (problem is null)
        {
            Removed = true;
            HeadlineLabel.Text = "The copy for everyone has been removed";
            DetailLabel.Text = "This one stays, and updates without an administrator.";
            OthersLabel.IsVisible = RemoveButton.IsVisible = false;
            McpLabel.Text = "AI tools that used the other copy's MCP server need this path now:";
        }
        else
        {
            HeadlineLabel.Text = "The copy for everyone wasn't removed";
            DetailLabel.Text = $"{problem} Both copies are still installed.";
            RemoveButton.Content = "Try Again";
            RemoveButton.IsEnabled = LaterLabel.IsVisible = true;
        }
        CloseButton.Focus(); // The button that had it was disabled.
    }

    private async void Copy_Click(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(McpServerBox.Text) || Clipboard is not { } clipboard) return;
        await clipboard.SetTextAsync(McpServerBox.Text);
        CopyButton.Content = "Copied";
    }

    private void Close_Click(object? sender, RoutedEventArgs e) => Close();
}
