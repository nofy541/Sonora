using System;
using System.Diagnostics;
using System.Threading;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Authentication;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32;

internal static class LauncherUpdates {
    const string Repository = "nofy541/Sonora";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string PreferencesKey = @"Software\Sonora\Launcher";
    const string RunName = "SonoraLauncher";
    internal const string StartupArgument = "--check-updates";

    internal static bool StartsWithWindows {
        get {
            using (var prefs = Registry.CurrentUser.OpenSubKey(PreferencesKey))
                return prefs == null || (int)prefs.GetValue("CheckAtLogon", 1) != 0;
        }
    }

    internal static void ConfigureStartup(bool enabled, string executable) {
        using (var run = Registry.CurrentUser.CreateSubKey(RunKey)) {
            if (enabled) run.SetValue(RunName, "\"" + executable + "\" " + StartupArgument);
            else run.DeleteValue(RunName, false);
        }
        using (var prefs = Registry.CurrentUser.CreateSubKey(PreferencesKey))
            prefs.SetValue("CheckAtLogon", enabled ? 1 : 0, RegistryValueKind.DWord);
    }

    internal static async Task<Release> CheckAsync() {
        // The standalone .NET Framework launcher otherwise defaults to legacy TLS.
        using (var client = new HttpClient(new HttpClientHandler { SslProtocols = SslProtocols.Tls12 }) {
            Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 1024 * 1024
        }) {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("SonoraLauncher/" + Package.LauncherVersion);
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            using (var response = await client.GetAsync("https://api.github.com/repos/" + Repository + "/releases/latest").ConfigureAwait(false)) {
                response.EnsureSuccessStatusCode();
                string json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                return ParseRelease(json, new Version(Package.LauncherVersion));
            }
        }
    }

    internal sealed class Release {
        internal Version Version;
        internal string Digest;
        internal int Size;
        internal string Notes;
        internal string Url {
            get { return "https://github.com/" + Repository + "/releases/download/v" + Version + "/Sonora-Launcher.exe"; }
        }
    }

    static string NotesPath(Version version) {
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Sonora", "Releases", version.ToString(3) + ".txt");
    }

    internal static string InstalledNotes() {
        try {
            var path = NotesPath(new Version(Package.LauncherVersion));
            if (File.Exists(path) && new FileInfo(path).Length <= 1024 * 1024) return File.ReadAllText(path);
        } catch (IOException) {} catch (UnauthorizedAccessException) {}
        return null;
    }

