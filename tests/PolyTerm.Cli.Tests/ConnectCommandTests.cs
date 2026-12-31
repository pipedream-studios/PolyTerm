using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PolyTerm.Cli.Commands;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.Cli.Tests;

/// <summary>
/// Covers a failed connect, which must give a clean message rather than an exception dump. A successful one
/// isn't covered: it reads the process's real stdin, which would hang the test process.
/// </summary>
[Collection("ConsoleRedirect")]
public sealed class ConnectCommandTests
{
    private static IServiceProvider MakeServices(ISessionManager sessionManager) =>
        new ServiceCollection().AddSingleton(sessionManager).BuildServiceProvider();

    [Fact]
    public async Task ConnectFailure_PrintsACleanMessage_AndReturnsExitCode1_NotAnUnhandledExceptionDump()
    {
        var sessionManager = new Mock<ISessionManager>();
        var badId = Guid.NewGuid();
        sessionManager.Setup(s => s.OpenAsync(badId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException($"Profile {badId} not found."));

        var command = ConnectCommand.Build(MakeServices(sessionManager.Object));

        var (exitCode, _, error) = await ConsoleCapture.RunAsync(command, badId.ToString());

        exitCode.Should().Be(1);
        error.Should().Contain("Connect failed:").And.Contain($"Profile {badId} not found.");
        error.Should().NotContain("at PolyTerm", "a clean one-line message should replace the stack-trace dump, not sit alongside it");
    }

    [Fact]
    public async Task ConnectFailure_WithADifferentExceptionType_StillProducesACleanMessage()
    {
        // The fix catches Exception broadly (a CLI top-level boundary, matching the guidance that
        // system-boundary code may catch broadly) — confirm it's not accidentally narrowed to one type.
        var sessionManager = new Mock<ISessionManager>();
        var id = Guid.NewGuid();
        sessionManager.Setup(s => s.OpenAsync(id, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("Connection timed out."));

        var command = ConnectCommand.Build(MakeServices(sessionManager.Object));

        var (exitCode, _, error) = await ConsoleCapture.RunAsync(command, id.ToString());

        exitCode.Should().Be(1);
        error.Should().Contain("Connect failed: Connection timed out.");
    }
}
