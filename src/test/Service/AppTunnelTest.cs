// src/test/Service/AppTunnelTest.cs
using golddrive;
using golddrive_test.Unit;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Renci.SshNet;
using System;
using System.IO;
using System.Linq;
using System.Net.Sockets;

namespace golddrive_test.Service
{
    /// <summary>The app's checks, key setup and mount for a drive with a Tunnel.</summary>
    [TestClass]
    public class AppTunnelTest
    {
        private static readonly string _host = Environment.GetEnvironmentVariable("GOLDDRIVE_HOST");
        private static readonly string _user = Environment.GetEnvironmentVariable("GOLDDRIVE_USER");
        private static readonly string _pass = Environment.GetEnvironmentVariable("GOLDDRIVE_PASS");

        // a name only the relay can reach: a direct connection would fail
        private static Drive NewDrive(string tunnel)
        {
            return new Drive { Letter = "U", Host = "node.invalid", User = _user ?? "u", Tunnel = tunnel };
        }

        [TestMethod]
        [DataRow(403, "termita does not allow node.invalid")]
        [DataRow(404, "There is no tunnel at ws://localhost")]
        [DataRow(502, "termita could not reach node.invalid")]
        [DataRow(503, "tunnel limit")]
        public void TestHost_TermitaRefuses_SaysWhy(int status, string reason)
        {
            using (var relay = new Relay { Refuse = status })
            {
                ReturnBox r = new SshService("").TestHost(NewDrive(relay.Url));
                Assert.AreEqual(MountStatus.BAD_HOST, r.MountStatus);
                StringAssert.Contains(r.Error, reason);
            }
        }

        [TestMethod]
        [DataRow("ws://localhost:1/tunnel", "Cannot reach termita at localhost")]
        [DataRow("https://localhost/tunnel", "Invalid tunnel URL")]
        [DataRow("termita", "Invalid tunnel URL")]
        public void TestHost_BadTunnel_SaysWhy(string url, string reason)
        {
            ReturnBox r = new SshService("").TestHost(NewDrive(url));
            Assert.AreEqual(MountStatus.BAD_HOST, r.MountStatus);
            StringAssert.Contains(r.Error, reason);
        }

        [TestMethod]
        public void NewUser_ThroughTunnel_InstallsKeyAndLogsIn()
        {
            RequireSsh();
            var ssh = new SshService(SshServiceTest.SshToolsDir());
            string oldProfile = Environment.GetEnvironmentVariable("USERPROFILE");
            string profile = Path.Combine(Path.GetTempPath(), "gdtest-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(profile);
            Environment.SetEnvironmentVariable("USERPROFILE", profile);
            try
            {
                using (var relay = new Relay { Server = _host })
                {
                    Drive drive = NewDrive(relay.Url);
                    Assert.AreEqual(MountStatus.OK, ssh.TestHost(drive).MountStatus);
                    Assert.AreEqual(MountStatus.BAD_KEY, ssh.TestSsh(drive).MountStatus);
                    Assert.AreEqual(MountStatus.BAD_PASSWORD, ssh.TestPassword(drive, _pass + "x").MountStatus);
                    ReturnBox r = ssh.TestPassword(drive, _pass);
                    Assert.AreEqual(MountStatus.OK, r.MountStatus, r.Error);

                    r = ssh.SetupSsh(drive, _pass);
                    Assert.AreEqual(MountStatus.OK, r.MountStatus, r.Error);
                    Assert.AreEqual("node.invalid", relay.Asked);

                    RemoveKey(File.ReadAllText(drive.DefaultAppPubKey).Split(' ')[1]);
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable("USERPROFILE", oldProfile);
                Directory.Delete(profile, true);
            }
        }

        [TestMethod]
        public void Connect_ThroughTunnel_MountsTheDrive()
        {
            RequireSsh();
            var mount = new MountService();
            string config = Path.Combine(mount.LocalAppData, "config.json");
            byte[] before = File.Exists(config) ? File.ReadAllBytes(config) : null;
            using (var relay = new Relay())
            {
                Drive drive = NewDrive(relay.Url);
                drive.Host = _host;     // golddrive.exe records it in the user's known_hosts
                try
                {
                    // what Settings > Save does
                    Directory.CreateDirectory(mount.LocalAppData);
                    Settings settings = mount.LoadSettings();
                    settings.AddDrive(drive);
                    mount.SaveSettings(settings);
                    mount.UpdateDrives(settings);
                    Drive shown = mount.GoldDrives.Single(d => d.Letter == "U");
                    Assert.AreEqual(relay.Url, shown.Tunnel, "the app lost the tunnel");

                    ReturnBox r = mount.Connect(shown, null);
                    Assert.AreEqual(DriveStatus.CONNECTED, r.DriveStatus, r.Error);
                    string file = $@"U:\tmp\gdapp{Guid.NewGuid():N}.bin";
                    long used = relay.Bytes;
                    File.WriteAllBytes(file, new byte[1024 * 1024]);
                    Assert.AreEqual(1024 * 1024, File.ReadAllBytes(file).Length);
                    File.Delete(file);
                    Assert.IsTrue(relay.Bytes - used > 2 * 1024 * 1024, $"only {relay.Bytes - used} bytes through the tunnel");
                    Assert.AreEqual(relay.Url, mount.LoadSettings().Drives["U:"].Tunnel);
                }
                finally
                {
                    mount.Unmount(drive);
                    if (before != null)
                        File.WriteAllBytes(config, before);
                    else
                        File.Delete(config);
                }
            }
        }

        private static void RemoveKey(string key)
        {
            using (var client = new SshClient(_host, _user, _pass))
            {
                client.Connect();
                client.RunCommand($"sed -i '\\#{key}#d' ~/.ssh/authorized_keys");
            }
        }

        private static void RequireSsh()
        {
            try
            {
                using (var tcp = new TcpClient())
                    if (!string.IsNullOrEmpty(_host) && tcp.ConnectAsync(_host, 22).Wait(3000))
                        return;
            }
            catch (AggregateException) { }
            Assert.Inconclusive("SSH server not available");
        }
    }
}
