// src/app/Service/SshService.cs
using Renci.SshNet;
using Renci.SshNet.Common;
using System;
using System.IO;
using System.Net.Sockets;
using System.Text;

namespace golddrive
{
    public class SshService
    {
        const int TIMEOUT = 20;

        /// <summary>
        /// Flattens an exception chain into "Type: message &lt;- Type: message".
        /// The user-facing classifications below ("Host does not respond") are
        /// deliberately vague, which hides the cause when a connection fails for
        /// a reason nobody anticipated -- an SSH failure that reproduced only on
        /// CI cost several diagnosis rounds because the real exception was
        /// discarded here. Inner exceptions carry the actual protocol error.
        /// </summary>
        private static string Detail(Exception ex)
        {
            var sb = new StringBuilder();
            for (var e = ex; e != null; e = e.InnerException)
            {
                if (sb.Length > 0)
                    sb.Append(" <- ");
                sb.Append(e.GetType().Name).Append(": ").Append(e.Message);
            }
            return sb.ToString();
        }
        private readonly string appPath;

        public SshService(string appPath)
        {
            this.appPath = appPath;
        }

        /// <summary>
        /// Password login that also answers keyboard-interactive prompts with the
        /// password. SSH.NET's password constructor offers only the "password"
        /// method, so servers that allow just keyboard-interactive (PAM) rejected
        /// the app even though ssh.exe logs in fine.
        /// </summary>
        private static ConnectionInfo PasswordLogin(Drive drive, WebSocketTunnel tunnel, string password)
        {
            var kbd = new KeyboardInteractiveAuthenticationMethod(drive.CurrentUser);
            kbd.AuthenticationPrompt += (s, e) =>
            {
                foreach (var prompt in e.Prompts)
                    prompt.Response = password;
            };
            return new ConnectionInfo(HostOf(drive, tunnel), PortOf(drive, tunnel), drive.CurrentUser,
                new PasswordAuthenticationMethod(drive.CurrentUser, password), kbd);
        }

        // where to connect: the server, or the local end of the drive's tunnel
        private static string HostOf(Drive drive, WebSocketTunnel tunnel)
        {
            return tunnel == null ? drive.Host : WebSocketTunnel.LOCAL_HOST;
        }

        private static int PortOf(Drive drive, WebSocketTunnel tunnel)
        {
            return tunnel == null ? drive.CurrentPort : tunnel.Port;
        }

        public ReturnBox TestHost(Drive drive)
        {
            ReturnBox r = new ReturnBox();
            try
            {
                using (var tunnel = WebSocketTunnel.Open(drive))
                {
                    if (tunnel != null)
                    {
                        // termita only accepts once it is connected to the server
                        r.MountStatus = MountStatus.OK;
                        r.Success = true;
                        return r;
                    }
                }
                using (var client = new TcpClient())
                {
                    var result = client.BeginConnect(drive.Host,
                        drive.CurrentPort, null, null);
                    var success = result.AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(5));
                    if (!success)
                    {
                        throw new Exception("Timeout. Server unknown or does not respond.");
                    }
                    try
                    {
                        client.EndConnect(result);
                    }
                    catch (SocketException)
                    {
                        throw new Exception("Connection refused by server.");
                    }
                    if (client.Connected)
                    {
                        r.MountStatus = MountStatus.OK;
                        r.Success = true;
                    }
                }
            }
            catch (TunnelException ex)
            {
                r.MountStatus = MountStatus.BAD_HOST;
                r.Error = ex.Message;
            }
            catch (Exception ex)
            {
                r.MountStatus = MountStatus.BAD_HOST;
                r.Error = Detail(ex);
            }
            return r;
        }

