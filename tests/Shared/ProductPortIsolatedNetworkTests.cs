using System.Net;
using System.Net.Sockets;
using Xunit;

namespace AgentEyes.Tests.Shared
{
    /// <summary>
    /// Issue #174: the ONLY tests allowed to bind or connect to the product's own port (7882). Every test in this
    /// file is an [IsolatedNetworkFact]: it runs only in a network namespace whose sole interface is loopback, where
    /// nothing real can be listening, and is reported SKIPPED everywhere else. CI runs it in the Linux job's
    /// isolated step (`unshare --net`), so it always runs somewhere. ProductPortGuardTests fails the suite if a
    /// plain [Fact] or [Theory] ever lands in a file named like this one.
    /// </summary>
    public sealed class ProductPortIsolatedNetworkTests
    {
        /// <summary>
        /// The tripwire's live positive control, the canary: a real connect to 7882, and the tripwire must have SEEN
        /// it. Outside the isolated namespace the same connect ends the run before it is made, so this is the one
        /// place the instrument can be shown working on the real port.
        ///
        /// Nothing binds 7882 here, not even a stand-in: a test that holds a fixed port collides with every other
        /// copy of itself (this test did, with four suites running at once - docs/cencon/proof/flaky-174/), and the
        /// telemetry reports the connect ATTEMPT, so no listener is needed. In an isolated namespace nothing is
        /// listening on 7882, so the connect is refused - asserted, because anything else means the namespace is not
        /// the empty one this test was promised.
        /// </summary>
        [IsolatedNetworkFact]
        public void Tripwire_ARealConnectToTheProductPort_IsSeen()
        {
            int before = ProductPortGuard.ProductPortConnectsSeen;

            var refused = Assert.Throws<SocketException>(() =>
            {
                using var client = new TcpClient();
                client.Connect(IPAddress.Loopback, TestPorts.ProductPort);
            });

            Assert.Equal(SocketError.ConnectionRefused, refused.SocketErrorCode);
            Assert.True(ProductPortGuard.IsArmed, "the tripwire is not subscribed to System.Net.Sockets telemetry");
            Assert.Equal(before + 1, ProductPortGuard.ProductPortConnectsSeen);
        }
    }
}
