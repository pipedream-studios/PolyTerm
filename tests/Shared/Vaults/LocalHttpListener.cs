using System.Net;
using System.Net.Sockets;

namespace PolyTerm.TestSupport;

/// <summary>
/// Starts an <see cref="HttpListener"/> on a free loopback port, retrying if the port turns out
/// to be taken (issue #702). That can happen either because another process or parallel test grabs
/// the port between <see cref="GetFreeTcpPort"/> and <see cref="HttpListener.Start"/>, or because
/// on Linux and macOS the <c>127.0.0.1</c> TCP probe can still bind a port that another
/// <see cref="HttpListener"/> in the same test run already registered, causing
/// <see cref="HttpListener.Start"/> to fail with a prefix conflict.
/// </summary>
internal static class LocalHttpListener
{
    public const int DefaultMaxAttempts = 10;

    /// <summary>
    /// Picks a free TCP port on loopback and starts an <see cref="HttpListener"/> on
    /// <c>http://localhost:&lt;port&gt;/</c>, retrying up to <paramref name="maxAttempts"/> times
    /// when <see cref="HttpListener.Start"/> throws <see cref="HttpListenerException"/>.
    /// </summary>
    public static HttpListener Start(out int port, Func<int>? pickPort = null, int maxAttempts = DefaultMaxAttempts)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
        pickPort ??= GetFreeTcpPort;

        for (var attempt = 1; ; attempt++)
        {
            var candidate = pickPort();
            var listener = new HttpListener();
            try
            {
                listener.Prefixes.Add($"http://localhost:{candidate}/");
                listener.Start();
                port = candidate;
                return listener;
            }
            catch (HttpListenerException) when (attempt < maxAttempts)
            {
                listener.Close();
            }
            catch
            {
                listener.Close();
                throw;
            }
        }
    }

    public static int GetFreeTcpPort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }
}