        public ReturnBox TestPassword(Drive drive, string password)
        {
            ReturnBox r = new ReturnBox();

            if (string.IsNullOrEmpty(password))
            {
                r.MountStatus = MountStatus.BAD_PASSWORD;
                r.Error = "Empty password";
                return r;
            }
            try
            {
                using (var tunnel = WebSocketTunnel.Open(drive))
                using (SshClient client = new SshClient(PasswordLogin(drive, tunnel, password)))
                {
                    client.ConnectionInfo.Timeout = TimeSpan.FromSeconds(TIMEOUT);
                    client.Connect();
                    client.Disconnect();
                }
                r.MountStatus = MountStatus.OK;
            }
            catch (Exception ex)
            {
                r.Error = $"Failed to connect to {drive.CurrentUser}@{drive.Host}:{drive.CurrentPort}.\nError: {ex.Message}";
                if (ex is SshAuthenticationException)
                    r.MountStatus = MountStatus.BAD_PASSWORD;
                else if (ex is SocketException || ex is TunnelException)
                    r.MountStatus = MountStatus.BAD_HOST;
            }
            return r;
        }

        public ReturnBox TestSsh(Drive drive)
        {
            ReturnBox r = new ReturnBox();
            string appkey = string.IsNullOrEmpty(drive.AppKey) ? drive.DefaultAppKey : drive.AppKey;

            if (!File.Exists(appkey))
            {
                r.MountStatus = MountStatus.BAD_KEY;
                r.Error = $"Password is required to connect to {drive.CurrentUser}@{drive.Host}:{drive.CurrentPort}.\nSSH keys will be generated and used in future connections.";
                return r;
            }
            try
            {
                r.MountStatus = MountStatus.UNKNOWN;
                using (var pk = new PrivateKeyFile(appkey))
                {
                    var keyFiles = new[] { pk };
                    using (var tunnel = WebSocketTunnel.Open(drive))
                    using (SshClient client = new SshClient(HostOf(drive, tunnel), PortOf(drive, tunnel), drive.CurrentUser, keyFiles))
                    {
                        client.ConnectionInfo.Timeout = TimeSpan.FromSeconds(TIMEOUT);
                        client.Connect();
                        client.Disconnect();
                    }
                }
                r.MountStatus = MountStatus.OK;
                r.Success = true;
            }
            catch (TunnelException ex)
            {
                r.Error = ex.Message;
                r.MountStatus = MountStatus.BAD_HOST;
            }
            catch (Exception ex)
            {
                if (ex is SocketException ||
                    ex is SshConnectionException ||
                    ex is InvalidOperationException ||
                    ex.Message.Contains("milliseconds"))
                {
                    r.Error = $"Host does not respond. {Detail(ex)}";
                    r.MountStatus = MountStatus.BAD_HOST;
                }
                else
                {
                    ReturnBox r1;
                    using (var tunnel = WebSocketTunnel.Open(drive))
                    {
                        // through a tunnel, still look the server up by its own name in known_hosts
                        string alias = tunnel == null ? "" : "-oHostKeyAlias=" +
                            (drive.CurrentPort == 22 ? drive.Host : $"[{drive.Host}]:{drive.CurrentPort}") + " ";
                        string args = $"-i \"{appkey}\" -p {PortOf(drive, tunnel)} {alias}-oPasswordAuthentication=no -oStrictHostKeyChecking=accept-new -oBatchMode=yes -oConnectTimeout={TIMEOUT} {drive.CurrentUser}@{HostOf(drive, tunnel)} \"echo ok\"";
                        r1 = RunLocalProcess("ssh.exe", args, TIMEOUT);
                    }
                    var ok = r1.Output.Trim() == "ok";
                    if (ok)
                    {
                        r.MountStatus = MountStatus.OK;
                        r.Error = "";
                        r.Success = true;
                    }
                    else
                    {
                        r.MountStatus = MountStatus.BAD_KEY;
                        r.Error = r1.Error;
                    }
                }
            }
            return r;
        }

