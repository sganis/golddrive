// src/test/Service/Relay.cs
using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;

namespace golddrive_test.Service
{
    /// <summary>termita's /tunnel?host=H&amp;port=P: one WebSocket, one TCP connection.</summary>
    internal sealed class Relay : IDisposable
    {
        private readonly HttpListener _http = new HttpListener();
        private readonly ConcurrentBag<TcpClient> _open = new ConcurrentBag<TcpClient>();
        private long _bytes;
        private int _tunnels;
        private int _refused;

        public string Url { get; }
        public long Bytes => Interlocked.Read(ref _bytes);
        /// <summary>HTTP status to refuse with, as termita does; 0 lets everybody in.</summary>
        public volatile int Refuse;
        /// <summary>Server to connect to whatever host is asked for; null obeys the request.</summary>
        public volatile string Server;
        /// <summary>The last host asked for.</summary>
        public volatile string Asked;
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
            if (Refuse != 0)
            {
                Interlocked.Increment(ref _refused);
                context.Response.StatusCode = Refuse;
                context.Response.Close();
                return;
            }
            var query = context.Request.QueryString;
            using (var tcp = new TcpClient { NoDelay = true })
            {
                Asked = query["host"];
                await tcp.ConnectAsync(Server ?? Asked, int.Parse(query["port"]));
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
