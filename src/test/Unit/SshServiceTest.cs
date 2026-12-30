// src/test/Unit/SshServiceTest.cs
using golddrive;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Diagnostics;
using System.IO;

namespace golddrive_test.Unit
{
    [TestClass]
    public class SshServiceTest
    {
        private string profile;
        private string oldProfile;

        [TestInitialize]
        public void Setup()
        {
            oldProfile = Environment.GetEnvironmentVariable("USERPROFILE");
            profile = Path.Combine(Path.GetTempPath(), "gdtest-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(profile, ".ssh"));
            // Drive.DefaultAppKey is built from %USERPROFILE%
            Environment.SetEnvironmentVariable("USERPROFILE", profile);
        }

        [TestCleanup]
        public void Cleanup()
        {
            Environment.SetEnvironmentVariable("USERPROFILE", oldProfile);
            try { Directory.Delete(profile, true); } catch { }
        }

        /// <summary>The vendored ssh-keygen.exe, found by walking up from the test output.</summary>
        internal static string SshToolsDir()
        {
            for (var d = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory); d != null; d = d.Parent)
            {
                string dir = Path.Combine(d.FullName, @"vendor\openssh\x64");
                if (File.Exists(Path.Combine(dir, "ssh-keygen.exe")))
                    return dir;
            }
            Assert.Inconclusive(@"vendor\openssh\x64\ssh-keygen.exe not found");
            return null;
        }

        private static void Keygen(string dir, string key)
        {
            var psi = new ProcessStartInfo(Path.Combine(dir, "ssh-keygen.exe"),
                $"-q -t rsa -b 2048 -m PEM -N \"\" -f \"{key}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
            };
            using (var p = Process.Start(psi))
            {
                p.StandardInput.Close();
                p.WaitForExit();
                Assert.AreEqual(0, p.ExitCode, "ssh-keygen failed");
            }
        }

        [TestMethod, Timeout(60000)]
        public void GenerateKeys_NoKey_CreatesPair()
        {
            string dir = SshToolsDir();
            var drive = new Drive();

            string pub = new SshService(dir).GenerateKeys(drive);

            StringAssert.StartsWith(pub, "ssh-rsa ");
            Assert.IsTrue(File.Exists(drive.DefaultAppKey));
            Assert.IsTrue(File.Exists(drive.DefaultAppPubKey));
        }

        [TestMethod, Timeout(60000)]
        public void GenerateKeys_PrivateKeyWithoutPub_KeepsKeyAndReturnsPub()
        {
            string dir = SshToolsDir();
            var drive = new Drive(); // no AppKey: the app's default key is used
            Keygen(dir, drive.DefaultAppKey);
            string expected = File.ReadAllText(drive.DefaultAppPubKey).Trim();
            File.Delete(drive.DefaultAppPubKey);
            byte[] before = File.ReadAllBytes(drive.DefaultAppKey);

            string pub = new SshService(dir).GenerateKeys(drive);

            CollectionAssert.AreEqual(before, File.ReadAllBytes(drive.DefaultAppKey),
                "existing private key must not be replaced");
            StringAssert.StartsWith(pub.Trim(), expected.Substring(0, expected.LastIndexOf(' ')));
        }
    }
}
