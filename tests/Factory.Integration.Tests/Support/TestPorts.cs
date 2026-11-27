using System.Net;
using System.Net.Sockets;

namespace Factory.Integration.Tests.Support;

/// Ports for apps and servers a test starts itself. Binding port 0 and releasing it lets the OS hand the same
/// ephemeral port to any other socket in the parallel run before the test uses it, so these come from a fixed
/// range below the Linux ephemeral range (32768-60999), never twice in a process.
public static class TestPorts
{
    private const int Low = 20000, Count = 10000;
    private static readonly object Gate = new();
    private static int _next = Random.Shared.Next(Count);
    private static readonly HashSet<int> Given = [];

    public static int Next()
    {
        lock (Gate)
        {
            for (var i = 0; i < Count; i++)
            {
                var port = Low + _next;
                _next = (_next + 1) % Count;
                if (Given.Contains(port) || !Bindable(port)) continue;
                Given.Add(port);
                return port;
            }
        }
        throw new InvalidOperationException($"no bindable port in {Low}-{Low + Count - 1}");
    }

    private static bool Bindable(int port)
    {
        try
        {
            using var l = new TcpListener(IPAddress.Loopback, port);
            l.Start();
            return true;
        }
        catch (SocketException) { return false; }
    }
}
