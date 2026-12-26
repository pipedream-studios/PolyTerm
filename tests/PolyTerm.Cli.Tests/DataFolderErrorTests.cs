using AwesomeAssertions;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.Cli.Tests;

/// <summary>What the user sees when the data folder can't be created (issue #751).</summary>
[Collection("ConsoleRedirect")]
public sealed class DataFolderErrorTests : IDisposable
{
    private readonly string _file = Path.GetTempFileName();
    private readonly string? _original = Environment.GetEnvironmentVariable(DataFolder.OverrideVariable);

    public DataFolderErrorTests() =>
        Environment.SetEnvironmentVariable(DataFolder.OverrideVariable, Path.Combine(_file, "data"));

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(DataFolder.OverrideVariable, _original);
        File.Delete(_file);
    }

    [Theory]
    [InlineData("profiles", "list")]
    [InlineData("hostkeys", "list")]
    [InlineData("connect", "6f0f5b0e-3a5c-4f0e-9d53-0b8f3a1f7c11")]
    [InlineData("exec", "6f0f5b0e-3a5c-4f0e-9d53-0b8f3a1f7c11", "true")]
    public async Task CommandThatNeedsTheFolder_SaysWhatIsWrong_WithoutAStackTrace(params string[] args)
    {
        var (exitCode, _, error) = await ConsoleCapture.RunAsync(() => Program.Main(args));

        exitCode.Should().Be(1);
        error.Should().Contain("can't create its data folder").And.NotContain("   at ");
    }

    [Fact]
    public async Task Help_StillWorks()
    {
        var (exitCode, _, _) = await ConsoleCapture.RunAsync(() => Program.Main(["--help"]));

        exitCode.Should().Be(0);
    }
}
