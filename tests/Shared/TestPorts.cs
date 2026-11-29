using System;
using System.Net;
using System.Net.Sockets;

namespace AgentEyes.Tests.Shared
{
    /// <summary>
    /// The ONE way a test gets a loopback port for a server it starts (issue #174). Linked into every test suite.
    ///
    /// HttpListener cannot be asked for port 0, so a test cannot simply let the OS bind and read the port back
    /// from the listener itself. The port comes from the OS instead: a socket is bound to port 0, the kernel
    /// assigns a free port from its ephemeral range, that port is read back, and the socket is released. Then the
    /// server is started on it - and both steps happen under ONE process-wide lock, so no other test in this
    /// process can be handed the same port, or bind anything through this class, in between. That is what made two
    /// test classes able to collide (issue #161 pass 2) and why they no longer need to be serialised.
    ///
    /// What the lock cannot cover, stated rather than hidden: another PROCESS whose own port-0 bind is handed the
    /// same port in the microseconds between the release and the server's bind. The kernel picks a port-0 bind at
    /// random from roughly 14,000 (Linux) or 16,000 (macOS, Windows) candidates, so that needs a foreign bind inside
    /// that window AND the same pick; it has not been observed. The failure that WAS observed (CI 43912705840) was
    /// a different mechanism - the server's own Dispose binding its port a second time - fixed in
    /// HeadlessControlServer.Dispose.
    ///
    /// A port from here is never the product's own Control API port: the kernel hands port 0 out only from its
    /// ephemeral range, which begins far above 7882, and that is checked rather than assumed.
    /// </summary>
    internal static class TestPorts
    {
        /// <summary>The product's own Control API port (LocalAppConfig.DefaultPort). No test may bind or connect to it.</summary>
        internal const int ProductPort = 7882;

        private static readonly object Gate = new();

        /// <summary>
        /// Starts a server on a port the OS chose and returns what <paramref name="start"/> returned. The probe and
        /// the start run under one lock, so two tests in this process are never handed the same port. If
        /// <paramref name="start"/> throws, the exception reaches the test unchanged: a port that cannot be bound is
        /// a failure to read, never something to try again on another port.
        /// </summary>
        internal static T StartOnFreePort<T>(Func<int, T> start)
        {
            if (start == null) throw new ArgumentNullException(nameof(start));
            lock (Gate)
            {
                int port = PortTheOsAssigns();
                return start(port);
            }
        }

        /// <summary>
        /// A listening socket on a port the OS chose, HELD until the caller disposes it - the stranger in a collision
        /// control: a test that must prove code survives (or refuses) a port somebody else holds takes one of these,
        /// so the collision is deliberate and certain rather than hoped for.
        /// </summary>
        internal static TcpListener HoldAFreePort()
        {
            lock (Gate)
            {
                var holder = new TcpListener(IPAddress.Loopback, 0);
                holder.Start();
                int port = ((IPEndPoint)holder.LocalEndpoint).Port;
                if (port == ProductPort)
                {
                    holder.Stop();
                    throw new InvalidOperationException($"the OS assigned 127.0.0.1:{port}, the AgentEyes Control API port, to a port-0 bind");
                }
                return holder;
            }
        }

        /// <summary>The port a listener from <see cref="HoldAFreePort"/> holds.</summary>
        internal static int PortOf(TcpListener holder) => ((IPEndPoint)holder.LocalEndpoint).Port;

        /// <summary>Binds 127.0.0.1:0, reads back the port the OS assigned, and releases it.</summary>
        private static int PortTheOsAssigns()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            if (port == ProductPort)
                throw new InvalidOperationException(
                    $"the OS assigned 127.0.0.1:{port} - the AgentEyes Control API port - to a port-0 bind. This machine's "
                    + "ephemeral port range includes it; no test may use it, so narrow the range (Linux: "
                    + "net.ipv4.ip_local_port_range) before running the suite");
            return port;
        }
    }
}
