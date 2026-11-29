// Issue #174 proof: what HttpListener does to its port in each lifecycle shape, on THIS runtime and OS.
// Every port is one the OS assigned (bind to port 0); the "stranger" is a second listener holding it.
// Case T binds 7882 and so runs ONLY in a network namespace whose sole interface is loopback.
using System.Diagnostics.Tracing;
using System.Net;
using System.Net.Sockets;
using System.Text;

static int Probe() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); int p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }
static TcpListener Hold(int p) { var s = new TcpListener(IPAddress.Loopback, p); s.Start(); return s; }
static void Run(string name, Action a)
{
    try { a(); Console.WriteLine($"{name}: OK"); }
    catch (Exception ex)
    {
        Console.WriteLine($"{name}: THREW {ex.GetType().Name}: {ex.Message}");
        foreach (var f in (ex.StackTrace ?? "").Split('\n').Where(f => f.Contains("System.Net")).Take(6)) Console.WriteLine("    " + f.Trim());
    }
}
static HttpListener Started(int p) { var h = new HttpListener(); h.Prefixes.Add($"http://127.0.0.1:{p}/"); h.Start(); return h; }
static bool Isolated() => File.Exists("/proc/self/net/dev")
    && File.ReadAllLines("/proc/self/net/dev").Skip(2).Select(l => l.Split(':')[0].Trim()).Where(n => n.Length > 0).SequenceEqual(new[] { "lo" });

Console.WriteLine($"runtime {Environment.Version}, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}");

// A - the OLD HeadlessControlServer.Dispose on a STARTED listener: Stop(), then a stranger takes the port, then Close().
Run("A  started; Stop(); stranger binds the port; Close()", () =>
{
    int p = Probe(); var h = Started(p); h.Stop();
    var s = Hold(p);
    try { h.Close(); } finally { s.Stop(); }
});
// B - the OLD Dispose on a listener that NEVER started, with a stranger holding the port all along.
Run("B  never started; stranger holds the port; Stop(); Close()", () =>
{
    int p = Probe(); var s = Hold(p);
    var h = new HttpListener(); h.Prefixes.Add($"http://127.0.0.1:{p}/");
    try { h.Stop(); h.Close(); } finally { s.Stop(); }
});
// C - the OLD Dispose after a FAILED Start (another program holds the port), as in `agenteyes serve`.
Run("C  Start() fails (port held); then Stop(); Close()", () =>
{
    int p = Probe(); var s = Hold(p);
    var h = new HttpListener(); h.Prefixes.Add($"http://127.0.0.1:{p}/");
    try { try { h.Start(); } catch (HttpListenerException e) { Console.WriteLine($"    (Start threw as expected: {e.Message})"); } h.Stop(); h.Close(); }
    finally { s.Stop(); }
});
// C2 - exactly what the OLD HeadlessControlServer did after a failed Start: Stop() with ObjectDisposedException
// swallowed, then Close().
Run("C2 Start() fails (port held); Stop() [ObjectDisposedException swallowed]; Close()", () =>
{
    int p = Probe(); var s = Hold(p);
    var h = new HttpListener(); h.Prefixes.Add($"http://127.0.0.1:{p}/");
    try
    {
        try { h.Start(); } catch (HttpListenerException) { }
        try { h.Stop(); } catch (ObjectDisposedException) { Console.WriteLine("    (Stop threw ObjectDisposedException - swallowed, as the old code did)"); }
        h.Close();
    }
    finally { s.Stop(); }
});
// D, E, F - the NEW Dispose: Prefixes.Clear() then Close(), or Close() alone after a failed Start.
Run("D  NEW: started; served one request; Prefixes.Clear(); stranger binds the port; Close()", () =>
{
    int p = Probe(); var h = Started(p);
    var t = new Thread(() => { try { var c = h.GetContext(); c.Response.OutputStream.Close(); } catch (HttpListenerException) { } }) { IsBackground = true }; t.Start();
    using (var c = new TcpClient()) { c.Connect(IPAddress.Loopback, p); c.GetStream().Write(Encoding.ASCII.GetBytes($"GET / HTTP/1.1\r\nHost: 127.0.0.1:{p}\r\nConnection: close\r\n\r\n")); c.GetStream().CopyTo(Stream.Null); }
    h.Prefixes.Clear();
    var s = Hold(p);
    try { h.Close(); } finally { s.Stop(); }
});
Run("E  NEW: never started; stranger holds the port; Prefixes.Clear(); Close()", () =>
{
    int p = Probe(); var s = Hold(p);
    var h = new HttpListener(); h.Prefixes.Add($"http://127.0.0.1:{p}/");
    try { h.Prefixes.Clear(); h.Close(); } finally { s.Stop(); }
});
Run("F  NEW: Start() fails (port held); Close() alone", () =>
{
    int p = Probe(); var s = Hold(p);
    var h = new HttpListener(); h.Prefixes.Add($"http://127.0.0.1:{p}/");
    try { try { h.Start(); } catch (HttpListenerException) { } h.Close(); } finally { s.Stop(); }
});
Run("G  after a failed Start() the prefixes are disposed (why F does not clear them)", () =>
{
    int p = Probe(); var s = Hold(p);
    var h = new HttpListener(); h.Prefixes.Add($"http://127.0.0.1:{p}/");
    try { try { h.Start(); } catch (HttpListenerException) { } _ = h.Prefixes.Count; } finally { s.Stop(); }
});

// T - what the runtime's socket telemetry reports for a connect to 7882 (the tripwire's input).
if (Isolated())
{
    using var tap = new Tap();
    try { using var c = new TcpClient(); c.Connect(IPAddress.Loopback, 7882); } catch (SocketException e) { Console.WriteLine($"T  connect to 127.0.0.1:7882 -> {e.SocketErrorCode}"); }
    try { using var h = new HttpClient(); h.GetAsync("http://localhost:7882/status").Wait(); } catch (AggregateException e) { Console.WriteLine($"T  HttpClient GET localhost:7882 -> {e.InnerException?.GetType().Name}"); }
    Thread.Sleep(200);
}
else Console.WriteLine("T  skipped: not in an isolated network namespace, and this case connects to 7882");

sealed class Tap : EventListener
{
    protected override void OnEventSourceCreated(EventSource s) { if (s.Name == "System.Net.Sockets") EnableEvents(s, EventLevel.Informational); }
    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        if (e.EventName == "ConnectStart") Console.WriteLine($"T  ConnectStart on thread {Environment.CurrentManagedThreadId}: {e.Payload?[0]}");
    }
}
