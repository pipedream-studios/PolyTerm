using Avalonia.Controls;
using Avalonia.Interactivity;
using PolyTerm.Protocols.RdpFreerdp;

namespace PolyTerm.App.Views;

/// <summary>The user's choice from <see cref="OldFreeRdpWarningDialog"/>.</summary>
public sealed record OldFreeRdpWarningResult(bool Connect, bool DismissForGood);

/// <summary>
/// Warns on Linux before opening an RDP connection when the system's FreeRDP is older than
/// <see cref="FreeRdpVersion.MinimumRecommended"/>, with an option to dismiss the warning for good
/// (issue #811). Closes with an <see cref="OldFreeRdpWarningResult"/> when the user proceeds, or
/// <c>null</c> if cancelled or closed any other way.
/// </summary>
public sealed partial class OldFreeRdpWarningDialog : Window
{
    public OldFreeRdpWarningDialog()
        : this(new Version(3, 0, 0), FreeRdpVersion.MinimumRecommended)
    {
    }

    public OldFreeRdpWarningDialog(Version installedVersion, Version minimumVersion)
    {
        InitializeComponent();
        HeadlineLabel.Text = $"FreeRDP {installedVersion} is out of date";
        ExplanationLabel.Text =
            $"On Linux, PolyTerm uses the system's FreeRDP for RDP connections. Versions older than {minimumVersion} are missing important security fixes.";
    }

    private void Connect_Click(object? sender, RoutedEventArgs e) =>
        Close(new OldFreeRdpWarningResult(Connect: true, DismissForGood: DismissBox.IsChecked == true));

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close(null);
}
