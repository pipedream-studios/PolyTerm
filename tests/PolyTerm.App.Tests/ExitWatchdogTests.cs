using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Issue #797: PolyTerm ends even if its event loop doesn't.</summary>
public class ExitWatchdogTests
{
    [Fact]
    public async Task EndsTheProcessWithTheExitCodeAsItIsWhenTheTimeIsUp()
    {
        var code = 0;
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        ExitWatchdog.Start(NullLogger.Instance, () => Volatile.Read(ref code), TimeSpan.FromMilliseconds(200), exited.SetResult);
        Volatile.Write(ref code, 3); // as a later Exit handler would

        Assert.Equal(3, await exited.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void WaitsLessThanTheUpdatersDo() =>
        Assert.InRange(ExitWatchdog.Delay, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60));
}
