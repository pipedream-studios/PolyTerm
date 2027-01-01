using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Importing from mRemoteNG and MobaXterm in the real main window, with the system's file picker stood in for.</summary>
[Collection("AppSettings")]
public sealed class WindowImportsTests : IDisposable
{
    private const string MRemoteNg = "action.import.mremoteng", MobaXterm = "action.import.mobaxterm";

    private readonly string _dir = Directory.CreateTempSubdirectory("polyterm-window-imports-").FullName;
    private readonly List<ConnectionProfile> _saved = [];
    private readonly MRemoteNgImporterTests.RecordingCredentialWriter _passwords = new();
    private FilePickerOpenOptions? _asked;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <summary>The window, whose file picker answers with a file that has <paramref name="content"/>, or is cancelled if that's null.</summary>
    private MainWindowHost Host(string? content)
    {
        var store = new Mock<IProfileStore>();
        store.Setup(s => s.SaveAsync(It.IsAny<ConnectionProfile>(), It.IsAny<CancellationToken>()))
            .Callback<ConnectionProfile, CancellationToken>((p, _) => _saved.Add(p))
            .Returns<ConnectionProfile, CancellationToken>((p, _) => Task.FromResult(p));
        var host = new MainWindowHost(services =>
        {
            services.AddSingleton(store.Object);
            services.AddSingleton<ICredentialWriter>(_passwords);
        });

        var path = Path.Combine(_dir, "to import");
        if (content is not null) File.WriteAllText(path, content);
        IReadOnlyList<IStorageFile> chosen = content is null ? [] : [Mock.Of<IStorageFile>(f => f.Path == new Uri(path))];
        var picker = new Mock<IStorageProvider>();
        picker.Setup(p => p.OpenFilePickerAsync(It.IsAny<FilePickerOpenOptions>()))
            .Callback<FilePickerOpenOptions>(o => _asked = o)
            .ReturnsAsync(chosen);
        typeof(TopLevel).GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single(f => f.FieldType == typeof(IStorageProvider)).SetValue(host.Window, picker.Object);
        return host;
    }

    private static string Encrypted(string password, string master) =>
        $"""<Connections><Node Name="work" Type="Container"><Node Name="box" Type="Connection" Protocol="SSH2" Hostname="h" Username="me" Password="{MRemoteNgImporterTests.EncryptForTest(password, master)}" /></Node></Connections>""";

    private static void AnswerMasterPassword(MainWindowHost host, string? password)
    {
        host.Settle();
        var dialog = host.Window.OwnedWindows.Should().ContainSingle().Subject.Should().BeOfType<InputDialog>().Subject;
        dialog.IsDialog.Should().BeTrue();
        dialog.Title.Should().Be("mRemoteNG Master Password (1 password(s) need it — blank to skip)");
        dialog.GetVisualDescendants().OfType<TextBox>().Single().Text = password ?? "";
        dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == (password is null ? "Cancel" : "OK"))
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        host.Settle();
    }

    [AvaloniaTheory]
    [InlineData(MRemoteNg, "Import mRemoteNG Connections", "confCons.xml")]
    [InlineData(MobaXterm, "Import MobaXterm Sessions", "*.mxtsessions")]
    public void TheFilePicker_AsksForTheRightFile_AndCancellingItDoesNothing(string action, string title, string pattern)
    {
        using var host = Host(content: null);
        host.Choose(action);

        _asked!.Title.Should().Be(title);
        _asked.AllowMultiple.Should().BeFalse();
        _asked.FileTypeFilter![0].Patterns.Should().Contain(pattern);
        _asked.FileTypeFilter[^1].Patterns.Should().Equal("*");
        _saved.Should().BeEmpty();
        (host.Vm.ImportResult, host.Vm.ConnectionError).Should().Be((null, null));
    }

    [AvaloniaFact]
    public void MRemoteNg_ImportsFoldersFirst_WithThePasswords()
    {
        using var host = Host(Encrypted("hunter2", "mR3m"));
        host.Choose(MRemoteNg);

        host.Window.OwnedWindows.Should().BeEmpty("mRemoteNG's own master password did");
        _saved.Select(p => p.Name).Should().Equal("work", "box");
        _passwords.Writes.Should().Equal(($"PolyTerm/{_saved[1].Id}", "me", "hunter2"));
        _saved[1].Credential.Should().Be(new CredentialReference("os-keychain", $"PolyTerm/{_saved[1].Id}|me"));
        host.Vm.ImportResult.Should().Be("Imported 1 connection in 1 folder · 1 password imported");
        host.Vm.ConnectionError.Should().BeNull();
    }

    [AvaloniaTheory]
    [InlineData("the real one", " · 1 password imported")]
    [InlineData("not it", " · 1 password could not be decrypted (wrong master password?)")]
    [InlineData("", " · 1 password could not be decrypted (wrong master password?)")]
    [InlineData(null, " · 1 password could not be decrypted (wrong master password?)")]
    public void MRemoteNg_AsksForTheMasterPassword_WhenTheUsualOneDoesntWork(string? answer, string outcome)
    {
        using var host = Host(Encrypted("hunter2", "the real one"));
        host.Choose(MRemoteNg);
        _saved.Should().BeEmpty("it asks first");
        AnswerMasterPassword(host, answer);

        _saved.Select(p => p.Name).Should().Equal("work", "box");
        _passwords.Writes.Should().HaveCount(answer == "the real one" ? 1 : 0);
        host.Vm.ImportResult.Should().Be("Imported 1 connection in 1 folder" + outcome);
    }

    [AvaloniaFact]
    public void MobaXterm_ImportsTheSessions_AndSaysItLeavesPasswordsOut()
    {
        using var host = Host("""
            [Bookmarks]
            SubRep=work
            ImgNum=41
            box= #109#0%h%22%me%-1%-1%%-1%0%%-1%%0# %-1#-1
            """);
        host.Choose(MobaXterm);

        _saved.Select(p => p.Name).Should().Equal("work", "box");
        _passwords.Writes.Should().BeEmpty();
        host.Vm.ImportResult.Should().Be("Imported 1 connection in 1 folder · Passwords were not imported");
    }

    [AvaloniaFact]
    public void AFileThatCantBeRead_IsReported_AndNothingIsImported()
    {
        using var host = Host("not xml");
        host.Choose(MRemoteNg);

        host.Vm.ConnectionError.Should().StartWith("Import failed: ");
        host.Vm.ImportResult.Should().BeNull();
        _saved.Should().BeEmpty();

        host.Vm.ConnectionError = null;
        File.Delete(Path.Combine(_dir, "to import"));
        host.Choose(MobaXterm);
        host.Vm.ConnectionError.Should().StartWith("Import failed: ");
        host.Vm.ImportResult.Should().BeNull();
    }
}
