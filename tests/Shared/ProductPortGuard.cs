using System;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Xunit;

namespace AgentEyes.Tests.Shared
{
    /// <summary>
    /// The tripwire on the product's own port (issue #174). Linked into every test suite and armed by a module
    /// initializer before any test runs, it watches every outgoing TCP connect this test process makes - through
    /// the runtime's own socket telemetry, which reports each connect on the connecting thread BEFORE the
    /// connection is attempted - and if one is aimed at port 7882 it ends the test run at once, naming the test
    /// code that made it. The connect never leaves the process, so it never reaches a recorder running on this
    /// machine.
    ///
    /// Why the run ends instead of one test failing: telemetry cannot throw into the connecting code, and a
    /// connect to the live recorder is not a test failure to read about afterwards - it already told the caller,
    /// or the person's recorder, something false. Environment.FailFast is the one action that reliably stops it.
    ///
    /// The one place a connect to 7882 is allowed is inside an isolated network namespace - a namespace whose
    /// only interface is loopback, such as a container with no network or `unshare --net` - because nothing real
    /// can be listening there. Tests that need that are marked <see cref="IsolatedNetworkFactAttribute"/>, are
    /// reported SKIPPED everywhere else, and run in CI in the isolated step (ci.yml).
    ///
    /// What it does NOT see: a BIND (the runtime reports no bind event, and on Windows HttpListener binds inside
    /// the kernel's http.sys), and a child process the test starts. Binds are covered by the source rule in
    /// ProductPortGuardTests, which fails if the port appears in any test source outside an isolated test.
    /// </summary>
    internal static class ProductPortGuard
    {
        private static Tripwire? _tripwire;
        private static int _productPortConnectsSeen;
        private static int _connectsSeen;

        /// <summary>True once the tripwire is subscribed to the runtime's socket telemetry in this process.</summary>
        internal static bool IsArmed => _tripwire?.Subscribed == true;

        /// <summary>Every connect the tripwire has seen in this process, to any port - the instrument's own reading, so a
        /// test can prove the tripwire sees connects at all instead of trusting its silence.</summary>
        internal static int ConnectsSeen => Volatile.Read(ref _connectsSeen);

        /// <summary>Connects to the product port this process made while the tripwire allowed them (isolated namespace only).</summary>
        internal static int ProductPortConnectsSeen => Volatile.Read(ref _productPortConnectsSeen);

#pragma warning disable CA2255 // A module initializer is exactly the point: it must be armed before any test runs.
        [ModuleInitializer]
#pragma warning restore CA2255
        internal static void Arm()
        {
            _tripwire = new Tripwire();
        }

        /// <summary>
        /// The port a socket-telemetry connect address names, or null if it is not one this guard can read. The
        /// runtime renders the address as "Family:Size:{b0,b1,...}" where b0,b1 are the sockaddr port in network
        /// byte order - for both IPv4 ("InterNetwork:16:{...}") and IPv6 ("InterNetworkV6:28:{...}").
        /// </summary>
        internal static int? PortOf(string? address)
        {
            if (string.IsNullOrEmpty(address)) return null;
            if (!address.StartsWith("InterNetwork", StringComparison.Ordinal)) return null;
            int open = address.IndexOf('{');
            int close = address.IndexOf('}');
            if (open < 0 || close <= open) return null;
            string[] bytes = address.Substring(open + 1, close - open - 1).Split(',');
            if (bytes.Length < 2) return null;
            if (!byte.TryParse(bytes[0].Trim(), out byte hi) || !byte.TryParse(bytes[1].Trim(), out byte lo)) return null;
            return (hi << 8) | lo;
        }

        /// <summary>
        /// True when this process runs in a network namespace whose only interface is loopback, so nothing outside
        /// the namespace - in particular a person's recorder - is reachable on any port. Linux only: it reads
        /// /proc/self/net/dev, which lists the interfaces of THIS process's namespace (/sys/class/net would show
        /// the namespace that mounted /sys, which `unshare --net` does not change).
        /// </summary>
        internal static bool InIsolatedNetworkNamespace()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return false;
            const string dev = "/proc/self/net/dev";
            if (!File.Exists(dev)) return false;
            var interfaces = File.ReadAllLines(dev)
                .Skip(2)                                   // two header lines
                .Select(l => l.Split(':')[0].Trim())
                .Where(n => n.Length > 0)
                .ToArray();
            return interfaces.Length == 1 && interfaces[0] == "lo";
        }

        private sealed class Tripwire : EventListener
        {
            private readonly bool _isolated = InIsolatedNetworkNamespace();
            internal volatile bool Subscribed;

            protected override void OnEventSourceCreated(EventSource source)
            {
                if (source.Name != "System.Net.Sockets") return;
                EnableEvents(source, EventLevel.Informational);
                Subscribed = true;
            }

            protected override void OnEventWritten(EventWrittenEventArgs e)
            {
                if (e.EventName != "ConnectStart" || e.Payload == null || e.Payload.Count == 0) return;
                string? address = e.Payload[0] as string;
                Interlocked.Increment(ref _connectsSeen);
                if (PortOf(address) != TestPorts.ProductPort) return;
                if (_isolated)
                {
                    Interlocked.Increment(ref _productPortConnectsSeen);
                    return;
                }
                Environment.FailFast(
                    $"[ProductPortGuard] A test tried to CONNECT to port {TestPorts.ProductPort}, the AgentEyes Control API "
                    + "port, outside an isolated network namespace (issue #174). On this machine that reaches a real "
                    + "recorder, so the run is stopped before the connect is made. Give the code under test an injected "
                    + "port from TestPorts, or mark the test [IsolatedNetworkFact]. Address: " + address
                    + Environment.NewLine + "Connecting code:" + Environment.NewLine + Environment.StackTrace);
            }
        }
    }

    /// <summary>
    /// A fact that touches the product's own port and so may run ONLY inside an isolated network namespace
    /// (issue #174). Everywhere else it is reported SKIPPED with the reason - never silently passed - and CI runs it
    /// in the Linux job's isolated step, so it always runs somewhere.
    /// </summary>
    public sealed class IsolatedNetworkFactAttribute : FactAttribute
    {
        public IsolatedNetworkFactAttribute()
        {
            if (!ProductPortGuard.InIsolatedNetworkNamespace())
                Skip = $"touches port {TestPorts.ProductPort} (the AgentEyes Control API port), so it runs only in an isolated "
                       + "network namespace whose only interface is loopback - CI's isolated Linux step, or "
                       + "`docker run --network none` / `unshare --net`";
        }
    }
}
