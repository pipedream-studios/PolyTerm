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
        var knownType = HostKeyInfo.SshKeyType(info.KnownAlgorithm);
        var typeDiffers = knownType != info.Algorithm;
        Title = certificate ? "Certificate changed" : "Host key changed";
        HeadlineLabel.Text = certificate
            ? $"The certificate for {info.Host}:{info.Port} has changed."
            : typeDiffers
                ? $"The host key for {info.Host}:{info.Port} has changed, and so has its type."
                : $"The host key for {info.Host}:{info.Port} has changed ({info.Algorithm}).";
        ExplanationLabel.Text =
            (typeDiffers
                ? "The server is presenting a different type of key from any on record. "
                : $"The server is presenting a different {noun} than the one on record. ") +
            (certificate
                ? "This is expected if the certificate was renewed (Windows replaces its own from time to time) " +
                  "or the server was reinstalled"
                : "This is expected if the server was reinstalled or its keys were regenerated") +
            ", but it can also mean someone is intercepting the connection.";
        var savedAsMd5 = !certificate && HostKeyFingerprint.IsLegacyMd5(info.KnownFingerprint)
            ? "; saved as MD5 by an earlier version"
            : "";
        KnownHeaderLabel.Text    = $"Known {(typeDiffers ? $"{knownType} " : "")}{noun} " +
            $"(first seen {info.KnownFirstSeenAt.LocalDateTime:g}{savedAsMd5})";
        NewHeaderLabel.Text      = $"New {(typeDiffers ? $"{info.Algorithm} " : "")}{noun} (presented now)";
        KnownFingerprintBox.Text = HostKeyFingerprint.Format(info.KnownAlgorithm, info.KnownFingerprint);
        NewFingerprintBox.Text   = HostKeyFingerprint.Format(info.Algorithm, info.NewFingerprintSha256);
        ToolTip.SetTip(TrustOnceButton, "Connect now; keep what's on record unchanged");
        ToolTip.SetTip(TrustPermanentlyButton, certificate
            ? "Replace the recorded certificate with the new one and connect"
            : "Replace every key recorded for this host and port with the new one, and connect");
    }

    private void TrustOnce_Click(object? sender, RoutedEventArgs e)        => Close(HostKeyChangeChoice.TrustOnce);
    private void TrustPermanently_Click(object? sender, RoutedEventArgs e) => Close(HostKeyChangeChoice.TrustPermanently);
    private void Disconnect_Click(object? sender, RoutedEventArgs e)       => Close(HostKeyChangeChoice.Disconnect);
}
