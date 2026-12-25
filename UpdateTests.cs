using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

internal static class UpdateTests {
    static void Reject(Action action) {
        try { action(); } catch (InvalidDataException) { return; }
        throw new Exception("Invalid update accepted");
    }

    static int Main(string[] args) {
        if (args.Length != 0) return LauncherUpdates.Confirm(args) ? 0 : 1;
        try {
            string exe = typeof(UpdateTests).Assembly.Location;
            string staged = exe + ".part";
            if (File.Exists("latest.json")) {
                var latest = LauncherUpdates.ParseRelease(File.ReadAllText("latest.json"), new Version(1,0,0));
                LauncherUpdates.Download(latest, staged, new Progress<int>()).GetAwaiter().GetResult();
                using (var file = File.OpenRead(staged)) LauncherUpdates.Verify(file, latest);
                Console.WriteLine("PASS: verified GitHub release " + latest.Version);
                File.Delete(staged);
            }
            string id = Guid.NewGuid().ToString("N");
            File.Copy(exe, staged);
            string hash;
            using (var sha = SHA256.Create())
            using (var input = File.OpenRead(staged))
                hash = BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "").ToLowerInvariant();
            string json = new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(new {
                tag_name = "v" + Package.LauncherVersion, draft = false, prerelease = false,
                assets = new[] { new {
                    name = "Sonora-Launcher.exe", state = "uploaded", digest = "sha256:" + hash,
                    size = new FileInfo(staged).Length,
                    browser_download_url = "https://github.com/nofy541/Sonora/releases/download/v" + Package.LauncherVersion + "/Sonora-Launcher.exe"
                } }
            });
            var prior = new Version(1,0,0);
            Reject(() => LauncherUpdates.ParseRelease(json.Replace("github.com", "example.org"), prior));
            Reject(() => LauncherUpdates.ParseRelease(json.Replace("sha256:", ""), prior));
            Reject(() => LauncherUpdates.ParseRelease(json.Replace("false", "true"), prior));
            var release = LauncherUpdates.ParseRelease(json, prior);
            release.Size++;
            Reject(() => LauncherUpdates.Swap(exe, staged, id, release));
            release.Size--;
            release.Digest = new string('0',64);
            Reject(() => LauncherUpdates.Swap(exe, staged, id, release));
            release.Digest = hash;
            release.Version = new Version(1,0,1);
            try {
                LauncherUpdates.Swap(exe, staged, id, release);
                throw new Exception("Unexpected confirmation");
            } catch (IOException) {
                if (!File.Exists(exe) || !File.Exists(staged) || File.Exists(exe+"."+id+".bak")) throw;
            }
            release.Version = new Version(Package.LauncherVersion);
            LauncherUpdates.Swap(exe, staged, id, release);
            if (!File.Exists(exe) || File.Exists(staged) || !File.Exists(exe+"."+id+".bak")) throw new Exception("Swap failed");
            Console.WriteLine("PASS: metadata, digest, size, rollback, running image replacement and version handshake.");
            return 0;
        } catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
