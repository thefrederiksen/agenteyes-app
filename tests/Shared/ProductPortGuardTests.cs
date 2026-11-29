using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace AgentEyes.Tests.Shared
{
    /// <summary>
    /// Issue #174: no test may BIND or CONNECT to the product's own Control API port (7882) except inside an
    /// isolated network namespace, and every test that binds a port gets it from <see cref="TestPorts"/>.
    ///
    /// Two halves, because neither sees everything:
    /// - the RUNTIME tripwire (<see cref="ProductPortGuard"/>) stops any connect to 7882 this process makes, however
    ///   indirect - through product code that defaults to the port, through an HttpClient - but sees no binds;
    /// - the SOURCE rule below sees binds and direct references, including the Windows http.sys bind no socket
    ///   event reports, but not a port computed at run time.
    /// Each half is proved to catch what it claims with a positive control here, never trusted on its silence.
    /// </summary>
    public sealed class ProductPortGuardTests
    {
        // ---- the runtime tripwire --------------------------------------------------------------------------------

        [Fact]
        public void Tripwire_IsArmedAndSeesARealConnect()
        {
            using var holder = Held(out int port);
            int before = ProductPortGuard.ConnectsSeen;

            using (var client = new TcpClient()) client.Connect(IPAddress.Loopback, port);

            // A presence reading, not an absence: the tripwire counted THIS connect, so it is subscribed and its
            // silence about 7882 in the rest of the run means something.
            Assert.True(ProductPortGuard.IsArmed, "the tripwire is not subscribed to System.Net.Sockets telemetry");
            Assert.True(ProductPortGuard.ConnectsSeen > before, "the tripwire saw no connect for a connect this test made");
        }

        [Theory]
        // The exact strings the .NET 8 runtime reports (captured in docs/cencon/proof/flaky-174/), IPv4-mapped,
        // IPv6 loopback, and plain IPv4.
        [InlineData("InterNetworkV6:28:{30,202,0,0,0,0,0,0,0,0,0,0,0,0,0,0,255,255,127,0,0,1,0,0,0,0}", 7882)]
        [InlineData("InterNetworkV6:28:{30,202,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,1,0,0,0,0}", 7882)]
        [InlineData("InterNetwork:16:{30,202,127,0,0,1,0,0,0,0,0,0,0,0}", 7882)]
        [InlineData("InterNetwork:16:{30,203,127,0,0,1,0,0,0,0,0,0,0,0}", 7883)]
        [InlineData("InterNetwork:16:{0,80,10,0,0,1,0,0,0,0,0,0,0,0}", 80)]
        public void PortOf_RuntimeConnectAddress_ReadsThePort(string address, int expected)
        {
            Assert.Equal(expected, ProductPortGuard.PortOf(address));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("Unix:110:{47,116,109,112}")]
        [InlineData("InterNetwork:16:{30}")]
        [InlineData("InterNetwork:16:30,202")]
        public void PortOf_NotAnInternetAddress_IsNull(string? address)
        {
            Assert.Null(ProductPortGuard.PortOf(address));
        }

        [Fact]
        public void IsolatedNetworkFact_OutsideAnIsolatedNamespace_IsReportedSkippedWithTheReason()
        {
            var fact = new IsolatedNetworkFactAttribute();
            if (ProductPortGuard.InIsolatedNetworkNamespace())
                Assert.Null(fact.Skip);
            else
                Assert.Contains("isolated network namespace", fact.Skip);
        }

        // ---- the allocator ---------------------------------------------------------------------------------------

        [Fact]
        public void StartOnFreePort_HandsOutAPortTheOsAssigned_NeverTheProductPort()
        {
            var ports = new List<int>();
            var held = new List<TcpListener>();
            try
            {
                for (int i = 0; i < 50; i++)
                {
                    var l = TestPorts.StartOnFreePort(p => { var t = new TcpListener(IPAddress.Loopback, p); t.Start(); return t; });
                    held.Add(l);
                    ports.Add(TestPorts.PortOf(l));
                }
            }
            finally { held.ForEach(h => h.Stop()); }

            Assert.DoesNotContain(TestPorts.ProductPort, ports);
            Assert.Equal(ports.Count, ports.Distinct().Count());
        }

        [Fact]
        public void StartOnFreePort_StartFails_TheErrorReachesTheTestUnchanged()
        {
            var boom = new InvalidOperationException("planted");
            var thrown = Assert.Throws<InvalidOperationException>(() => TestPorts.StartOnFreePort<int>(_ => throw boom));
            Assert.Same(boom, thrown);
        }

        // ---- the source rule -------------------------------------------------------------------------------------

        /// <summary>The files that define the rule itself, and so name the port and the bind APIs on purpose.</summary>
        private static readonly string[] RuleFiles = { "TestPorts.cs", "ProductPortGuard.cs", "ProductPortGuardTests.cs" };

        /// <summary>A test file whose name ends like this holds only [IsolatedNetworkFact] tests and may touch 7882.</summary>
        internal const string IsolatedFileSuffix = "IsolatedNetworkTests.cs";

        /// <summary>
        /// Every place the port's name appears in test code today without any socket - data parsed in memory or
        /// text compared - each with the reason. An entry that no longer matches FAILS the rule, so this list
        /// cannot quietly outlive the line it excuses.
        /// </summary>
        private static readonly (string File, string Line, string Why)[] DataOnly =
        {
            ("AlwaysOnAppTests.cs", "Config.FromJson(\"{\\\"Port\\\":7882}\")", "a config file parsed in memory"),
            ("AlwaysOnAppTests.cs", "\"\"Port\"\": 7882,", "a config file parsed in memory"),
            ("DecayLadderTests.cs", "Assert.StartsWith(\"http://127.0.0.1:\" + LocalAppConfig.Port + \"/recordings/rec/frame/\", s.RelativePath);", "compares the text of a generated link"),
            ("DecayLadderTests.cs", "Assert.Equal(LocalAppConfig.DefaultPort, cfg.Port);", "compares a config value"),
            ("WalkthroughRetirementTests.cs", "<img src=\\\"http://127.0.0.1:7882/recordings/rec/frame/12.5\\\"/>", "HTML fixture text"),
        };

        [Fact]
        public void NoTestSourceBindsOrNamesTheProductPort()
        {
            var files = TestSourceFiles();
            // An empty scan is a broken instrument, not a clean repository.
            Assert.True(files.Count > 100, $"the rule scanned only {files.Count} test files under {TestsRoot()}");

            var findings = new List<string>();
            var unused = DataOnly.ToList();
            foreach (var path in files)
            {
                string name = Path.GetFileName(path);
                if (RuleFiles.Contains(name)) continue;
                foreach (var f in Findings(name, File.ReadAllText(path)))
                {
                    var excuse = unused.FirstOrDefault(d => d.File == name && f.Line.Contains(d.Line, StringComparison.Ordinal));
                    if (excuse.File != null && f.Rule == Rule.ProductPort) { unused.Remove(excuse); continue; }
                    findings.Add($"{Relative(path)}:{f.LineNumber}: {f.Rule}: {f.Line.Trim()}");
                }
            }

            Assert.True(findings.Count == 0,
                "Issue #174: these test lines bind a port without TestPorts, or name the AgentEyes Control API port (7882) "
                + "outside an isolated test. Get the port from TestPorts.StartOnFreePort / HoldAFreePort and inject it; a "
                + "test that genuinely needs 7882 goes in a *" + IsolatedFileSuffix + " file as an [IsolatedNetworkFact]:"
                + Environment.NewLine + string.Join(Environment.NewLine, findings));
            Assert.True(unused.Count == 0,
                "these data-only excuses no longer match any line - delete them: "
                + string.Join("; ", unused.Select(u => u.File + ": " + u.Line)));
        }

        /// <summary>The positive control: each shape the rule exists for is planted, and each must be found.</summary>
        [Theory]
        [InlineData("var l = new TcpListener(IPAddress.Loopback, {PORT});", Rule.ProductPort)]
        [InlineData("var probe = new TcpListener(IPAddress.Loopback, LocalAppConfig.DefaultPort);", Rule.ProductPort)]
        [InlineData("await http.GetAsync(\"http://127.0.0.1:{PORT}/status\");", Rule.ProductPort)]
        [InlineData("await http.GetAsync(LocalAppConfig.Base + \"status\");", Rule.ProductPort)]
        [InlineData("var c = new HttpClient { BaseAddress = new Uri(ControlClient.BaseUrl) };", Rule.ProductPort)]
        [InlineData("client.Connect(IPAddress.Loopback, TestPorts.ProductPort);", Rule.ProductPort)]
        [InlineData("var l = new TcpListener(IPAddress.Loopback, 0);", Rule.RawBind)]
        [InlineData("using var h = new HttpListener();", Rule.RawBind)]
        [InlineData("listener.Prefixes.Add(url);", Rule.RawBind)]
        [InlineData("socket.Bind(new IPEndPoint(IPAddress.Loopback, port));", Rule.RawBind)]
        [InlineData("using var server = new RestServer(svc, port);", Rule.ServerOutsideAllocator)]
        [InlineData("_server = new HeadlessControlServer(new RecordingService(), port);", Rule.ServerOutsideAllocator)]
        public void Findings_PlantedShape_IsFound(string line, Rule expected)
        {
            string source = "class T {\n    void M() {\n        " + line.Replace("{PORT}", TestPorts.ProductPort.ToString()) + "\n    }\n}\n";
            var found = Findings("Planted.cs", source).ToList();
            Assert.Contains(found, f => f.Rule == expected && f.LineNumber == 3);
        }

        [Fact]
        public void Findings_IsolatedFileWithAPlainFact_IsFound()
        {
            string source = "class T {\n    [Fact]\n    public void M() { }\n}\n";
            Assert.Contains(Findings("Planted" + IsolatedFileSuffix, source), f => f.Rule == Rule.PlainFactInIsolatedFile);
        }

        /// <summary>The negative control: the shapes the rule must NOT flag.</summary>
        [Theory]
        [InlineData("// a comment naming port 7882 and new TcpListener(IPAddress.Loopback, 7882)")]
        [InlineData("/* new HttpListener(); 7882 */ int x = 1;")]
        [InlineData("var server = TestPorts.StartOnFreePort(p => { var s = new RestServer(svc, p); s.Start(); return s; });")]
        [InlineData("var s = TestPorts.StartOnFreePort(p => new HeadlessControlServer(new RecordingService(), p));")]
        [InlineData("int frames = 78820;")]
        [InlineData("string url = \"http://example.com//7883\";")]
        public void Findings_CleanShape_IsNotFound(string line)
        {
            string source = "class T {\n    void M() {\n        " + line + "\n    }\n}\n";
            Assert.Empty(Findings("Planted.cs", source));
        }

        [Fact]
        public void Findings_IsolatedFile_MayNameTheProductPortInAnIsolatedFact()
        {
            string source = "class T {\n    [IsolatedNetworkFact]\n    public void M() { var l = new TcpListener(IPAddress.Loopback, TestPorts.ProductPort); }\n}\n";
            Assert.Empty(Findings("Planted" + IsolatedFileSuffix, source));
        }

        public enum Rule { ProductPort, RawBind, ServerOutsideAllocator, PlainFactInIsolatedFile }

        private sealed record Finding(Rule Rule, int LineNumber, string Line);

        private static readonly Regex ProductPortToken = new(
            @"(?<![\w.])" + TestPorts.ProductPort + @"(?!\d)|\bDefaultPort\b|\bControlClient\.BaseUrl\b|\bLocalAppConfig\.(Base|Port)\b|\bProductPort\b",
            RegexOptions.Compiled);
        private static readonly Regex RawBindToken = new(
            @"\bnew\s+(TcpListener|HttpListener|UdpClient)\b|\bPrefixes\.Add\s*\(|\.Bind\s*\(|\bnew\s+Socket\s*\(",
            RegexOptions.Compiled);
        private static readonly Regex ServerToken = new(@"\bnew\s+(RestServer|HeadlessControlServer)\s*\(", RegexOptions.Compiled);
        private static readonly Regex PlainFact = new(@"\[\s*(Fact|Theory)\b", RegexOptions.Compiled);

        private static IEnumerable<Finding> Findings(string fileName, string source)
        {
            bool isolated = fileName.EndsWith(IsolatedFileSuffix, StringComparison.Ordinal);
            string[] code = WithoutComments(source).Split('\n');
            string[] original = source.Split('\n');
            for (int i = 0; i < code.Length; i++)
            {
                string line = code[i];
                string shown = original[i].TrimEnd('\r');
                if (isolated)
                {
                    if (PlainFact.IsMatch(line)) yield return new Finding(Rule.PlainFactInIsolatedFile, i + 1, shown);
                    continue;
                }
                if (ProductPortToken.IsMatch(line)) yield return new Finding(Rule.ProductPort, i + 1, shown);
                if (RawBindToken.IsMatch(line)) yield return new Finding(Rule.RawBind, i + 1, shown);
                if (ServerToken.IsMatch(line) && !line.Contains("TestPorts.", StringComparison.Ordinal))
                    yield return new Finding(Rule.ServerOutsideAllocator, i + 1, shown);
            }
        }

        /// <summary>
        /// The source with every comment blanked and every string kept, line breaks preserved so line numbers still
        /// match. Strings stay because a URL in a string is exactly how a test reaches a port; comments go because a
        /// comment explaining the rule is not a breach of it. Handles regular, verbatim, interpolated (holes included)
        /// and raw string literals, and char literals.
        /// </summary>
        internal static string WithoutComments(string s)
        {
            var o = new StringBuilder(s.Length);
            var holes = new Stack<int>();   // brace depth inside each open interpolation hole
            int i = 0;
            void Copy(int n) { o.Append(s, i, n); i += n; }
            void Blank() { o.Append(s[i] == '\n' ? '\n' : ' '); i++; }
            bool At(string t) => string.CompareOrdinal(s, i, t, 0, t.Length) == 0;

            // Scans a string literal starting at i (prefix included). Interpolation holes recurse into code.
            void StringLiteral()
            {
                int start = i;
                bool interp = false, verbatim = false;
                while (s[i] == '$' || s[i] == '@') { if (s[i] == '$') interp = true; else verbatim = true; i++; }
                o.Append(s, start, i - start);
                if (!verbatim)
                {
                    int quotes = 0;
                    while (i + quotes < s.Length && s[i + quotes] == '"') quotes++;
                    if (quotes >= 3)
                    {
                        // raw string literal: it ends at the same run of quotes
                        string close = new string('"', quotes);
                        int end = s.IndexOf(close, i + quotes, StringComparison.Ordinal);
                        end = end < 0 ? s.Length : end + quotes;
                        o.Append(s, i, end - i); i = end;
                        return;
                    }
                }
                Copy(1);   // the opening quote
                while (i < s.Length)
                {
                    char c = s[i];
                    if (verbatim && c == '"' && i + 1 < s.Length && s[i + 1] == '"') { Copy(2); continue; }
                    if (!verbatim && c == '\\') { Copy(Math.Min(2, s.Length - i)); continue; }
                    if (c == '"') { Copy(1); return; }
                    if (interp && c == '{')
                    {
                        if (i + 1 < s.Length && s[i + 1] == '{') { Copy(2); continue; }
                        Copy(1);
                        Code(untilHoleClose: true);
                        continue;
                    }
                    Copy(1);
                }
            }

            void Code(bool untilHoleClose)
            {
                int depth = 0;
                while (i < s.Length)
                {
                    if (At("//")) { while (i < s.Length && s[i] != '\n') Blank(); continue; }
                    if (At("/*")) { Blank(); Blank(); while (i < s.Length && !At("*/")) Blank(); if (i < s.Length) { Blank(); Blank(); } continue; }
                    char c = s[i];
                    if (c == '"' || ((c == '$' || c == '@') && i + 1 < s.Length && (s[i + 1] == '"' || s[i + 1] == '$' || s[i + 1] == '@')))
                    { StringLiteral(); continue; }
                    if (c == '\'')
                    {
                        Copy(1);
                        while (i < s.Length && s[i] != '\'' && s[i] != '\n') Copy(s[i] == '\\' ? Math.Min(2, s.Length - i) : 1);
                        if (i < s.Length && s[i] == '\'') Copy(1);
                        continue;
                    }
                    if (untilHoleClose)
                    {
                        if (c == '{') depth++;
                        else if (c == '}') { if (depth == 0) { Copy(1); return; } depth--; }
                    }
                    Copy(1);
                }
            }

            Code(untilHoleClose: false);
            return o.ToString();
        }

        private static List<string> TestSourceFiles()
        {
            string root = TestsRoot();
            string sep = Path.DirectorySeparatorChar.ToString();
            return Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories)
                .Where(p => !p.Contains(sep + "bin" + sep) && !p.Contains(sep + "obj" + sep)
                            && !p.Contains(sep + "evidence-identity-corpus" + sep))
                .ToList();
        }

        private static string Relative(string path) => Path.GetRelativePath(Path.GetDirectoryName(TestsRoot())!, path).Replace('\\', '/');

        /// <summary>The repository's tests/ folder: beside the nearest AgentEyes.sln above the test binary.</summary>
        private static string TestsRoot()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "AgentEyes.sln"))) return Path.Combine(dir.FullName, "tests");
            }
            throw new InvalidOperationException($"AgentEyes.sln not found above {AppContext.BaseDirectory} - this rule reads the test sources and must run from a build inside the repository");
        }

        private static TcpListener Held(out int port)
        {
            var holder = TestPorts.HoldAFreePort();
            port = TestPorts.PortOf(holder);
            return holder;
        }
    }
}
