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
    private static readonly string FailurePath = Path.Combine(Program.Cache, "update-failure.yaml");
    internal const string ResultEvent = @"Local\" + Program.AppId + ".UpdateResult";
    private static readonly string Exe = Assembly.GetExecutingAssembly().Location;
    private static readonly string Root = Path.GetDirectoryName(Exe);
    private static readonly string Staging = Path.Combine(Program.Cache, "updates");
    private const string Worker = "SmtcEnhanced.Update.exe";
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

    private static string RegisteredRoot()
    {
        using (var app = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + Program.AppId)) {
            string path = app?.GetValue("InstallLocation") as string;
            if (String.IsNullOrEmpty(path) || !Path.IsPathRooted(path) || app.GetValue("Publisher") as string != "EricSoft")
                return null;
            return File.Exists(Path.Combine(path, Program.Name + ".exe")) ? Path.GetFullPath(path) : null;
        }
    }

    private static bool Installed() => String.Equals(RegisteredRoot(), Root, StringComparison.OrdinalIgnoreCase);

    internal static Timer Start()
    {
        try {
            if (!Installed()) return null;
            UpdateToast.Register();
            ShowPendingFailure();
            return new Timer(_ => Run("Check", null, null), null, TimeSpan.FromSeconds(10), TimeSpan.FromHours(1));
        } catch (Exception e) { Program.Log("Update registration: " + e); return null; }
    }

    internal static bool IsCommand(string value)
    {
        return new[] { "-help", "skill", "--check-update", "--update", "--toast-server", "--update-worker",
            "--remind-later", "--ignore-version" }.Contains(value);
    }

    internal static int Command(string[] args, Action<string> output)
    {
        try {
            if (args[0] == "--update-worker") {
                if (args.Length != 2 || !IsStage(Root) || Path.GetFileName(Exe) != Worker) return 2;
                return Run("Apply", args[1], null);
            }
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
        if (action == "Retry") return Run("Install", null, null);
        var parts = action.Split(':');
        if (parts.Length == 2 && parts[1] == "Retry") return Run("Install", parts[0], null);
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
        long next = ignore ? long.MaxValue : DateTime.UtcNow.AddDays(1).Ticks;
        SaveCache(ReminderPath, new Dictionary<string, string> {
            ["version"] = version,
            ["nextUtcTicks"] = next.ToString(CultureInfo.InvariantCulture)
        });
    }

    private static void SaveCache(string path, Dictionary<string, string> state)
    {
        Directory.CreateDirectory(Program.Cache);
        string temp = path + "." + Guid.NewGuid().ToString("N");
        try {
            File.WriteAllText(temp, new SerializerBuilder().Build().Serialize(state));
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        } finally { File.Delete(temp); }
    }

    private static int Run(string action, string target, Action<string> output)
    {
        try {
            if (target != null && !Newer(target)) return 2;
            if (action != "Apply" && action != "Query" && !Installed()) return 2;
            using (var gate = new Mutex(false, @"Local\SmtcEnhanced.Update")) {
                try {
                    if (!gate.WaitOne(action == "Check" ? 0 : 30000)) {
                        if (action == "Apply") throw new TimeoutException();
                        return 1;
                    }
                }
                catch (AbandonedMutexException) { }
                try {
                    if (action == "Apply") {
                        string root = RegisteredRoot();
                        if (root == null || target == null) return 2;
                        var current = FileVersionInfo.GetVersionInfo(Path.Combine(root, Program.Name + ".exe"));
                        if (current.ProductVersion != AppVersion.Version) {
                            Program.Log("Skipping stale update worker.");
                            return 0;
                        }
                    }
                    if (action == "Ignore" || action == "Later") {
                        SaveReminder(target, action == "Ignore");
                        Program.Log(action + " v" + target);
                        return 0;
                    }
                    if (action == "Check") CleanStaging();
                    return CheckRelease(action, target, output);
                } finally { gate.ReleaseMutex(); }
            }
        } catch (Exception e) {
            Program.Log("Update " + action + ": " + e);
            if (action == "Apply" || action == "Install") ReportFailure(target, e);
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
        if ((action == "Install" || action == "Apply") && (target == null || target == version)) {
            if (action == "Apply") Install(asset, version);
            else StartWorker(version);
            return 0;
        }
        if (action == "Apply") throw new InvalidDataException("Release changed during update");
        if (Suppressed(version)) return 0;
        UpdateToast.Show(version, title);
        SaveReminder(version, false);
        return 0;
    }

    private static void ReportFailure(string version, Exception error)
    {
        try {
            var result = new Dictionary<string, string> { ["version"] = version ?? "" };
            if (error is SetupException setup) result["exitCode"] = setup.Code.ToString(CultureInfo.InvariantCulture);
            SaveCache(FailurePath, result);
        } catch (Exception failure) { Program.Log("Update failure cache: " + failure.Message); }
        try {
            EventWaitHandle running;
            if (EventWaitHandle.TryOpenExisting(ResultEvent, out running)) {
                using (running) running.Set();
                return;
            }
            string root = RegisteredRoot();
            if (root == null) {
                Program.Log("Cannot restart after update failure: no registered installation");
                return;
            }
            var start = new ProcessStartInfo(Path.Combine(root, Program.Name + ".exe"), Options.NoDialogsArgument) {
                UseShellExecute = false, WorkingDirectory = root
            };
            using (Process.Start(start) ?? throw new IOException()) { }
        } catch (Exception failure) { Program.Log("Update failure handoff: " + failure.Message); }
    }

    internal static void ShowPendingFailure()
    {
        try {
            if (!Installed() || !File.Exists(FailurePath)) return;
            var state = new DeserializerBuilder().Build().Deserialize<Dictionary<string, string>>(File.ReadAllText(FailurePath));
            string version, code;
            int exitCode;
            if (state != null && state.TryGetValue("version", out version) && (String.IsNullOrEmpty(version) || Newer(version))) {
                string detail = state.TryGetValue("exitCode", out code) && int.TryParse(code, out exitCode)
                    ? Text.F("SetupFailed", exitCode) : Text.T("Failed");
                UpdateToast.ShowFailure(String.IsNullOrEmpty(version) ? null : version, detail);
                if (!String.IsNullOrEmpty(version) && !Suppressed(version)) SaveReminder(version, false);
            }
            File.Delete(FailurePath);
        } catch (Exception failure) { Program.Log("Update failure notification: " + failure.Message); }
    }

    private static void StartWorker(string version)
    {
        string directory = Path.Combine(Staging, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        if (!IsStage(directory)) throw new InvalidDataException();
        string worker = Path.Combine(directory, Worker);
        try {
            File.Copy(Exe, worker);
            using (Process.Start(new ProcessStartInfo(worker, "--update-worker " + version) {
                UseShellExecute = false, WorkingDirectory = directory
            }) ?? throw new IOException()) { }
        } catch {
            CleanStage(directory);
            throw;
        }
    }

    private static bool IsStage(string directory)
    {
        Guid id;
        return String.Equals(Path.GetDirectoryName(directory), Staging, StringComparison.OrdinalIgnoreCase)
            && Guid.TryParseExact(Path.GetFileName(directory), "N", out id)
            && (File.GetAttributes(Staging) & FileAttributes.ReparsePoint) == 0
            && (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0;
    }

    private static void CleanStaging()
    {
        try {
            if (!Directory.Exists(Staging)) return;
            foreach (string directory in Directory.EnumerateDirectories(Staging))
                if (Directory.GetLastWriteTimeUtc(directory) < DateTime.UtcNow.AddMinutes(-1)) CleanStage(directory);
        } catch (Exception e) { Program.Log("Update cache scan: " + e.Message); }
    }

    private static void CleanStage(string directory)
    {
        try {
            if (!IsStage(directory)) return;
            foreach (string path in Directory.EnumerateFiles(directory)) {
                string name = Path.GetFileName(path);
                if (name == Worker || Regex.IsMatch(name, @"\ASmtcEnhanced_Setup_[0-9]+\.[0-9]+\.[0-9]+\.exe\z"))
                    File.Delete(path);
            }
            if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
        } catch (Exception e) { Program.Log("Update cleanup: " + e.Message); }
    }

    private sealed class SetupException : Exception
    {
        internal readonly int Code;
        internal SetupException(int code) : base("Setup exit code " + code) { Code = code; }
    }

    private static void Install(Asset asset, string version)
    {
        byte[] bytes = Client.GetByteArrayAsync(asset.browser_download_url).GetAwaiter().GetResult();
        if (bytes.LongLength != asset.size) throw new InvalidDataException();
        string path = Path.Combine(Root, asset.name);
        bool created = false;
        try {
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                created = true;
                file.Write(bytes, 0, bytes.Length);
            }
            using (var file = File.OpenRead(path))
            using (var hash = SHA256.Create()) {
                string digest = BitConverter.ToString(hash.ComputeHash(file)).Replace("-", "");
                string installRoot = RegisteredRoot();
                if (!String.Equals("sha256:" + digest, asset.digest, StringComparison.OrdinalIgnoreCase) || installRoot == null)
                    throw new InvalidDataException();
                var metadata = FileVersionInfo.GetVersionInfo(path);
                if (metadata.ProductName != Program.Name || metadata.CompanyName != "EricSoft" ||
                    metadata.ProductVersion != version || metadata.FileDescription != Program.Name + " Setup")
                    throw new InvalidDataException();
                var start = new ProcessStartInfo(path, "--quiet --update --in-use close --restart-after-install --directory \"" +
                    installRoot + "\" --sha256 " + digest) { UseShellExecute = false, WorkingDirectory = Root };
                Program.Log("Starting verified update " + asset.name);
                using (var setup = Process.Start(start) ?? throw new IOException()) {
                    setup.WaitForExit();
                    Program.Log("Setup exit code " + setup.ExitCode);
                    if (setup.ExitCode != 0) throw new SetupException(setup.ExitCode);
                }
            }
        } finally {
            try { if (created) File.Delete(path); }
            catch (Exception e) { Program.Log("Setup cleanup: " + e.Message); }
        }
    }
}
