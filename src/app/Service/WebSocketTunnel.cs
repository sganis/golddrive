// src/app/Service/WebSocketTunnel.cs
using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;

namespace golddrive
{
    /// <summary>The tunnel could not be opened. The message is for the user.</summary>
    public class TunnelException : Exception
    {
        public TunnelException(string message) : base(message) { }
    }

    /// <summary>
    /// One ssh connection carried by termita's /tunnel WebSocket, for VPN users whose
    /// port 22 is blocked. SSH.NET only connects to a host and port, so it is given a
    /// local port whose first connection is copied to the WebSocket. Only the app's own
    /// checks and key setup go through here: golddrive.exe opens its own tunnels.
    /// </summary>
    public sealed class WebSocketTunnel : IDisposable
    {
        public const string LOCAL_HOST = "127.0.0.1";
        const int BUFFER_SIZE = 32 * 1024;
        // termita gives the server 15 s to answer before its 502
        static readonly TimeSpan TIMEOUT = TimeSpan.FromSeconds(20);

        private readonly ClientWebSocket ws = new ClientWebSocket();
        private readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);

        public int Port { get; }

        /// <summary>
        /// Opens the drive's tunnel, or returns null if it has none. Throws
        /// TunnelException with the reason if termita refuses or is not there.
        /// </summary>
        public static WebSocketTunnel Open(Drive drive)
        {
            return string.IsNullOrEmpty(drive.Tunnel) ? null : new WebSocketTunnel(drive);
        }

        public static bool IsValidUrl(string url)
        {
            return Uri.TryCreate(url, UriKind.Absolute, out Uri uri) &&
                (uri.Scheme == "wss" || uri.Scheme == "ws");
        }

        private WebSocketTunnel(Drive drive)
        {
            if (!IsValidUrl(drive.Tunnel))
                throw new TunnelException($"Invalid tunnel URL: {drive.Tunnel}");
            string separator = drive.Tunnel.Contains("?") ? "&" : "?";
            var url = new Uri($"{drive.Tunnel}{separator}host={Uri.EscapeDataString(drive.Host)}&port={drive.CurrentPort}");

            // the Windows proxy settings with the user's own credentials, like the CLI
            IWebProxy proxy = WebRequest.GetSystemWebProxy();
            proxy.Credentials = CredentialCache.DefaultCredentials;
            ws.Options.Proxy = proxy;
            try
            {
                using (var timeout = new CancellationTokenSource(TIMEOUT))
                    Task.Run(() => ws.ConnectAsync(url, timeout.Token)).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                ws.Dispose();
                throw new TunnelException(Reason(ex, drive.Host, url));
            }
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task.Run(Pipe);
        }

        public void Dispose()
        {
            listener.Stop();
            ws.Abort();
            ws.Dispose();
        }

        private static string Reason(Exception ex, string host, Uri url)
        {
            for (var e = ex; e != null; e = e.InnerException)
            {
                if ((e as WebException)?.Response is HttpWebResponse response)
                {
                    int code = (int)response.StatusCode;
                    switch (code)
                    {
                        case 403: return $"termita does not allow {host}, it is not in its TUNNEL_TARGETS.";
                        case 404: return $"There is no tunnel at {url.GetLeftPart(UriPartial.Path)}.";
                        case 502: return $"termita could not reach {host}.";
                        case 503: return "termita is at its tunnel limit, try again later.";
                        default: return $"termita answered HTTP {code}.";
                    }
                }
            }
            if (ex is OperationCanceledException)
                return $"termita does not respond at {url.Host}.";
            return $"Cannot reach termita at {url.Host}: {ex.GetBaseException().Message}";
        }

        private async Task Pipe()
        {
            try
            {
                using (TcpClient tcp = await listener.AcceptTcpClientAsync().ConfigureAwait(false))
                {
                    tcp.NoDelay = true;
                    NetworkStream net = tcp.GetStream();
                    await Task.WhenAny(Up(net), Down(net)).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // disposed before anybody connected
            }
        }

        private async Task Up(Stream net)
        {
            var buffer = new byte[BUFFER_SIZE];
            int n;
            while ((n = await net.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                await ws.SendAsync(new ArraySegment<byte>(buffer, 0, n), WebSocketMessageType.Binary,
                    true, CancellationToken.None).ConfigureAwait(false);
        }

        private async Task Down(Stream net)
        {
            var buffer = new byte[BUFFER_SIZE];
            while (true)
            {
                var r = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None)
                    .ConfigureAwait(false);
                if (r.MessageType == WebSocketMessageType.Close)
                    return;
                await net.WriteAsync(buffer, 0, r.Count).ConfigureAwait(false);
            }
        }
    }
}
