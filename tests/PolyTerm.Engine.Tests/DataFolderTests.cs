using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace PolyTerm.Engine.Tests;

/// <summary>These change the process's environment variables, so nothing else runs alongside them.</summary>
[CollectionDefinition("ProcessEnvironment", DisableParallelization = true)]
public sealed class ProcessEnvironmentCollection;

/// <summary>The data folder is always a full path, or there's an error the user can act on (issue #751).</summary>
[Collection("ProcessEnvironment")]
public sealed class DataFolderTests : IDisposable
{
    private readonly string _scratch = Directory.CreateTempSubdirectory("polyterm-data-folder-").FullName;
    private readonly string? _home = Environment.GetEnvironmentVariable("HOME");
    private readonly string? _override = Environment.GetEnvironmentVariable(DataFolder.OverrideVariable);

    public DataFolderTests() => Environment.SetEnvironmentVariable(DataFolder.OverrideVariable, null);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("HOME", _home);
        Environment.SetEnvironmentVariable(DataFolder.OverrideVariable, _override);
        Directory.Delete(_scratch, recursive: true);
    }

    [Fact]
    public void HomeFolderThatDoesNotExist_IsCreated_AndNotTheCurrentFolder()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows doesn't take the folder from HOME.");
        var home = Path.Combine(_scratch, "missing");
        Environment.SetEnvironmentVariable("HOME", home);

        var folder = DataFolder.Open();

        folder.Should().Be(OperatingSystem.IsMacOS()
            ? Path.Combine(home, "Library", "Application Support", "PolyTerm")
            : Path.Combine(home, ".config", "PolyTerm"));
        Directory.Exists(folder).Should().BeTrue();
    }

    [Fact]
    public void HomeFolderThatCannotBeCreated_IsAnErrorNamingThePath()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows doesn't take the folder from HOME.");
        // Inside a file, so that it fails for root too.
        var home = Path.Combine(FileInScratch(), "home");
        Environment.SetEnvironmentVariable("HOME", home);

        var open = () => DataFolder.Open();

        open.Should().Throw<DataFolderException>().WithMessage($"*can't create its data folder, {home}*home folder exists*");
    }

    [Theory]
    [InlineData("")]
    [InlineData("relative/home")]
    public void PathThatIsNotFull_IsRefused(string path)
    {
        var require = () => DataFolder.RequireFullPath(path);

        require.Should().Throw<DataFolderException>().WithMessage("*can't find your home folder*");
    }

    [Fact]
    public void Override_WinsOverTheHomeFolder()
    {
        var wanted = Path.Combine(_scratch, "override");
        Environment.SetEnvironmentVariable(DataFolder.OverrideVariable, wanted);

        DataFolder.Open().Should().Be(wanted);
        Directory.Exists(wanted).Should().BeTrue();
    }

    [Fact]
    public void Engine_NeedsTheFolderOnlyWhenAStoreIsUsed()
    {
        Environment.SetEnvironmentVariable(DataFolder.OverrideVariable, Path.Combine(FileInScratch(), "data"));
        var services = new ServiceCollection();
        services.AddPolyTermEngine();
        using var provider = services.BuildServiceProvider();

        var use = () => provider.GetRequiredService<IProfileStore>();

        use.Should().Throw<DataFolderException>().WithMessage($"*{DataFolder.OverrideVariable}*");
    }

    private string FileInScratch()
    {
        var file = Path.Combine(_scratch, "file");
        File.WriteAllText(file, "");
        return file;
    }
}
