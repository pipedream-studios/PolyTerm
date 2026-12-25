using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.Protocols.Web.Tests;

/// <summary>
/// Covers <see cref="WebSession"/>'s default <c>ConnectAsync</c> path: an embedded-WebView tab
/// (<see cref="IProtocolSession.Web"/> populated, matching <c>BuildUrl</c>'s existing scheme/port
/// logic). The "openExternally" opt-out isn't covered here — it calls <c>Process.Start</c> with
/// <c>UseShellExecute = true</c>, which genuinely launches the OS default browser; doing that from an
/// automated unit test run would pop a real browser window on every build (and behave unpredictably
/// on CI runners with no configured default browser). That path is exercised instead by Stage 14's
/// manual smoke test against the real running app.
/// </summary>
public sealed class WebSessionTests
{
    private sealed class AlwaysTrustHostKeyPolicy : IHostKeyPolicy
    {
        public Task<HostKeyDecision> EvaluateAsync(HostKeyInfo key, CancellationToken ct = default) =>
            Task.FromResult(HostKeyDecision.Trust);
    }

    private static SessionContext MakeContext(string host, int port = 0) => new()
    {
        SessionId = Guid.NewGuid(),
        Profile = new ConnectionProfile { Name = "test-web", ProtocolId = "https", Host = host, Port = port },
        HostKeyPolicy = new AlwaysTrustHostKeyPolicy(),
    };

    [Fact]
    public async Task ConnectAsync_Default_ExposesAWebChannel_WithTheExpectedUrl()
    {
        var ctx = MakeContext("example.com");
        var session = new WebSession(ctx, "https", NullLogger<WebSession>.Instance);

        await session.ConnectAsync(TestContext.Current.CancellationToken);

        session.State.Should().Be(SessionState.Connected);
        session.Web.Should().NotBeNull("the default behavior is now an embedded WebView tab, not an external browser launch");
        session.Web!.CurrentUri.Should().Be(new Uri("https://example.com"));
    }

    [Fact]
    public async Task ConnectAsync_Default_AppendsANonDefaultPort()
    {
        var ctx = MakeContext("example.com", port: 8443);
        var session = new WebSession(ctx, "https", NullLogger<WebSession>.Instance);

        await session.ConnectAsync(TestContext.Current.CancellationToken);

        session.Web!.CurrentUri.Should().Be(new Uri("https://example.com:8443"));
    }

    // The log is saved to disk (issue #366), so a URL's secrets must stay out of it.
    [Fact]
    public async Task ConnectAsync_LeavesCredentialsAndQueryOutOfTheLog_ButNotOutOfTheUrlItOpens()
    {
        const string url = "https://alice:hunter2@example.com:8443/console?token=abc123#key=def456";
        var logger = new RecordingLogger();
        var session = new WebSession(MakeContext(url), "https", logger);

        await session.ConnectAsync(TestContext.Current.CancellationToken);

        session.Web!.CurrentUri.Should().Be(new Uri(url));
        logger.Messages.Should().ContainSingle().Which.Should()
            .Be("Embedding https://example.com:8443/console (query or fragment left out) in a WebView tab.");
    }

    [Fact]
    public async Task ConnectAsync_AFailure_LeavesCredentialsOutOfTheLog()
    {
        // The space makes the URL unparseable, so opening the tab throws.
        var logger = new RecordingLogger();
        var session = new WebSession(MakeContext("https://alice:hunter2@exa mple.com/"), "https", logger);

        var connect = () => session.ConnectAsync(TestContext.Current.CancellationToken);

        await connect.Should().ThrowAsync<UriFormatException>();
        logger.Messages.Should().NotBeEmpty().And.NotContain(m => m.Contains("hunter2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WebChannel_NavigateAsync_LeavesCurrentUriUnchangedWhenHostFails()
    {
        var initial = new Uri("https://example.test/start");
        var next = new Uri("https://example.test/next");
        var channel = new WebChannel(initial);
        var navigatedEvents = new List<Uri>();
        channel.Navigated += (_, u) => navigatedEvents.Add(u);

        var failingHost = new FakeWebViewHost { Navigate = (_, _) => Task.FromException(new InvalidOperationException("nav failed")) };
        channel.AttachHost(failingHost);

        var act = () => channel.NavigateAsync(next, TestContext.Current.CancellationToken);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("nav failed");
        channel.CurrentUri.Should().Be(initial);
        navigatedEvents.Should().BeEmpty();

        var okHost = new FakeWebViewHost { Navigate = (_, _) => Task.CompletedTask };
        channel.AttachHost(okHost);
        await channel.NavigateAsync(next, TestContext.Current.CancellationToken);
        channel.CurrentUri.Should().Be(next);
        navigatedEvents.Should().Equal(next);
    }

    private sealed class FakeWebViewHost : IWebViewHost
    {
        public required Func<Uri, CancellationToken, Task> Navigate { get; init; }
        public Task NavigateAsync(Uri uri, CancellationToken ct) => Navigate(uri, ct);
        public Task<string?> InvokeScriptAsync(string script, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<byte[]?> CaptureScreenshotAsync(CancellationToken ct) => Task.FromResult<byte[]?>(null);
    }

    /// <summary>Keeps each entry as it would be written: the message, and the exception if one was passed.</summary>
    private sealed class RecordingLogger : ILogger<WebSession>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(exception is null ? formatter(state, exception) : $"{formatter(state, exception)} {exception}");
    }
}