    internal static Release ParseRelease(string json, Version installed) {
        var version = ParseUpdate(json, installed);
        var root = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
        object body;
        string notes = root.TryGetValue("body", out body) ? body as string : null;
        if (!String.IsNullOrWhiteSpace(notes) && (version != null || Equals(root["tag_name"], "v" + installed))) {
            try {
                string path = NotesPath(version ?? installed);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, notes.Trim());
            } catch (IOException) {} catch (UnauthorizedAccessException) {}
        }
        if (version == null) return null;
        object assets;
        if (root.TryGetValue("assets", out assets) && assets is System.Collections.ArrayList) {
            foreach (var item in (System.Collections.ArrayList)assets) {
                var asset = item as Dictionary<string, object>;
                object name, digest, size, state, url;
                var release = new Release { Version = version, Notes = notes };
                if (asset == null || !asset.TryGetValue("name", out name) || !Equals(name, "Sonora-Launcher.exe") ||
                    !asset.TryGetValue("state", out state) || !Equals(state, "uploaded") ||
                    !asset.TryGetValue("browser_download_url", out url) || !Equals(url, release.Url) ||
                    !asset.TryGetValue("size", out size) || !(size is int) || (int)size <= 0 || (int)size > 512*1024*1024 ||
                    !asset.TryGetValue("digest", out digest) || !Regex.IsMatch(digest as string ?? "", @"\Asha256:[a-f0-9]{64}\z")) continue;
                release.Size = (int)size;
                release.Digest = ((string)digest).Substring(7);
                return release;
            }
        }
        throw new InvalidDataException("У релиза нет проверяемого файла Sonora-Launcher.exe.");
    }

    internal static async Task Download(Release release, string path, IProgress<int> progress) {
        using (var client = new HttpClient(new HttpClientHandler { SslProtocols = SslProtocols.Tls12 }))
        using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10))) {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("SonoraLauncher/" + Package.LauncherVersion);
            using (var response = await client.GetAsync(release.Url, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false)) {
                response.EnsureSuccessStatusCode();
                var uri = response.RequestMessage.RequestUri;
                if (uri.Scheme != "https" || (uri.Host != "github.com" && uri.Host != "release-assets.githubusercontent.com" && uri.Host != "objects.githubusercontent.com"))
                    throw new InvalidDataException("Неожиданный адрес загрузки.");
                using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (timeout.Token.Register(input.Dispose))
                using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true)) {
                    var buffer = new byte[81920];
                    int count, total = 0, last = -1;
                    while ((count = await input.ReadAsync(buffer, 0, buffer.Length, timeout.Token).ConfigureAwait(false)) > 0) {
                        total += count;
                        if (total > release.Size) throw new InvalidDataException("Размер файла превышает ожидаемый.");
                        await output.WriteAsync(buffer, 0, count, timeout.Token).ConfigureAwait(false);
                        int percent = (int)(100L * total / release.Size);
                        if (percent != last) progress.Report(last = percent);
                    }
                }
            }
        }
    }

    internal static void Verify(FileStream file, Release release) {
        using (var sha = System.Security.Cryptography.SHA256.Create()) {
            if (file.Length != release.Size || BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "").ToLowerInvariant() != release.Digest)
                throw new InvalidDataException("Файл обновления не прошёл проверку SHA-256.");
        }
    }

    internal static async Task Install(Release release, IProgress<int> progress) {
        string exe = typeof(LauncherUpdates).Assembly.Location;
        string id = Guid.NewGuid().ToString("N");
        string staged = exe + "." + id + ".part";
        try {
            await Download(release, staged, progress).ConfigureAwait(false);
            Swap(exe, staged, id, release);
        } finally {
            try { File.Delete(staged); } catch (IOException) {} catch (UnauthorizedAccessException) {}
        }
    }

    // Keep the installed image available until the replacement confirms its version.
    internal static void Swap(string exe, string staged, string id, Release release) {
        string backup = exe + "." + id + ".bak";
        using (var ready = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\SonoraReady-" + id)) {
            using (var source = File.OpenRead(staged)) Verify(source, release);
            File.Move(exe, backup);
            bool moved = false;
            try {
                File.Move(staged, exe);
                moved = true;
                using (var image = File.OpenRead(exe)) {
                    Verify(image, release);
                    using (var child = Process.Start(new ProcessStartInfo(exe, "--updated " + id + " " + release.Version) {
                        WorkingDirectory = Path.GetDirectoryName(exe), UseShellExecute = false
                    })) {
                        for (int i = 0; i < 150; i++) {
                            if (ready.WaitOne(100)) return;
                            if (child.HasExited) break;
                        }
                        throw new IOException("Новый лаунчер не подтвердил запуск.");
                    }
                }
            } catch {
                if (moved) File.Move(exe, staged);
                File.Move(backup, exe);
                throw;
            }
        }
    }

    internal static bool Confirm(string[] args) {
        Guid id;
        if (args.Length != 3 || !Guid.TryParseExact(args[1], "N", out id) || args[2] != Package.LauncherVersion) return false;
        EventWaitHandle ready;
        if (!EventWaitHandle.TryOpenExisting(@"Local\SonoraReady-" + id.ToString("N"), out ready)) return false;
        using (ready) return ready.Set();
    }

    internal static void CleanBackup(string id) {
        string file = typeof(LauncherUpdates).Assembly.Location + "." + id + ".bak";
        for (int i = 0; i < 20; i++) {
            try { File.Delete(file); return; }
            catch (IOException) { Thread.Sleep(150); }
            catch (UnauthorizedAccessException) { return; }
        }
    }

    internal static Version ParseUpdate(string json, Version installed) {
        var release = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
        object tag, draft, prerelease;
        Version latest;
        if (release == null || !release.TryGetValue("tag_name", out tag) || !(tag is string) ||
            !release.TryGetValue("draft", out draft) || !Equals(draft, false) ||
            !release.TryGetValue("prerelease", out prerelease) || !Equals(prerelease, false) ||
            !Regex.IsMatch((string)tag, @"\Av(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z") ||
            !Version.TryParse(((string)tag).Substring(1), out latest)) {
            throw new InvalidDataException("GitHub вернул неподдерживаемый формат релиза.");
        }
        return latest > installed ? latest : null;
    }

    internal static void SelfTest() {
        const string payload = "{{\"tag_name\":\"v{0}\",\"draft\":false,\"prerelease\":false}}";
        var current = new Version(1, 1, 0);
        if (ParseUpdate(String.Format(payload, "1.2.0"), current) != new Version(1, 2, 0) ||
            ParseUpdate(String.Format(payload, "1.1.0"), current) != null ||
            ParseUpdate(String.Format(payload, "1.0.9"), current) != null)
            throw new Exception("Release version comparison failed.");
        try {
            ParseUpdate(String.Format(payload, "1.2.0-preview"), current);
        } catch (InvalidDataException) { return; }
        throw new Exception("Invalid release tag was accepted.");
    }
}
