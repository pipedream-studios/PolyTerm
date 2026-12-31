using AwesomeAssertions;
using Moq;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Covers <see cref="SessionTabViewModel.SftpUnavailableReason"/>/<see cref="SessionTabViewModel.SftpToolTip"/>:
/// the disabled SFTP controls explain why (from <see cref="IProtocolSession.FileTransferUnavailableReason"/>)
/// instead of just being greyed out (issue #227).
/// </summary>
public sealed class SessionTabViewModelSftpTooltipTests
{
    [Fact]
    public void WhenSftpIsAvailable_TheTooltipIsTheButtonLabel()
    {
        using var tab = new SessionTabViewModel(new FakeSession { FileTransfer = Mock.Of<IFileTransferChannel>() });

        tab.CanOpenSftp.Should().BeTrue();
        tab.SftpUnavailableReason.Should().BeNull();
        tab.SftpToolTip.Should().Be("Toggle SFTP Panel");
    }

    [Fact]
    public void WhenTheSessionGivesAReason_TheTooltipShowsIt()
    {
        using var tab = new SessionTabViewModel(new FakeSession { FileTransferUnavailableReason = "This host doesn't provide SFTP." });

        tab.CanOpenSftp.Should().BeFalse();
        tab.SftpUnavailableReason.Should().Be("This host doesn't provide SFTP.");
        tab.SftpToolTip.Should().Be("This host doesn't provide SFTP.");
    }

    [Fact]
    public void WhenTheProtocolNeverOffersFileTransfer_ThereIsNoReason()
    {
        using var tab = new SessionTabViewModel(new FakeSession());

        tab.SftpUnavailableReason.Should().BeNull();
        tab.SftpToolTip.Should().Be("Toggle SFTP Panel");
    }

    [Fact]
    public void AStaleReason_IsIgnored_OnceFileTransferIsAvailable()
    {
        using var tab = new SessionTabViewModel(new FakeSession
        {
            FileTransfer = Mock.Of<IFileTransferChannel>(),
            FileTransferUnavailableReason = "stale",
        });

        tab.SftpUnavailableReason.Should().BeNull();
    }
}