        public ReturnBox SetupSsh(Drive drive, string password)
        {
            ReturnBox r = new ReturnBox();
            try
            {
                string pubkey = "";
                if (File.Exists(drive.DefaultAppKey) && File.Exists(drive.DefaultAppPubKey))
                {
                    pubkey = File.ReadAllText(drive.DefaultAppPubKey);
                }
                else
                {
                    pubkey = GenerateKeys(drive);
                }

                using (var tunnel = WebSocketTunnel.Open(drive))
                using (SshClient client = new SshClient(PasswordLogin(drive, tunnel, password)))
                {
                    client.ConnectionInfo.Timeout = TimeSpan.FromSeconds(TIMEOUT);
                    client.Connect();
                    string cmd = "";
                    bool linux = !client.ConnectionInfo.ServerVersion.ToLower().Contains("windows");
                    if (linux)
                    {
                        // sanitize pubkey to prevent shell injection — only allow safe SSH key chars
                        string safePubkey = System.Text.RegularExpressions.Regex.Replace(pubkey.Trim(), @"[^A-Za-z0-9+/=@ .\-]", "");
                        cmd = $"exec sh -c \"cd; mkdir -p .ssh; chmod 700 .ssh; touch .ssh/authorized_keys; chmod 744 .ssh/authorized_keys; echo '{safePubkey}' >> .ssh/authorized_keys; chmod 644 .ssh/authorized_keys\"";
                    }
                    SshCommand command = client.CreateCommand(cmd);
                    command.CommandTimeout = TimeSpan.FromSeconds(TIMEOUT);
                    r.Output = command.Execute();
                    r.Error = command.Error;
                    r.ExitCode = command.ExitStatus ?? -1;
                }
            }
            catch (Exception ex)
            {
                r.Error = Detail(ex);
                return r;
            }

            r = TestSsh(drive);
            return r;
        }

        public string GenerateKeys(Drive drive)
        {
            string pubkey = "";
            try
            {
                string dotssh = Path.Combine(drive.UserProfile, ".ssh");
                if (!Directory.Exists(dotssh))
                    Directory.CreateDirectory(dotssh);
                // check the key we generate: checking AppKey made ssh-keygen prompt
                // to overwrite an existing default key
                if (!File.Exists(drive.DefaultAppKey))
                {
                    RunLocalProcess($@"""{appPath}\ssh-keygen.exe""", $@"-t rsa -b 4096 -m PEM -N """" -f ""{drive.DefaultAppKey}""");
                }
                if (File.Exists(drive.DefaultAppPubKey))
                {
                    pubkey = File.ReadAllText(drive.DefaultAppPubKey).Trim();
                }
                else
                {
                    ReturnBox r = RunLocalProcess($@"""{appPath}\ssh-keygen.exe""", $@"-y -f ""{drive.DefaultAppKey}""");
                    pubkey = r.Output;
                }
            }
            catch (Exception ex)
            {
                Logger.Log("Error generating keys: " + ex.Message);
            }
            return pubkey;
        }

        private ReturnBox RunLocalProcess(string cmd, string args, int timeout_secs = 30)
        {
            ReturnBox r = new ReturnBox();
            using (var process = new System.Diagnostics.Process())
            {
                process.StartInfo = new System.Diagnostics.ProcessStartInfo
                {
                    WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    // closed stdin: a prompt gets EOF; otherwise it waits on the hidden
                    // console forever and ReadToEnd below never returns
                    RedirectStandardInput = true,
                    UseShellExecute = false,
                    FileName = cmd,
                    Arguments = args
                };
                process.Start();
                process.StandardInput.Close();
                r.Output = process.StandardOutput.ReadToEnd();
                r.Error = process.StandardError.ReadToEnd();
                if (!process.WaitForExit(timeout_secs * 1000))
                {
                    try { process.Kill(); } catch { }
                    r.ExitCode = -1;
                    r.Error = "Process timed out";
                    r.Success = false;
                    return r;
                }
                r.ExitCode = process.ExitCode;
                r.Success = r.ExitCode == 0;
            }
            return r;
        }
    }
}
