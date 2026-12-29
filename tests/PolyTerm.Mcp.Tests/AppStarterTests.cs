using AwesomeAssertions;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.Mcp.Tests;

/// <summary>For tests that change the process's environment variables, which every other test shares.</summary>
[CollectionDefinition("ProcessEnvironment", DisableParallelization = true)]
public sealed class ProcessEnvironmentCollection;

/// <summary>What starting PolyTerm for an agent needs besides the call itself, which <see cref="PolyTermClientTests"/> covers.</summary>
[Collection("ProcessEnvironment")]
public sealed class AppStarterTests : IDisposable
{
    private readonly string? _original = Environment.GetEnvironmentVariable(DataFolder.OverrideVariable);
    private readonly string _folder = Directory.CreateTempSubdirectory("pt-start-").FullName;

    public AppStarterTests() => Environment.SetEnvironmentVariable(DataFolder.OverrideVariable, _folder);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(DataFolder.OverrideVariable, _original);
        Directory.Delete(_folder, recursive: true);
    }

    [Theory]
    [InlineData("""{"mcpStartApp":true}""", true)]
    [InlineData("""{"mcpStartApp":false}""", false)]
    [InlineData("""{"mcpStartApp":"true"}""", false)]
    [InlineData("""{"theme":"dark"}""", false)]
    [InlineData("[]", false)]
    [InlineData("{", false)]
    [InlineData(null, false)]
    public void Setting_IsOnlyOnWhenTheFileSaysSo(string? settings, bool expected)
    {
        if (settings is not null) File.WriteAllText(Path.Combine(_folder, "settings.json"), settings);

        new AppStarter(_folder).IsEnabled.Should().Be(expected);
    }

    [Fact]
    public void Setting_IsOff_AndNoFolderIsMade_WhenThereIsNoDataFolder()
    {
        var missing = Path.Combine(_folder, "missing");
        Environment.SetEnvironmentVariable(DataFolder.OverrideVariable, missing);

        McpStartApp.IsEnabled().Should().BeFalse();

        Directory.Exists(missing).Should().BeFalse();
    }

    [Fact]
    public async Task TakeTurn_WaitsForTheOneBefore()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = await new AppStarter(_folder).TakeTurnAsync(ct);

        var second = new AppStarter(_folder).TakeTurnAsync(ct);
        await Task.Delay(300, ct);
        second.IsCompleted.Should().BeFalse();

        first.Dispose();
        (await second.WaitAsync(TimeSpan.FromSeconds(5), ct)).Dispose();
    }

    [Fact]
    public void Start_WithoutPolyTermInTheFolderAbove_SaysWhereItLooked()
    {
        var start = () => new AppStarter(Path.Combine(_folder, "mcp") + Path.DirectorySeparatorChar).Start();

        start.Should().Throw<InvalidOperationException>().WithMessage($"*{Path.Combine(_folder, "PolyTerm")}*");
    }

    [Fact]
    public void AgentVariables_AreClaudesOwn_AndOnlyUnderClaude()
    {
        string[] names = ["CLAUDECODE", "CLAUDE_CODE_MESSAGING_TOKEN", "CLAUDE_CONFIG_DIR", "GIT_EDITOR", "PATH", "POLYTERM_PIPE"];

        AppStarter.AgentVariables(names).Should().Equal("CLAUDECODE", "CLAUDE_CODE_MESSAGING_TOKEN", "GIT_EDITOR");
        AppStarter.AgentVariables(names[1..]).Should().BeEmpty("without Claude they are the user's own");
    }

    [Theory]
    [InlineData("/Applications/PolyTerm.app/Contents/MacOS/PolyTerm", "/Applications/PolyTerm.app")]
    [InlineData("/Users/a/polyterm/PolyTerm", null)]
    public void BundleOf_FindsTheAppAProgramIsIn(string program, string? expected) =>
        AppStarter.BundleOf(program).Should().Be(expected);
}
