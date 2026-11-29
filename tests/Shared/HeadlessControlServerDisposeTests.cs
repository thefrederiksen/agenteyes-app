using System;
using System.Net;
using System.Net.Sockets;
using AgentEyes.Headless;
using Xunit;

namespace AgentEyes.Tests.Shared
{
    /// <summary>
    /// Issue #174: HeadlessControlServer.Dispose must release its port once and never bind it again.
    ///
    /// The managed HttpListener (Linux, macOS) re-binds the port inside Close() for every prefix missing from its
    /// live endpoint table. Stop() empties that table, so the old Dispose - Stop() then Close() - bound the port a
    /// second time after releasing it, and threw "Address already in use" when anything had taken it in between:
    /// the intermittent CI failure (run 43912705840, Linux, stack HttpEndPointManager.GetEPListener from
    /// RemovePrefixInternal from HttpListener.Close from HeadlessControlServer.Dispose).
    ///
    /// A started server cannot have its port taken between Stop() and Close() without a hook into Dispose. A server
    /// that never started reaches the SAME code - its prefix is just as absent from the live table - so these tests
    /// make the collision deliberate there: the port is held by a stranger for the whole test, and the old Dispose
    /// throws every time (docs/cencon/proof/flaky-174/). On Windows HttpListener is http.sys and Close() binds
    /// nothing, so these tests hold the contract there without being able to fail the old code.
    /// </summary>
    public sealed class HeadlessControlServerDisposeTests
    {
        [Fact]
        public void Dispose_NeverStartedOnAPortSomebodyHolds_DoesNotBindItAgain()
        {
            using var stranger = TestPorts.HoldAFreePort();
            var server = new HeadlessControlServer(new RecordingService(), TestPorts.PortOf(stranger));

            var thrown = Record.Exception(() => server.Dispose());

            Assert.Null(thrown);
            Assert.True(stranger.Server.IsBound, "the stranger lost the port it holds");
        }

        [Fact]
        public void Start_PortSomebodyHolds_TheExplanationSurvivesDispose()
        {
            // What `agenteyes serve` does (HeadlessHost.Run: using var server ...; server.Start()) on a machine where
            // another AgentEyes already holds the port. The old Dispose threw HttpListenerException "Address already
            // in use" out of the using block, REPLACING the UsageException that says what to do.
            using var stranger = TestPorts.HoldAFreePort();

            var thrown = Record.Exception(() =>
            {
                using var server = new HeadlessControlServer(new RecordingService(), TestPorts.PortOf(stranger));
                server.Start();
            });

            var usage = Assert.IsType<UsageException>(thrown);
            Assert.Contains("is already using port " + TestPorts.PortOf(stranger), usage.Message);
        }

        [Fact]
        public void Dispose_StartedAndServed_IsCleanAndASecondDisposeIsANoOp()
        {
            var server = TestPorts.StartOnFreePort(p => { var s = new HeadlessControlServer(new RecordingService(), p); s.Start(); return s; });
            using (var client = new TcpClient()) client.Connect(IPAddress.Loopback, server.Port);

            Assert.Null(Record.Exception(() => server.Dispose()));
            Assert.Null(Record.Exception(() => server.Dispose()));
        }
    }
}
