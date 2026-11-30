using Avalonia.Controls;
using Avalonia.Interactivity;
using PolyTerm.Engine;

namespace PolyTerm.App.Views;

/// <summary>
/// Modal dialog shown when a host presents a different SSH key, or RDP certificate, than the one on record.
/// Closes with a <see cref="HostKeyChangeChoice"/>; closing the window any other way means
/// <see cref="HostKeyChangeChoice.Disconnect"/>.
/// </summary>
public sealed partial class HostKeyChangeDialog : Window
{
    public HostKeyChangeDialog() => InitializeComponent();

    public HostKeyChangeDialog(HostKeyChangeInfo info) : this()
    {
        var certificate = info.Algorithm == HostKeyInfo.TlsCertificateAlgorithm;
        var noun = certificate ? "certificate" : "key";
        Title = certificate ? "Certificate changed" : "Host key changed";
        HeadlineLabel.Text = certificate
            ? $"The certificate for {info.Host}:{info.Port} has changed."
            : $"The host key for {info.Host}:{info.Port} has changed ({info.Algorithm}).";
        ExplanationLabel.Text = $"The server is presenting a different {noun} than the one on record. " +
            (certificate
                ? "This is expected if the certificate was renewed (Windows replaces its own from time to time) " +
                  "or the server was reinstalled"
                : "This is expected if the server was reinstalled or its keys were regenerated") +
            ", but it can also mean someone is intercepting the connection.";
        KnownHeaderLabel.Text    = $"Known {noun} (first seen {info.KnownFirstSeenAt.LocalDateTime:g})";
        NewHeaderLabel.Text      = $"New {noun} (presented now)";
        KnownFingerprintBox.Text = Fingerprint(info.KnownFingerprintSha256, certificate);
        NewFingerprintBox.Text   = Fingerprint(info.NewFingerprintSha256, certificate);
        ToolTip.SetTip(TrustOnceButton, $"Connect now; keep the recorded {noun} unchanged");
        ToolTip.SetTip(TrustPermanentlyButton, $"Replace the recorded {noun} with the new one and connect");
    }

    /// <summary>
    /// A certificate's fingerprint is shown in the hex that <c>openssl x509 -fingerprint -sha256</c> prints,
    /// to compare with the server's. A key's stays in base64.
    /// </summary>
    private static string Fingerprint(string base64, bool certificate) => certificate
        ? $"SHA256:{BitConverter.ToString(Convert.FromBase64String(base64)).Replace('-', ':')}"
        : $"SHA256:{base64}";

    private void TrustOnce_Click(object? sender, RoutedEventArgs e)        => Close(HostKeyChangeChoice.TrustOnce);
    private void TrustPermanently_Click(object? sender, RoutedEventArgs e) => Close(HostKeyChangeChoice.TrustPermanently);
    private void Disconnect_Click(object? sender, RoutedEventArgs e)       => Close(HostKeyChangeChoice.Disconnect);
}
