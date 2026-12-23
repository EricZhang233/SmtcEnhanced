using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32;
using YamlException = YamlDotNet.Core.YamlException;
using YamlDotNet.Serialization;

internal static class Updates
{
    private const string Repo = "EricZhang233/SmtcEnhanced";
    private static readonly string ReminderPath = Path.Combine(Program.Cache, "update-reminder.yaml");
    private static readonly string Exe = Assembly.GetExecutingAssembly().Location;
    private static readonly string Root = Path.GetDirectoryName(Exe);
    private static readonly Version Current = new Version(AppVersion.Version);
    private static readonly HttpClient Client = new HttpClient { Timeout = TimeSpan.FromMinutes(3), MaxResponseContentBufferSize = 67108864 };

    static Updates() { Client.DefaultRequestHeaders.UserAgent.ParseAdd(Program.Name + "/" + AppVersion.Version); }

    private sealed class Release
    {
        public string tag_name { get; set; }
        public string name { get; set; }
        public bool draft { get; set; }
        public bool prerelease { get; set; }
        public Asset[] assets { get; set; }
    }

    private sealed class Asset
    {
        public string name { get; set; }
        public string browser_download_url { get; set; }
        public string digest { get; set; }
        public long size { get; set; }
    }

    private static bool Installed()
    {
        using (var app = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + Program.AppId))
            return String.Equals(app?.GetValue("InstallLocation") as string, Root, StringComparison.OrdinalIgnoreCase)
                && app.GetValue("Publisher") as string == "EricSoft";
    }

    internal static Timer Start()
    {
        try {
            if (!Installed()) return null;
            UpdateToast.Register();
            return new Timer(_ => Run("Check", null, null), null, TimeSpan.FromSeconds(10), TimeSpan.FromHours(1));
        } catch (Exception e) { Program.Log("Update registration: " + e); return null; }
    }

    internal static bool IsCommand(string value)
    {
        return new[] { "-help", "skill", "--check-update", "--update", "--toast-server",
            "--remind-later", "--ignore-version" }.Contains(value);
    }

    internal static int Command(string[] args, Action<string> output)
    {
        try {
            if (args[0] == "--toast-server")
                return Task.Run(() => UpdateToast.Listen()).GetAwaiter().GetResult();
            if (args[0] == "-help" || args[0] == "skill") { output(Text.T("Help")); return 0; }
            if (args[0] == "--remind-later" || args[0] == "--ignore-version")
                return args.Length == 2 ? Run(args[0] == "--remind-later" ? "Later" : "Ignore", args[1], null) : 2;
            if (args.Length != 1) return 2;
            return Run(args[0] == "--update" ? "Install" : "Query", null, output);
        } catch (Exception e) { Program.Log("Update command: " + e); return 1; }
    }

    internal static int Activate(string action)
    {
        if (action == "dismiss") return 0;
        var parts = action.Split(':');
        if (parts.Length != 2 || !new[] { "Install", "Later", "Ignore" }.Contains(parts[1])) return 2;
        return Run(parts[1], parts[0], null);
    }

    private static bool Newer(string version)
    {
        Version parsed;
        return Regex.IsMatch(version ?? "", @"\A[0-9]+\.[0-9]+\.[0-9]+\z")
            && Version.TryParse(version, out parsed) && parsed.ToString() == version && parsed > Current;
    }

    private static bool Suppressed(string version)
    {
        try {
            if (!File.Exists(ReminderPath)) return false;
            var state = new DeserializerBuilder().Build()
                .Deserialize<Dictionary<string, string>>(File.ReadAllText(ReminderPath));
            string savedVersion, ticks;
            long next;
            return state != null && state.TryGetValue("version", out savedVersion) && savedVersion == version &&
                state.TryGetValue("nextUtcTicks", out ticks) &&
                long.TryParse(ticks, NumberStyles.None, CultureInfo.InvariantCulture, out next) &&
                (next == long.MaxValue || (next <= DateTime.MaxValue.Ticks && next > DateTime.UtcNow.Ticks));
        } catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is YamlException) {
            Program.Log("Reminder cache read: " + e.Message);
            return false;
        }
    }

    private static void SaveReminder(string version, bool ignore)
    {
        Directory.CreateDirectory(Program.Cache);
        long next = ignore ? long.MaxValue : DateTime.UtcNow.AddDays(1).Ticks;
        string temp = ReminderPath + "." + Guid.NewGuid().ToString("N");
        try {
            var state = new Dictionary<string, string> {
                ["version"] = version,
                ["nextUtcTicks"] = next.ToString(CultureInfo.InvariantCulture)
            };
            File.WriteAllText(temp, new SerializerBuilder().Build().Serialize(state));
            if (File.Exists(ReminderPath)) File.Replace(temp, ReminderPath, null);
            else File.Move(temp, ReminderPath);
        } finally { File.Delete(temp); }
    }

    private static int Run(string action, string target, Action<string> output)
    {
        try {
            if (target != null && !Newer(target)) return 2;
            if (action != "Query" && !Installed()) return 2;
            using (var gate = new Mutex(false, @"Local\SmtcEnhanced.Update")) {
                try { if (!gate.WaitOne(action == "Check" ? 0 : 30000)) return 1; }
                catch (AbandonedMutexException) { }
                try {
                    if (action == "Ignore" || action == "Later") {
                        SaveReminder(target, action == "Ignore");
                        Program.Log(action + " v" + target);
                        return 0;
                    }
                    return CheckRelease(action, target, output);
                } finally { gate.ReleaseMutex(); }
            }
        } catch (Exception e) {
            Program.Log("Update " + action + ": " + e);
            if (target != null && action == "Install") {
                try { UpdateToast.Show(target, Text.T("Failed")); }
                catch (Exception failure) { Program.Log(failure.Message); }
            }
            return 1;
        }
    }

    private static int CheckRelease(string action, string target, Action<string> output)
    {
        var json = Client.GetStringAsync("https://api.github.com/repos/" + Repo + "/releases/latest").GetAwaiter().GetResult();
        var release = new JavaScriptSerializer().Deserialize<Release>(json);
        if (release.draft || release.prerelease || release.tag_name == null || !release.tag_name.StartsWith("v", StringComparison.Ordinal))
            throw new InvalidDataException();
        var version = release.tag_name.Substring(1);
        string title = String.IsNullOrWhiteSpace(release.name) ? release.tag_name : release.name.Trim();
        if (output != null) output(release.tag_name + "\t" + title);
        if (action == "Query" || !Newer(version)) return 0;
        string assetName = Program.Name + "_Setup_" + version + ".exe";
        var asset = release.assets.Single(a => a.name == assetName);
        if (asset.browser_download_url != "https://github.com/" + Repo + "/releases/download/v" + version + "/" + assetName
            || asset.size <= 0 || asset.size > Client.MaxResponseContentBufferSize
            || !Regex.IsMatch(asset.digest ?? "", @"\Asha256:[a-fA-F0-9]{64}\z")) throw new InvalidDataException();
        if (action == "Install" && (target == null || target == version)) {
            Install(asset, version);
            return 0;
        }
        if (Suppressed(version)) return 0;
        UpdateToast.Show(version, title);
        SaveReminder(version, false);
        return 0;
    }

    private static void Install(Asset asset, string version)
    {
        byte[] bytes = Client.GetByteArrayAsync(asset.browser_download_url).GetAwaiter().GetResult();
        if (bytes.LongLength != asset.size) throw new InvalidDataException();
        string directory = Path.Combine(Program.Cache, "updates", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, asset.name);
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) file.Write(bytes, 0, bytes.Length);
        try {
            using (var file = File.OpenRead(path))
            using (var hash = SHA256.Create()) {
                string digest = BitConverter.ToString(hash.ComputeHash(file)).Replace("-", "");
                if (!String.Equals("sha256:" + digest, asset.digest, StringComparison.OrdinalIgnoreCase) || !Installed())
                    throw new InvalidDataException();
                var metadata = FileVersionInfo.GetVersionInfo(path);
                if (metadata.ProductName != Program.Name || metadata.CompanyName != "EricSoft" ||
                    metadata.ProductVersion != version || metadata.FileDescription != Program.Name + " Setup")
                    throw new InvalidDataException();
                var start = new ProcessStartInfo(path, "--quiet --update --in-use close --restart-after-install --directory \"" +
                    Root + "\" --sha256 " + digest) { UseShellExecute = false, WorkingDirectory = directory };
                Program.Log("Starting verified update " + asset.name);
                using (Process.Start(start)) { }
            }
        } catch {
            File.Delete(path);
            throw;
        }
    }
}
