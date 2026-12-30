// src/test/Service/TunnelTest.cs
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;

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
                relay.Refuse = 502;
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

                relay.Refuse = 0;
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
    }
}
