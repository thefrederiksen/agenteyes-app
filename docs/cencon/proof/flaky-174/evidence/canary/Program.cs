using System.Net;
using System.Net.Sockets;
// Canary: listens on 127.0.0.1:7882 INSIDE the container and records every connection it accepts.
var l = new TcpListener(IPAddress.Loopback, 7882); l.Start();
File.WriteAllText("/tmp/canary-ready", "ready");
int n = 0;
while (true) { using var c = l.AcceptTcpClient(); n++; File.WriteAllText("/tmp/canary-count", n.ToString()); Console.WriteLine($"[canary] accepted connection {n}"); }
