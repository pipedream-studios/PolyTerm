using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Moq;
using PolyTerm.App.Icons;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Protocol and SFTP icon IDs, and which icon sets show an icon on session tabs (issue #451).</summary>
public sealed class ProtocolIconTests : IDisposable
{
    public void Dispose() => IconLibrary.Use(null);

    private static void UseLucide() => IconLibrary.Use(IconLibrary.BuiltIn["lucide"]);

    private static (Window Window, IconPresenter Presenter) ShowTabIcon(ProtocolIcon icon)
    {
        var presenter = new IconPresenter { IsTabIcon = true, IconId = icon.IconId, FallbackText = icon.Glyph };
        var window = new Window { Content = presenter };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, presenter);
    }

    /// <summary>A descriptor that, like the shipped ones, leaves <see cref="IProtocolDescriptor.IconId"/> to its default.</summary>
    private static IProtocolDescriptor Descriptor(string id, string glyph)
    {
        var mock = new Mock<IProtocolDescriptor> { CallBase = true };
        mock.Setup(d => d.Id).Returns(id);
        mock.Setup(d => d.Icon).Returns(glyph);
        return mock.Object;
    }

    [Fact]
    public void ADescriptorsIconId_IsItsProtocolIdByDefault() =>
        Descriptor("ssh", "S").IconId.Should().Be("protocol.ssh");

    [Fact]
    public void For_TakesTheDescriptorsIdAndGlyph() =>
        ProtocolIcon.For("ssh", Descriptor("ssh", "S")).Should().Be(new ProtocolIcon("protocol.ssh", "S"));

    [Fact]
    public void For_AnUnregisteredProtocol_GoesByItsId_WithTheGenericGlyph() =>
        ProtocolIcon.For("gopher").Should().Be(new ProtocolIcon("protocol.gopher", "🖥"));

    [AvaloniaTheory]
    [InlineData(true, "sftp.folder", "📁")]
    [InlineData(false, "sftp.file", "📄")]
    public void SftpEntries_HaveTheirIconId_AndTheClassicSetDrawsTheSameGlyph(bool directory, string iconId, string glyph)
    {
        var entry = new RemoteEntryViewModel(new RemoteFileInfo { Name = "a", FullPath = "/a", IsDirectory = directory });

        entry.IconId.Should().Be(iconId);
        entry.Icon.Should().Be(glyph);
        IconLibrary.BuiltIn["classic"].Icons[entry.IconId].Glyph.Should().Be(glyph);
    }

    [AvaloniaFact]
    public void OnlyTheClassicSet_LeavesTabsWithoutAnIcon()
    {
        IconLibrary.BuiltIn["classic"].TabIcons.Should().BeFalse("the default look doesn't change");
        IconLibrary.BuiltIn["lucide"].TabIcons.Should().BeTrue();
    }

    [AvaloniaFact]
    public void ATabIcon_ShowsOnlyWhileTheSetHasTabIcons()
    {
        var (_, presenter) = ShowTabIcon(ProtocolIcon.For("ssh"));
        presenter.IsVisible.Should().BeFalse();

        UseLucide();
        presenter.IsVisible.Should().BeTrue();
        presenter.Child.Should().BeOfType<Viewbox>();

        IconLibrary.Use(null);
        presenter.IsVisible.Should().BeFalse();
    }

    [AvaloniaFact]
    public void ATabIcon_ForAProtocolNoSetKnows_ShowsItsGlyph()
    {
        UseLucide();
        var (_, presenter) = ShowTabIcon(new ProtocolIcon("protocol.gopher", "G"));

        presenter.IsVisible.Should().BeTrue();
        presenter.GetVisualDescendants().OfType<TextBlock>().Single().Text.Should().Be("G");
    }

    [AvaloniaFact]
    public void ATabIcon_GoesByTheSetInUse_NotTheOneItsIconComesFrom()
    {
        // The set lacks protocol.ssh, which therefore comes from classic: a set without tab icons.
        IconLibrary.Use(new IconSet("mine", "Mine", new Dictionary<string, IconDefinition>()));
        var (_, presenter) = ShowTabIcon(ProtocolIcon.For("ssh"));

        presenter.IsVisible.Should().BeTrue();
        presenter.GetVisualDescendants().OfType<TextBlock>().Single().Text.Should().Be("🔐");
    }
}
