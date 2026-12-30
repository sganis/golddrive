// src/test/Service/TunnelTest.cs
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;

namespace golddrive_test.Service
{
    /// <summary>
    /// Mounts the test ssh server through a WebSocket, with a relay in this process
    /// playing termita's /tunnel. golddrive.exe runs directly, with a config.json of
    /// its own, so the user's settings and the installed golddrive are not involved.
    /// </summary>
    [TestClass]
    public class TunnelTest
    {
        private const string DRIVE = "V:";
        private static readonly string _host = Environment.GetEnvironmentVariable("GOLDDRIVE_HOST");
        private static readonly string _user = Environment.GetEnvironmentVariable("GOLDDRIVE_USER");

        [TestMethod]
        public void Drive_ThroughTunnel_CarriesFilesAndSurvivesADrop()
        {
            OnDrive("", (relay, cli, file) =>
            {
                var sent = new byte[1024 * 1024];
                new Random(1).NextBytes(sent);
                File.WriteAllBytes(file, sent);
                Assert.IsTrue(sent.SequenceEqual(File.ReadAllBytes(file)), "file changed on the way");
                // proves the drive used the tunnel and not a direct connection
                Assert.IsTrue(relay.Bytes > 2 * sent.Length, $"only {relay.Bytes} bytes through the tunnel");

                int before = relay.Tunnels;
                relay.DropAll();
                Assert.IsTrue(sent.SequenceEqual(File.ReadAllBytes(file)), "file changed after the drop");
                Assert.IsTrue(relay.Tunnels > before, "no new tunnel after the drop");
                File.Delete(file);
            });
        }

        /// <summary>
        /// An outage longer than all the reconnect attempts, as when a VPN drops. One
        /// connection, so that every operation meets the one that could not reconnect.
        /// </summary>
        [TestMethod]
        public void Drive_ServerDownForLong_ComesBackByItself()
        {
            OnDrive("-o connections=1", (relay, cli, file) =>
            {
                File.WriteAllText(file, "before");
                relay.Refuse = true;
                relay.DropAll();
                for (int i = 0; i < 3; i++)
                {
                    int refused = relay.Refused;
                    try
                    {
                        File.ReadAllText(file);
                        Assert.Fail("the server is still reachable");
                    }
                    catch (IOException) { }
                    // only the first one insists: the rest would hang Explorer
                    if (i > 0)
                        Assert.IsTrue(relay.Refused - refused < 5, $"{relay.Refused - refused} attempts in one read");
                }
                Assert.IsFalse(cli.HasExited, "golddrive died while the server was down");

                relay.Refuse = false;
                Assert.AreEqual("before", File.ReadAllText(file));
                File.Delete(file);
            });
        }

        private static void OnDrive(string options, Action<Relay, Process, string> test)
        {
            if (!SshAvailable())
                Assert.Inconclusive("SSH server not available");
            string exe = FindGolddriveExe();
            Assert.IsNotNull(exe, "golddrive.exe is not built");

            string data = Path.Combine(Path.GetTempPath(), "gdtunnel" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(data, "Golddrive"));
            string log = Path.Combine(data, "Golddrive", "golddrive.log");
            string file = $@"{DRIVE}\tmp\{Path.GetFileName(data)}.bin";

            using (var relay = new Relay())
            {
                File.WriteAllText(Path.Combine(data, "Golddrive", "config.json"),
                    $@"{{""Drives"":{{""{DRIVE}"":{{""Tunnel"":""{relay.Url}""}}}}}}");
                var start = new ProcessStartInfo(exe, $@"{DRIVE} \\golddrive\{_user}@{_host} {options}")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                start.EnvironmentVariables["LOCALAPPDATA"] = data;
                using (var cli = Process.Start(start))
                {
                    try
                    {
                        for (int i = 0; i < 150 && !cli.HasExited && !Directory.Exists(DRIVE + "\\"); i++)
                            Thread.Sleep(100);
                        Assert.IsTrue(Directory.Exists(DRIVE + "\\"), "not mounted:\n" + ReadLog(log));

                        test(relay, cli, file);
                    }
                    finally
                    {
                        if (!cli.HasExited)
                            cli.Kill();
                        cli.WaitForExit(5000);
                    }
                }
            }
            Directory.Delete(data, true);
        }

        private static string ReadLog(string log)
        {
            return File.Exists(log) ? File.ReadAllText(log) : "(no log)";
        }

        private static bool SshAvailable()
        {
            if (string.IsNullOrEmpty(_host))
                return false;
            try
            {
                using (var client = new TcpClient())
                    return client.ConnectAsync(_host, 22).Wait(3000);
            }
            catch (AggregateException)
            {
                return false;
            }
        }

        private static string FindGolddriveExe()
        {
            string dir = Path.GetDirectoryName(typeof(TunnelTest).Assembly.Location);
            while (dir != null)
            {
                string exe = Path.Combine(dir, "build", "Release", "x64", "golddrive.exe");
                if (File.Exists(exe))
                    return exe;
                dir = Path.GetDirectoryName(dir);
            }
            return null;
        }

        /// <summary>termita's /tunnel?host=H&amp;port=P: one WebSocket, one TCP connection.</summary>
        private sealed class Relay : IDisposable
        {
            private readonly HttpListener _http = new HttpListener();
            private readonly ConcurrentBag<TcpClient> _open = new ConcurrentBag<TcpClient>();
            private long _bytes;
            private int _tunnels;
            private int _refused;

            public string Url { get; }
            public long Bytes => Interlocked.Read(ref _bytes);
            /// <summary>Answer 502, as termita does when it cannot reach the server.</summary>
            public volatile bool Refuse;
            public int Refused => Volatile.Read(ref _refused);
            public int Tunnels => Volatile.Read(ref _tunnels);

            public Relay()
            {
                var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                int port = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();
                Url = $"ws://localhost:{port}/tunnel";
                _http.Prefixes.Add($"http://localhost:{port}/tunnel/");
                _http.Start();
                Task.Run(Accept);
            }

            public void DropAll()
            {
                while (_open.TryTake(out TcpClient tcp))
                    tcp.Close();
            }

            public void Dispose()
            {
                _http.Close();
                DropAll();
            }

            private async Task Accept()
            {
                try
                {
                    while (true)
                    {
                        HttpListenerContext context = await _http.GetContextAsync();
                        Task pipe = Task.Run(() => Pipe(context));
                    }
                }
                catch (Exception) when (!_http.IsListening)
                {
                    // Dispose closed the listener
                }
            }

            private async Task Pipe(HttpListenerContext context)
            {
                if (Refuse)
                {
                    Interlocked.Increment(ref _refused);
                    context.Response.StatusCode = 502;
                    context.Response.Close();
                    return;
                }
                var query = context.Request.QueryString;
                using (var tcp = new TcpClient { NoDelay = true })
                {
                    await tcp.ConnectAsync(query["host"], int.Parse(query["port"]));
                    _open.Add(tcp);
                    using (WebSocket ws = (await context.AcceptWebSocketAsync(null)).WebSocket)
                    {
                        Interlocked.Increment(ref _tunnels);
                        NetworkStream net = tcp.GetStream();
                        await Task.WhenAny(Up(ws, net), Down(net, ws));
                        ws.Abort();
                    }
                }
            }

            private async Task Up(WebSocket ws, NetworkStream net)
            {
                var buffer = new byte[65536];
                while (true)
                {
                    var r = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None);
                    if (r.MessageType == WebSocketMessageType.Close)
                        return;
                    await net.WriteAsync(buffer, 0, r.Count);
                    Interlocked.Add(ref _bytes, r.Count);
                }
            }

            private async Task Down(NetworkStream net, WebSocket ws)
            {
                var buffer = new byte[65536];
                int n;
                while ((n = await net.ReadAsync(buffer, 0, buffer.Length)) > 0)
                {
                    await ws.SendAsync(new ArraySegment<byte>(buffer, 0, n),
                        WebSocketMessageType.Binary, true, CancellationToken.None);
                    Interlocked.Add(ref _bytes, n);
                }
            }
        }
    }
}
