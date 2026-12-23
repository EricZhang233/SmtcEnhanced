// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;
using Playhead.Managers;
using Windows.Media;
using Windows.Storage.Streams;

[assembly: AssemblyTitle(Program.AppId)]
[assembly: AssemblyProduct(Program.AppId)]
[assembly: AssemblyDescription(Program.AppId)]
[assembly: AssemblyCopyright("EricSoft")]
[assembly: AssemblyCompany("EricSoft")]
[assembly: AssemblyVersion(AppVersion.Version + ".0")]
[assembly: AssemblyFileVersion(AppVersion.Version + ".0")]
[assembly: AssemblyInformationalVersion(AppVersion.Version)]

[ComImport, Guid("DDB0472D-C911-4A1F-86D9-DC3D71A95F5A"), InterfaceType(ComInterfaceType.InterfaceIsIInspectable)]
internal interface ISmtcForWindow
{
    [return: MarshalAs(UnmanagedType.IInspectable)]
    object GetForWindow(IntPtr window, ref Guid iid);
}

internal static class Program
{
    internal const string Name = "SmtcEnhanced";
    internal const string AppId = Name;
    internal const string DisplayName = Name;
    private const string MutexName = @"Local\" + AppId;
    private const string StopName = MutexName + ".Stop";
    private const string StartupMutexName = MutexName + ".Startup";
    private const string AndroidControlEnabled = MutexName + ".Control.Android.14";
    private const string AirPlayControlEnabled = MutexName + ".Control.AirPlay.14";
    private const string OpenActivityName = MutexName + ".OpenActivity";
    internal const string BridgeMode = "Android";
    internal static readonly string Cache = Path.Combine(Path.GetTempPath(), "EricSoft", Name);
    private static readonly object LogLock = new object();
    internal static Options Settings;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string id);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int kind);

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(uint processId);

    [STAThread]
    private static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs request) {
            string name = new AssemblyName(request.Name).Name;
            return name == "Playhead" || name == "YamlDotNet" ? Assembly.Load(ResourceBytes(name + ".dll")) : null;
        };
        if (args.Length > 0 && Updates.IsCommand(args[0]))
            return Updates.Command(args, WriteSettingValue);
        try {
            if (args.Any(arg => arg.StartsWith("--setting", StringComparison.Ordinal))) {
                Settings = new Options { Verbose = args.Contains(Options.VerboseArgument) };
                ApplySetting(args);
                return 0;
            }
            if (args.Contains("--runargs-stop")) {
                try { using (var running = EventWaitHandle.OpenExisting(StopName)) running.Set(); }
                catch (WaitHandleCannotBeOpenedException) { return 1; }
                return 0;
            }
            if (args.Length == 1 && args[0] == "--open-activity")
                return RequestActivity() ? 0 : 1;

            Settings = Options.Parse(args);

            bool created;
            using (var singleton = new Mutex(true, MutexName, out created)) {
                if (!created) {
                    if (args.Length == 0) RequestActivity();
                    return 0;
                }
                try { UpdateStartup(StartupAction.Repair); }
                catch (Exception error) { Log("Startup shortcut: " + error.Message); }
                using (var stop = new EventWaitHandle(false, EventResetMode.ManualReset, StopName)) {
                    return Run(stop);
                }
            }
        } catch (Exception error) {
            Log(error.ToString());
            if (!args.Contains(Options.NoDialogsArgument))
                MessageBox.Show(error.Message, Name, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    private static bool RequestActivity()
    {
        EventWaitHandle request;
        if (!EventWaitHandle.TryOpenExisting(OpenActivityName, out request)) return false;
        using (request) return request.Set();
    }

    private static void ApplySetting(string[] args)
    {
        string[] commands = Enumerable.ToArray(args.Where(arg => arg != Options.VerboseArgument && arg != Options.NoDialogsArgument));
        if (commands.Length != 1)
            throw new ArgumentException("Specify one settings command per invocation.");

        string command = commands[0];
        int separator = command.IndexOf('=');
        string name = separator < 0 ? command : command.Substring(0, separator);
        string value = separator < 0 ? "" : command.Substring(separator + 1);
        switch (name) {
            case "--setting-startup":
                if (value.Length == 0) {
                    WriteSettingValue(UpdateStartup(StartupAction.Query) ? "enable" : "disable");
                    return;
                }
                if (value != "enable" && value != "disable")
                    throw new ArgumentException(name + " expects enable or disable.");
                UpdateStartup(value == "enable" ? StartupAction.Register : StartupAction.Unregister);
                break;
            case RetrySettings.SettingArgument:
                if (value.Length == 0) {
                    WriteSettingValue(RetrySettings.LoadSeconds().ToString(CultureInfo.InvariantCulture));
                    return;
                }
                RetrySettings.Save(value);
                break;
            default:
                throw new ArgumentException("Unknown settings command: " + name);
        }
        Log("Applied " + name + ".");
    }

    private static void WriteSettingValue(string value)
    {
        const int standardOutput = -11;
        const uint attachParentProcess = UInt32.MaxValue;
        IntPtr output = GetStdHandle(standardOutput);
        if (output == IntPtr.Zero || output == new IntPtr(-1)) AttachConsole(attachParentProcess);
        Console.WriteLine(value);
    }

    private static bool UpdateStartup(StartupAction action)
    {
        using (var mutex = new Mutex(false, StartupMutexName)) {
            try { mutex.WaitOne(); }
            catch (AbandonedMutexException) { }
            try { return LoginStartup.Update(action, typeof(Program).Assembly.Location); }
            finally { mutex.ReleaseMutex(); }
        }
    }

    private sealed class DispatcherWindow : Form
    {
        internal Action RequestStop;

        protected override void WndProc(ref Message message)
        {
            const int close = 0x0010; // WM_CLOSE
            if (message.Msg == close) {
                RequestStop?.Invoke();
                return;
            }
            base.WndProc(ref message);
        }
    }

    private static async Task ListenForInstallerStop(EventWaitHandle stop, CancellationToken cancellation)
    {
        try {
            var security = new PipeSecurity();
            using (var user = WindowsIdentity.GetCurrent())
                security.AddAccessRule(new PipeAccessRule(user.User, PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                PipeAccessRights.FullControl, AccessControlType.Allow));
            using (var listener = new NamedPipeServerStream(Name + ".InstallerStop." + Process.GetCurrentProcess().Id,
                PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 256, 0, security))
            using (cancellation.Register(listener.Dispose)) {
                var command = new byte[4];
                while (!cancellation.IsCancellationRequested) {
                    await listener.WaitForConnectionAsync().ConfigureAwait(false);
                    try {
                        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation)) {
                            deadline.CancelAfter(1000);
                            int received = 0;
                            while (received < command.Length) {
                                int read = await listener.ReadAsync(command, received, command.Length - received,
                                    deadline.Token).ConfigureAwait(false);
                                if (read == 0) break;
                                received += read;
                            }
                            if (received == command.Length && Encoding.ASCII.GetString(command) == "EXIT") {
                                UpdateToast.Cleanup();
                                stop.Set();
                                return;
                            }
                        }
                    } catch (IOException) when (!cancellation.IsCancellationRequested) {
                    } catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) {
                    } finally {
                        if (!cancellation.IsCancellationRequested) listener.Disconnect();
                    }
                }
            }
        } catch (Exception error) {
            if (!cancellation.IsCancellationRequested) Log("Installer shutdown: " + error.Message);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(EventWaitHandle stop)
    {
        Log("Starting " + Name + ".");
        byte[] helper = ResourceBytes("WsaAndroidMedia.dex");
        Marshal.ThrowExceptionForHR(SetCurrentProcessExplicitAppUserModelID(AppId));
        try { ShellIdentity.Register(); } catch (Exception error) { Log("Shell identity: " + error.Message); }
        using (var context = new ApplicationContext())
        using (var window = new DispatcherWindow { RequestStop = () => stop.Set() }) {
            window.Text = Name;
            window.ShowInTaskbar = false;
            var dispatcher = window.Handle;
            using (var openActivity = new EventWaitHandle(false, EventResetMode.AutoReset, OpenActivityName))
            using (var androidRelay = new EventWaitHandle(false, EventResetMode.ManualReset, AndroidControlEnabled))
            using (var airPlayRelay = new EventWaitHandle(false, EventResetMode.ManualReset, AirPlayControlEnabled))
            using (var quickSettings = new QuickSettingsIntegration())
            using (var pipe = new AndroidPipe(helper, stop, androidRelay))
            using (var installerStop = new CancellationTokenSource())
            using (var updateResult = new EventWaitHandle(false, EventResetMode.AutoReset, Updates.ResultEvent))
            using (var updates = Updates.Start())
            using (var publisher = new Publisher(window, pipe, androidRelay)) {
                foreach (var relay in new[] { androidRelay, airPlayRelay }) {
                    if (Settings.NoControl) relay.Reset(); else relay.Set();
                }
                var stopHandle = ThreadPool.RegisterWaitForSingleObject(stop,
                    delegate { publisher.Post(context.ExitThread); }, null, Timeout.Infinite, true);
                var activityHandle = ThreadPool.RegisterWaitForSingleObject(openActivity,
                    delegate { publisher.Post(publisher.OpenActivity); }, null, Timeout.Infinite, false);
                var resultHandle = ThreadPool.RegisterWaitForSingleObject(updateResult,
                    delegate { publisher.Post(Updates.ShowPendingFailure); }, null, Timeout.Infinite, false);
                Thread airPlay = null;
                var shutdown = ListenForInstallerStop(stop, installerStop.Token);
                try {
                    quickSettings.Start();
                    if (!Settings.NoAndroid) pipe.Start();
                    if (!Settings.NoAirPlay) {
                        airPlay = new Thread(() => AirPlayBackend.Run(stop, airPlayRelay)) {
                            Name = "AirPlay bridge", IsBackground = true
                        };
                        airPlay.Start();
                    }
                    Application.Run(context);
                } finally {
                    installerStop.Cancel();
                    stop.Set();
                    if (airPlay != null) airPlay.Join();
                    shutdown.GetAwaiter().GetResult();
                    activityHandle.Unregister(null);
                    resultHandle.Unregister(null);
                    stopHandle.Unregister(null);
                }
            }
        }
        Log("Stopped.");
        return 0;
    }

    internal static byte[] ReadResource(string name)
    {
        using (var source = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
        using (var memory = new MemoryStream()) {
            if (source == null) throw new InvalidOperationException("Missing embedded file " + name);
            source.CopyTo(memory);
            return memory.ToArray();
        }
    }

    [DllImport("cabinet.dll", SetLastError = true)]
    private static extern bool CreateDecompressor(uint algorithm, IntPtr allocation, out IntPtr handle);

    [DllImport("cabinet.dll", SetLastError = true)]
    private static extern bool Decompress(IntPtr handle, byte[] input, UIntPtr inputSize,
        byte[] output, UIntPtr outputCapacity, out UIntPtr outputSize);

    [DllImport("cabinet.dll")]
    private static extern bool CloseDecompressor(IntPtr handle);

    internal static byte[] ResourceBytes(string name)
    {
        byte[] packed = ReadResource(name + ".lzms");
        if (packed.Length < 5) throw new InvalidDataException("Invalid embedded resource " + name);
        int length = BitConverter.ToInt32(packed, 0);
        if (length < 1 || length > 32 * 1024 * 1024) throw new InvalidDataException("Invalid resource size.");
        byte[] payload = new byte[packed.Length - 4];
        System.Buffer.BlockCopy(packed, 4, payload, 0, payload.Length);
        byte[] output = new byte[length];
        IntPtr decoder;
        if (!CreateDecompressor(5, IntPtr.Zero, out decoder))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        try {
            UIntPtr written;
            if (!Decompress(decoder, payload, new UIntPtr((uint)payload.Length),
                output, new UIntPtr((uint)length), out written))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            if (written.ToUInt32() != (uint)length) throw new InvalidDataException("Invalid decoded resource size.");
            return output;
        } finally { CloseDecompressor(decoder); }
    }

    internal static void Log(string text)
    {
        lock (LogLock) {
            try {
                Directory.CreateDirectory(Cache);
                string path = Path.Combine(Cache, "SmtcEnhanced.log");
                if (File.Exists(path) && new FileInfo(path).Length > 512 * 1024) {
                    string previous = path + ".old";
                    if (File.Exists(previous)) File.Delete(previous);
                    File.Move(path, previous);
                }
                File.AppendAllText(path, DateTimeOffset.Now.ToString("o") + " " + text + Environment.NewLine, Encoding.UTF8);
            } catch (IOException) { } catch (UnauthorizedAccessException) { }
            if (Settings != null && Settings.Verbose) Console.Error.WriteLine(text);
        }
    }
}

internal enum StartupAction { Repair, Register, Unregister, Query }

internal static class LoginStartup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private static readonly System.Text.RegularExpressions.Regex Command = new System.Text.RegularExpressions.Regex(
        @"\A[ \t]*(?:""(?<exe>[^""\r\n]+)""|(?<exe>[^""\s]+))(?<arguments>[ \t]+[^\r\n]*)?\z");

    internal static bool Update(StartupAction action, string executable)
    {
        bool registering = action == StartupAction.Register;
        using (var key = registering ? Registry.CurrentUser.CreateSubKey(RunKey) :
            Registry.CurrentUser.OpenSubKey(RunKey, action != StartupAction.Query)) {
            if (key == null) return false;
            object value = key.GetValue(Program.AppId, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            var command = Command.Match(value as string ?? "");
            string registeredPath = Environment.ExpandEnvironmentVariables(command.Groups["exe"].Value);
            bool current = String.Equals(registeredPath, executable, StringComparison.OrdinalIgnoreCase);
            bool owned = current || (command.Success && registeredPath.IndexOfAny(Path.GetInvalidPathChars()) < 0 &&
                Path.IsPathRooted(registeredPath) &&
                String.Equals(Path.GetFileName(registeredPath), Program.Name + ".exe", StringComparison.OrdinalIgnoreCase));

            if (action == StartupAction.Query) return owned;
            if (action == StartupAction.Unregister) {
                if (owned) key.DeleteValue(Program.AppId, false);
                return false;
            }
            if (!owned && value != null) {
                if (registering) throw new InvalidOperationException("The login startup name is in use by another executable.");
                return false;
            }
            if (current || (!owned && !registering)) return current;

            string updated = '"' + executable + '"' + (owned ? command.Groups["arguments"].Value : "");
            if (updated.Length > 260) throw new ArgumentException("The login startup command exceeds 260 characters.");
            var kind = owned ? key.GetValueKind(Program.AppId) : RegistryValueKind.String;
            key.SetValue(Program.AppId, updated, kind);
            return true;
        }
    }
}

internal sealed class Options
{
    internal const string VerboseArgument = "--runargs-verbose";
    internal const string NoDialogsArgument = "--runargs-no-dialogs";
    internal string Device;
    internal bool NoControl, NoTimeline, KeepNative, Verbose, ResumeSession, NoAndroid, NoAirPlay;
    internal int RetryMs;
    internal int AirPlayDisconnectSeconds = 5;

    internal static Options Parse(string[] args)
    {
        const string devicePrefix = "--runargs-device=";
        const string retryArgument = "--runargs-disconnect-sec";
        const string retryPrefix = retryArgument + "=";
        const string airPlayRetry = "--runargs-airplay-disconnect-sec=";
        var o = new Options { RetryMs = RetrySettings.LoadSeconds() * 1000 };
        foreach (string arg in args) {
            if (arg == "--runargs-no-control") o.NoControl = true;
            else if (arg == "--runargs-no-timeline") o.NoTimeline = true;
            else if (arg == "--runargs-no-android") o.NoAndroid = true;
            else if (arg == "--runargs-no-airplay") o.NoAirPlay = true;
            else if (arg == "--runargs-keep-native-wsa-session") o.KeepNative = true;
            else if (arg == VerboseArgument) o.Verbose = true;
            else if (arg == "--runargs-resume-session") o.ResumeSession = true;
            else if (arg == NoDialogsArgument) {}
            else if (arg.StartsWith(devicePrefix, StringComparison.Ordinal)) o.Device = arg.Substring(devicePrefix.Length);
            else if (arg.StartsWith(retryPrefix, StringComparison.Ordinal))
                o.RetryMs = RetrySettings.ParseSeconds(retryArgument, arg.Substring(retryPrefix.Length)) * 1000;
            else if (arg.StartsWith(airPlayRetry, StringComparison.Ordinal))
                o.AirPlayDisconnectSeconds = RetrySettings.ParseSeconds(airPlayRetry.TrimEnd('='), arg.Substring(airPlayRetry.Length));
            else throw new ArgumentException("Unknown option: " + arg);
        }
        return o;
    }
}

internal static class RetrySettings
{
    internal const string SettingArgument = "--setting-disconnect-sec";
    private const string KeyPath = @"Software\EricSoft\" + Program.Name;
    private const string ValueName = "DisconnectSeconds";
    private const int DefaultSeconds = 30;
    private const int MinSeconds = 1;
    private const int MaxSeconds = 3600;

    internal static int LoadSeconds()
    {
        try {
            using (var key = Registry.CurrentUser.OpenSubKey(KeyPath)) {
                if (key != null) {
                    object value = key.GetValue(ValueName);
                    if (value is int && IsValid((int)value)) return (int)value;
                }
            }
        } catch (Exception error) {
            Program.Log("Could not load the retry interval: " + error.Message);
        }
        return DefaultSeconds;
    }

    internal static void Save(string value)
    {
        int seconds = ParseSeconds(SettingArgument, value);
        using (var key = Registry.CurrentUser.CreateSubKey(KeyPath))
            key.SetValue(ValueName, seconds, RegistryValueKind.DWord);
    }

    internal static int ParseSeconds(string argument, string value)
    {
        int seconds;
        if (Int32.TryParse(value, out seconds) && IsValid(seconds)) return seconds;
        throw new ArgumentException(argument + " must be between " + MinSeconds + " and " + MaxSeconds + ".");
    }

    private static bool IsValid(int seconds) { return seconds >= MinSeconds && seconds <= MaxSeconds; }
}

internal sealed class AndroidPipe : IDisposable
{
    private const int InitialIdleProbeMs = 2000;
    private const int MaxIdleProbeMs = 12000;
    private readonly EventWaitHandle stop;
    private readonly EventWaitHandle controlEnabled;
    private readonly byte[] helper;
    private readonly string hash;
    private readonly string guest;
    private readonly AutoResetEvent wake = new AutoResetEvent(false);
    private volatile bool requested;
    private readonly object connectionLock = new object();
    private readonly System.Collections.Concurrent.ConcurrentQueue<Control> writes =
        new System.Collections.Concurrent.ConcurrentQueue<Control>();
    private readonly AutoResetEvent writeReady = new AutoResetEvent(false);
    private Thread worker, writer;
    private TcpClient socket;
    private DirectWsaAdb live;
    private int generation;
    private int lastPort;
    internal event Action<int,string> Snapshot;

    private sealed class Control {
        internal int Generation;
        internal string Command;
    }

    internal AndroidPipe(byte[] helper, EventWaitHandle stop, EventWaitHandle controlEnabled)
    {
        this.stop = stop;
        this.controlEnabled = controlEnabled;
        this.helper = helper;
        using (var sha = SHA256.Create())
            hash = BitConverter.ToString(sha.ComputeHash(helper)).Replace("-", "").ToLowerInvariant();
        guest = "/data/local/tmp/wsasmtc-" + hash.Substring(0, 20) + ".dex";
    }

    internal void Start()
    {
        worker = new Thread(Run) { IsBackground = true, Name = "WSA direct ADB" };
        writer = new Thread(WriteControls) { IsBackground = true, Name = "WSA media controls" };
        worker.Start();
        writer.Start();
    }

    internal void Wake()
    {
        lock (connectionLock) {
            if (requested || stop.WaitOne(0)) return;
            requested = true;
            wake.Set();
        }
    }

    internal void Sleep(int expectedGeneration)
    {
        lock (connectionLock) {
            if (generation != expectedGeneration || live == null) return;
            requested = false;
            if (socket != null) socket.Dispose();
        }
        Program.Log("No Android media session. Closed the ADB connection.");
    }

    internal void Request(int expectedGeneration, string command)
    {
        if (stop.WaitOne(0)) return;
        writes.Enqueue(new Control { Generation = expectedGeneration, Command = command });
        writeReady.Set();
    }

    private void WriteControls()
    {
        while (WaitHandle.WaitAny(new WaitHandle[] { stop, writeReady }) == 1) {
            Control operation;
            while (!stop.WaitOne(0) && writes.TryDequeue(out operation)) {
                DirectWsaAdb target;
                lock (connectionLock) target = generation == operation.Generation ? live : null;
                if (target == null || !controlEnabled.WaitOne(0)) continue;
                try { target.WriteControl(operation.Command); }
                catch (Exception error) {
                    if (!stop.WaitOne(0)) Program.Log("Android control: " + error.Message);
                }
            }
        }
    }

    private void Run()
    {
        string lastError = null;
        RSACryptoServiceProvider loadedIdentity;
        try { loadedIdentity = BridgeKey.Load(); }
        catch (Exception error) { Program.Log("Could not load the bridge ADB identity: " + error.Message); return; }
        int retry = 1000;
        int idleProbeMs = InitialIdleProbeMs;
        var json = new JavaScriptSerializer { MaxJsonLength = 1000000 };
        var signals = new WaitHandle[] { stop, wake };
        using (var identity = loadedIdentity) {
            while (!stop.WaitOne(0)) {
                if (!requested) {
                    int signal = WaitHandle.WaitAny(signals, idleProbeMs);
                    if (signal == 0) return;
                    if (!requested && signal != WaitHandle.WaitTimeout) continue;
                    idleProbeMs = Math.Min(idleProbeMs * 2, MaxIdleProbeMs);
                    retry = 1000;
                }

                DirectWsaAdb connection = null;
                int id = 0;
                try {
                    if (!IsWsaRunning()) {
                        lock (connectionLock) requested = false;
                        continue;
                    }
                    connection = Discover(identity);
                    string digest = ReadGuestLine(connection, "sha256sum " + guest, true);
                    if (!MatchesHash(digest)) {
                        connection.UploadHelper(guest, helper);
                        if (!MatchesHash(ReadGuestLine(connection, "sha256sum " + guest, false)))
                            throw new IOException("Android helper integrity check failed.");
                    }
                    connection.OpenShell("CLASSPATH=" + guest + " app_process /system/bin WsaAndroidMedia serve");
                    string firstSnapshot = connection.ReadShellLine();
                    if (firstSnapshot == null) throw new IOException("Android media helper exited before its first snapshot.");
                    bool foundMedia = !requested && firstSnapshot != "{}" &&
                        json.Deserialize<Dictionary<string,object>>(firstSnapshot).ContainsKey("packageName");
                    lock (connectionLock) {
                        if (stop.WaitOne(0) || (!requested && !foundMedia)) continue;
                        requested = true;
                        connection.EnableEventStream();
                        live = connection;
                        id = ++generation;
                    }
                    Program.Log("Direct ADB connected to verified WSA on loopback:" + lastPort + ".");
                    lastError = null;
                    retry = 1000;
                    idleProbeMs = InitialIdleProbeMs;
                    Publish(id, firstSnapshot);
                    string line;
                    while (!stop.WaitOne(0) && (line = connection.ReadShellLine()) != null) Publish(id, line);
                } catch (Exception error) {
                    if (requested && !stop.WaitOne(0) && lastError != error.Message) {
                        Program.Log("Direct ADB: " + error.Message);
                        lastError = error.Message;
                    }
                } finally {
                    lock (connectionLock) {
                        if (live == connection) live = null;
                        socket = null;
                    }
                    if (connection != null) connection.Dispose();
                    if (id != 0) Publish(id, "{}");
                }
                if (requested && !stop.WaitOne(0)) {
                    int delay = id == 0 ? Math.Min(retry, Program.Settings.RetryMs) : 450;
                    WaitHandle.WaitAny(signals, delay);
                    retry = Math.Min(retry * 2, Program.Settings.RetryMs);
                }
            }
        }
    }

    private bool MatchesHash(string line)
    {
        return line != null && line.StartsWith(hash + " ", StringComparison.OrdinalIgnoreCase);
    }

    private void Publish(int id, string line)
    {
        var observer = Snapshot;
        if (observer != null) observer(id, line);
    }

    private static string ReadGuestLine(DirectWsaAdb connection, string command, bool allowFailure)
    {
        connection.OpenShell(command);
        try { return connection.ReadShellLine(); }
        catch (IOException) { if (!allowFailure) throw; return null; }
        finally { connection.EndShell(); }
    }

    private DirectWsaAdb Discover(RSA identity)
    {
        IEnumerable<int> ports;
        if (Program.Settings.Device != null) {
            var match = System.Text.RegularExpressions.Regex.Match(Program.Settings.Device,
                @"^(?:(?:127\.0\.0\.1|localhost):)?([0-9]{1,5})$");
            int port;
            if (!match.Success || !Int32.TryParse(match.Groups[1].Value, out port) || port <= 0 || port > 65535)
                throw new IOException("--runargs-device expects a local WSA port, for example 127.0.0.1:58526.");
            ports = new[] {port};
        } else {
            ports = CandidatePorts().Distinct();
        }

        string reason = null;
        foreach (int port in ports) {
            if (stop.WaitOne(0)) break;
            DirectWsaAdb candidate = null;
            try {
                candidate = new DirectWsaAdb(port, identity, opened => {
                    lock (connectionLock) {
                        if (stop.WaitOne(0)) { opened.Dispose(); throw new IOException("Bridge is stopping."); }
                        socket = opened;
                    }
                });
                string device = ReadGuestLine(candidate, "getprop ro.product.device", false);
                if (device != "wsa_x86_64" && device != "wsa_arm64" &&
                    device != "windows_x86_64" && device != "windows_arm64")
                    throw new IOException("Local Android endpoint did not identify as WSA.");
                lastPort = port;
                return candidate;
            } catch (Exception error) {
                reason = error.GetBaseException().Message;
                if (candidate != null) candidate.Dispose();
            }
        }
        throw new IOException(reason ?? "No local WSA ADB endpoint.");
    }

    private IEnumerable<int> CandidatePorts()
    {
        if (lastPort > 0) yield return lastPort;
        foreach (int port in LoopbackPorts()) yield return port;
        yield return 58526;
    }

    private static bool IsWsaRunning()
    {
        var processes = Process.GetProcessesByName("vmmemWSA");
        try { return processes.Length != 0; }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int family, int kind, uint reserved);

    private static IEnumerable<int> LoopbackPorts()
    {
        var ports = new HashSet<int>();
        var owners = new HashSet<int>();
        foreach (string name in new[] {"WSA-Next", "WsaClient"}) {
            foreach (var process in Process.GetProcessesByName(name)) {
                using (process) owners.Add(process.Id);
            }
        }
        int size = 0;
        if (owners.Count == 0) return ports;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 3, 0);
        if (size < 4 || size > 4 * 1024 * 1024) return ports;
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try {
            if (GetExtendedTcpTable(buffer, ref size, false, 2, 3, 0) != 0) return ports;
            int count = Math.Min(Marshal.ReadInt32(buffer), (size - 4) / 24);
            for (int i = 0; i < count; i++) {
                int row = 4 + i * 24;
                if (!owners.Contains(Marshal.ReadInt32(buffer, row + 20))) continue;
                int address = Marshal.ReadInt32(buffer, row + 4);
                if (address == 0 || address == 0x0100007f)
                    ports.Add((Marshal.ReadByte(buffer, row + 8) << 8) | Marshal.ReadByte(buffer, row + 9));
            }
        } finally { Marshal.FreeHGlobal(buffer); }
        return ports;
    }

    public void Dispose()
    {
        stop.Set();
        lock (connectionLock) { if (socket != null) socket.Dispose(); }
        bool workerStopped = worker == null || worker.Join(5000);
        bool writerStopped = writer == null || writer.Join(2500);
        if (workerStopped) wake.Dispose();
        if (writerStopped) writeReady.Dispose();
    }
}

internal static class BridgeKey
{
    private static readonly byte[] Purpose = Encoding.UTF8.GetBytes(Program.AppId + "/direct-adb/v1");

    internal static RSACryptoServiceProvider Load()
    {
        Directory.CreateDirectory(Program.Cache);
        string path = Path.Combine(Program.Cache, "adb-key.dpapi");
        var provider = new RSACryptoServiceProvider(2048, new CspParameters(24) {
            Flags = CspProviderFlags.CreateEphemeralKey
        });
        provider.PersistKeyInCsp = false;
        byte[] decoded = null;
        try {
            if (File.Exists(path)) {
                decoded = ProtectedData.Unprotect(File.ReadAllBytes(path), Purpose, DataProtectionScope.CurrentUser);
                provider.ImportCspBlob(decoded);
            } else {
                decoded = provider.ExportCspBlob(true);
                string draft = path + ".new";
                File.WriteAllBytes(draft, ProtectedData.Protect(decoded, Purpose, DataProtectionScope.CurrentUser));
                File.Move(draft, path);
            }
            return provider;
        } catch {
            provider.Dispose();
            throw;
        } finally {
            if (decoded != null) Array.Clear(decoded, 0, decoded.Length);
        }
    }
}

internal sealed class DirectWsaAdb : IDisposable
{
    private const uint Cnxn = 0x4e584e43, Auth = 0x48545541, OpenCommand = 0x4e45504f;
    private const uint Okay = 0x59414b4f, CloseCommand = 0x45534c43, WriteCommand = 0x45545257;
    private readonly TcpClient client;
    private readonly NetworkStream stream;
    private readonly BinaryReader reader;
    private readonly BinaryWriter writer;
    private readonly Queue<byte[]> pending = new Queue<byte[]>();
    private uint local, remote;
    private int maximum = 4096;
    private volatile bool closed = true;
    private volatile bool streaming;
    private readonly object wireLock = new object();
    private readonly object controlLock = new object();
    private readonly AutoResetEvent controlAck = new AutoResetEvent(false);
    public bool SignedChallenge { get; private set; }

    private sealed class Packet
    {
        internal uint Command, A, B;
        internal byte[] Data;
    }

    internal DirectWsaAdb(int port, RSA identity, Action<TcpClient> onSocket)
    {
        client = new TcpClient();
        try {
            onSocket(client);
            client.NoDelay = true;
            var connecting = client.ConnectAsync("127.0.0.1", port);
            if (!connecting.Wait(1100)) throw new IOException("Timed out connecting to WSA.");
            connecting.GetAwaiter().GetResult();
            stream = client.GetStream();
            stream.ReadTimeout = 4000;
            stream.WriteTimeout = 4000;
            reader = new BinaryReader(stream, Encoding.UTF8, true);
            writer = new BinaryWriter(stream, Encoding.UTF8, true);
            Send(Cnxn, 0x01000001, 1048576, Encoding.ASCII.GetBytes("host::features=shell_v2\0"));
            var packet = Read();
            if (packet.Command == Auth && packet.A == 1 && packet.Data.Length == 20) {
                Send(Auth, 2, 0, identity.SignHash(packet.Data, HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1));
                SignedChallenge = true;
                packet = Read();
            }
            if (packet.Command == Auth && packet.A == 1) {
                Send(Auth, 3, 0, EncodeKey(identity));
                stream.ReadTimeout = 6500;
                packet = Read();
                stream.ReadTimeout = 4000;
            }
            if (packet.Command != Cnxn) throw new IOException("WSA did not authorize the bridge key.");
            maximum = (int)Math.Min(packet.B, 1048576);
            if (maximum < 4096) throw new IOException("Invalid ADB transport payload limit.");
            if (!Encoding.ASCII.GetString(packet.Data).Contains("shell_v2"))
                throw new IOException("WSA does not advertise shell v2.");
        } catch {
            client.Dispose();
            throw;
        }
    }

    private static byte[] EncodeKey(RSA rsa)
    {
        var key = rsa.ExportParameters(false);
        if (key.Modulus.Length != 256) throw new IOException("The ADB key must be RSA-2048.");
        byte[] modulus = (byte[])key.Modulus.Clone();
        Array.Reverse(modulus);
        uint low = BitConverter.ToUInt32(modulus, 0);
        uint inverse = 1;
        unchecked { for (int i = 0; i < 5; i++) inverse *= 2U - low * inverse; }
        var positive = new byte[257];
        System.Buffer.BlockCopy(modulus, 0, positive, 0, 256);
        var n = new System.Numerics.BigInteger(positive);
        var squared = ((System.Numerics.BigInteger.One << 4096) % n).ToByteArray();
        uint exponent = 0;
        foreach (byte digit in key.Exponent) exponent = (exponent << 8) | digit;
        using (var packet = new MemoryStream())
        using (var writer = new BinaryWriter(packet)) {
            writer.Write(64U);
            writer.Write(unchecked(0U - inverse));
            writer.Write(modulus);
            writer.Write(squared, 0, Math.Min(256, squared.Length));
            if (squared.Length < 256) writer.Write(new byte[256 - squared.Length]);
            writer.Write(exponent);
            return Encoding.ASCII.GetBytes(Convert.ToBase64String(packet.ToArray()) +
                " SmtcEnhanced@localhost\0");
        }
    }

    private void Send(uint command, uint a, uint b, byte[] payload)
    {
        uint sum = 0;
        foreach (byte item in payload) sum += item;
        lock (wireLock) {
            writer.Write(command);
            writer.Write(a);
            writer.Write(b);
            writer.Write((uint)payload.Length);
            writer.Write(sum);
            writer.Write(command ^ UInt32.MaxValue);
            writer.Write(payload);
            writer.Flush();
        }
    }

    private Packet Read()
    {
        var packet = new Packet { Command = reader.ReadUInt32(), A = reader.ReadUInt32(), B = reader.ReadUInt32() };
        uint count = reader.ReadUInt32();
        reader.ReadUInt32();
        uint magic = reader.ReadUInt32();
        if (count > 1048576 || magic != (packet.Command ^ UInt32.MaxValue)) throw new IOException("Invalid ADB header.");
        packet.Data = reader.ReadBytes((int)count);
        if (packet.Data.Length != count) throw new EndOfStreamException();
        return packet;
    }

    private void Open(string service)
    {
        if (!closed) throw new InvalidOperationException("Close the current ADB stream first.");
        pending.Clear();
        local++;
        Send(OpenCommand, local, 0, Encoding.UTF8.GetBytes(service + "\0"));
        while (true) {
            var answer = Read();
            if (answer.B != local) continue;
            if (answer.Command != Okay || answer.A == 0) throw new IOException("WSA refused ADB stream " + service);
            remote = answer.A;
            closed = false;
            return;
        }
    }

    private void ReceivePayload(Packet packet)
    {
        pending.Enqueue(packet.Data);
        Send(Okay, local, remote, new byte[0]);
    }

    private void SendPayload(byte[] payload)
    {
        for (int start = 0; start < payload.Length;) {
            if (closed) throw new EndOfStreamException();
            int count = Math.Min(maximum, payload.Length - start);
            var chunk = new byte[count];
            System.Buffer.BlockCopy(payload, start, chunk, 0, count);
            Send(WriteCommand, local, remote, chunk);
            while (true) {
                var answer = Read();
                if (answer.B != local || answer.A != remote) continue;
                if (answer.Command == Okay) break;
                if (answer.Command == WriteCommand) ReceivePayload(answer);
                else if (answer.Command == CloseCommand) {
                    Send(CloseCommand, local, remote, new byte[0]);
                    closed = true;
                    throw new EndOfStreamException();
                }
            }
            start += count;
        }
    }

    private byte[] Receive()
    {
        while (pending.Count == 0 && !closed) {
            var answer = Read();
            if (answer.B != local || answer.A != remote) continue;
            if (answer.Command == Okay && streaming) controlAck.Set();
            else if (answer.Command == WriteCommand) ReceivePayload(answer);
            else if (answer.Command == CloseCommand) {
                Send(CloseCommand, local, remote, new byte[0]);
                closed = true;
            }
        }
        return pending.Count == 0 ? null : pending.Dequeue();
    }

    private void CloseStream()
    {
        if (!closed) Send(CloseCommand, local, remote, new byte[0]);
        closed = true;
        pending.Clear();
    }

    private static void WriteSync(BinaryWriter output, string code, uint lengthOrValue, byte[] data)
    {
        output.Write(Encoding.ASCII.GetBytes(code));
        output.Write(lengthOrValue);
        if (data != null) output.Write(data);
    }

    internal void UploadHelper(string guestPath, byte[] bytes)
    {
        var dest = Encoding.ASCII.GetBytes(guestPath + ",33152");
        Open("sync:");
        try {
            using (var staged = new MemoryStream())
            using (var output = new BinaryWriter(staged)) {
                WriteSync(output, "SEND", (uint)dest.Length, dest);
                WriteSync(output, "DATA", (uint)bytes.Length, bytes);
                WriteSync(output, "DONE", (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds(), null);
                SendPayload(staged.ToArray());
            }
            byte[] reply = Receive();
            if (reply == null || reply.Length < 8 || Encoding.ASCII.GetString(reply, 0, 4) != "OKAY")
                throw new IOException("WSA did not accept the helper upload.");
        } finally { CloseStream(); }
    }

    private readonly List<byte> shellFrames = new List<byte>();
    private readonly List<byte> shellOut = new List<byte>();

    internal void OpenShell(string fixedCommand)
    {
        shellFrames.Clear();
        shellOut.Clear();
        Open("shell,v2,raw:" + fixedCommand);
    }

    internal void EnableEventStream()
    {
        streaming = true;
        stream.ReadTimeout = System.Threading.Timeout.Infinite;
    }

    internal void WriteControl(string line)
    {
        byte[] input = Encoding.UTF8.GetBytes(line + "\n");
        lock (controlLock) {
            if (closed || !streaming) return;
            controlAck.Reset();
            using (var memory = new MemoryStream())
            using (var frame = new BinaryWriter(memory)) {
                frame.Write((byte)0);
                frame.Write(input.Length);
                frame.Write(input);
                Send(WriteCommand, local, remote, memory.ToArray());
            }
            if (!controlAck.WaitOne(2000) && !closed) {
                Abort();
                throw new IOException("WSA did not acknowledge a control packet.");
            }
        }
    }

    internal void Abort()
    {
        closed = true;
        client.Dispose();
        try { controlAck.Set(); } catch (ObjectDisposedException) {}
    }

    internal string ReadShellLine()
    {
        while (true) {
            int line = shellOut.IndexOf(10);
            if (line >= 0) {
                byte[] data = shellOut.GetRange(0, line).ToArray();
                shellOut.RemoveRange(0, line + 1);
                return Encoding.UTF8.GetString(data).TrimEnd('\r');
            }
            if (shellOut.Count > 1000000) throw new IOException("Guest sent an oversized line.");
            if (shellFrames.Count < 5) {
                var fragment = Receive();
                if (fragment == null) return null;
                shellFrames.AddRange(fragment);
                continue;
            }
            int size = BitConverter.ToInt32(shellFrames.GetRange(1, 4).ToArray(), 0);
            if (size < 0 || size > 1048576) throw new IOException("Invalid shell frame size.");
            if (shellFrames.Count < size + 5) {
                var fragment = Receive();
                if (fragment == null) throw new EndOfStreamException();
                shellFrames.AddRange(fragment);
                continue;
            }
            byte id = shellFrames[0];
            if (id == 1) shellOut.AddRange(shellFrames.GetRange(5, size));
            if (id == 3 && size > 0 && shellFrames[5] != 0)
                throw new IOException("Android shell command returned " + shellFrames[5] + ".");
            shellFrames.RemoveRange(0, 5 + size);
        }
    }

    internal void EndShell() { CloseStream(); }

    public void Dispose()
    {
        Abort();
        lock (controlLock) controlAck.Dispose();
    }
}

internal sealed class Publisher : IDisposable
{
    private const string NativeWsa = "MicrosoftCorporationII.WindowsSubsystemForAndroid_8wekyb3d8bbwe!App";
    private const int MaxArtworkAttempts = 3;
    private readonly int pid = Process.GetCurrentProcess().Id;
    private readonly Form window;
    private Form mediaWindow;
    private SystemMediaTransportControls controls;
    private readonly AndroidPipe pipe;
    private readonly EventWaitHandle controlEnabled;
    private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 3000000 };
    private readonly System.Windows.Forms.Timer reconcile = new System.Windows.Forms.Timer { Interval = 30000 };
    private readonly System.Windows.Forms.Timer prime = new System.Windows.Forms.Timer { Interval = 250 };
    private readonly System.Windows.Forms.Timer idleTimer = new System.Windows.Forms.Timer { Interval = 2500 };
    private readonly System.Windows.Forms.Timer artworkRetry = new System.Windows.Forms.Timer { Interval = 750 };
    private CardIdentity cardIdentity;
    private string sourceAppId;
    private NowPlayingSessionManager manager;
    private Playhead.Data.MediaPlaybackDataSource watchedNative;
    private uint watchedProcess;
    private IntPtr watchedWindow;
    private int idleGeneration, mediaGeneration;
    private Playhead.Enums.MediaPlaybackState? watchedState;
    private Dictionary<string,object> media;
    private int generation, reconcilePending, primeAttempts;
    private long actionBits, duration;
    private double playbackRate = 1.0;
    private string metadataKey, requestedThumbnail, thumbnailData;
    private int artworkAttempts;
    private InMemoryRandomAccessStream art;
    private bool seekSubscribed, rateSubscribed, repeatSubscribed, shuffleSubscribed, disposed;

    internal Publisher(Form window, AndroidPipe pipe, EventWaitHandle controlEnabled)
    {
        this.window = window;
        this.pipe = pipe;
        this.controlEnabled = controlEnabled;
        pipe.Snapshot += OnSnapshot;
        reconcile.Tick += delegate {
            if (Reconcile() && media == null) reconcile.Stop();
        };
        idleTimer.Tick += delegate {
            idleTimer.Stop();
            Withdraw();
            pipe.Sleep(idleGeneration);
        };
        artworkRetry.Tick += delegate { PublishArtwork(); };
        window.BeginInvoke((MethodInvoker)delegate {
            if (Program.Settings.NoAndroid) return;
            if (!Reconcile()) reconcile.Start();
            if (Program.Settings.ResumeSession) pipe.Wake();
        });
        prime.Tick += delegate {
            if (Reconcile() || ++primeAttempts >= 12) prime.Stop();
        };
    }

    internal void Post(Action action)
    {
        try {
            if (!disposed && !window.IsDisposed) window.BeginInvoke((MethodInvoker)delegate {
                if (!disposed) action();
            });
        } catch (InvalidOperationException) {}
    }

    private void OnSnapshot(int connection, string line)
    {
        if (line == "ok") return;
        Post(delegate {
            if (connection < generation) return;
            generation = connection;
            try {
                var data = json.Deserialize<Dictionary<string,object>>(line);
                if (data == null) return;
                if (data.ContainsKey("error")) { Program.Log(Text(data, "error")); return; }
                if (!data.ContainsKey("packageName")) {
                    // Keep the card during a brief gap. Repeated empty snapshots don't extend it.
                    idleGeneration = connection;
                    if (!idleTimer.Enabled) idleTimer.Start();
                    return;
                }
                Publish(data);
                idleTimer.Stop();
            } catch (Exception error) { Program.Log("Media update: " + error.Message); }
        });
    }

    private void Publish(Dictionary<string,object> incoming)
    {
        bool first = media == null;
        bool changedSource = first || mediaGeneration != generation ||
            Text(media, "packageName") != Text(incoming, "packageName") ||
            Number(media, "token") != Number(incoming, "token");
        if (first) OpenControls();

        try {
            PublishControls(incoming, first, changedSource);
        } catch {
            if (first) Withdraw();
            throw;
        }
    }

    private void OpenControls()
    {
        mediaWindow = new Form { Text = Program.DisplayName, ShowInTaskbar = false };
        try {
            controls = ShellIdentity.MediaControls(mediaWindow.Handle, ShellIdentity.WsaAppId, out sourceAppId, allowFallback: true);
            controls.IsEnabled = false;
            controls.ButtonPressed += OnButton;
            cardIdentity = new CardIdentity(sourceAppId);
        } catch {
            mediaWindow.Dispose();
            mediaWindow = null;
            controls = null;
            sourceAppId = null;
            throw;
        }
    }

    private void PublishControls(Dictionary<string,object> incoming, bool first, bool changedSource)
    {
        string appName = Text(incoming, "appName");
        string packageId = Text(incoming, "packageName");
        cardIdentity.Publish(appName.Length == 0 ? packageId : appName,
            Program.BridgeMode, Text(incoming, "appIcon"), packageId);
        media = incoming;
        // Keep Android's capabilities published so Windows retains the media card
        // while forwarding is off. The relay gate is checked before Android dispatch.
        actionBits = Number(media, "actions");
        duration = Number(media, "duration");
        long position = Number(media, "position");
        int status = (int)Number(media, "status");
        controls.IsPlayEnabled = Has(4 | 512);
        controls.IsPauseEnabled = Has(2 | 512);
        controls.IsStopEnabled = Has(1);
        controls.IsNextEnabled = Has(32);
        controls.IsPreviousEnabled = Has(16);
        controls.IsFastForwardEnabled = Has(64);
        controls.IsRewindEnabled = Has(8);

        bool timeline = !Program.Settings.NoTimeline && duration > 0 && position >= 0;
        SetEvents(timeline && Has(256), Has(4194304), Has(262144), Has(2097152));
        if (first) controls.IsEnabled = true;

        var updater = controls.DisplayUpdater;
        var parts = new[] {"title","artist","album","albumArtist","genre","track","trackCount"};
        string key = String.Join("\0", parts.Select(field => Text(media, field)));
        if (changedSource || media.ContainsKey("thumbnail")) {
            string image = Text(media, "thumbnail");
            if (image.Length == 0) image = null;
            if (changedSource || image != requestedThumbnail) {
                requestedThumbnail = image;
                artworkAttempts = 0;
                artworkRetry.Stop();
            }
        }
        bool update = metadataKey != key;
        if (update) {
            updater.Type = MediaPlaybackType.Music;
            var music = updater.MusicProperties;
            music.Title = Text(media, "title");
            music.Artist = Text(media, "artist");
            music.AlbumTitle = Text(media, "album");
            music.AlbumArtist = Text(media, "albumArtist");
            music.TrackNumber = TrackValue("track");
            music.AlbumTrackCount = TrackValue("trackCount");
            music.Genres.Clear();
            string genre = Text(media, "genre");
            if (genre.Length != 0) music.Genres.Add(genre);
            if (artworkAttempts >= MaxArtworkAttempts) artworkAttempts = 0;
        }
        bool artworkUpdated = artworkAttempts == 0 && requestedThumbnail != thumbnailData && PublishArtwork();
        if (update) {
            if (!artworkUpdated) updater.Update();
            metadataKey = key;
        }

        controls.PlaybackStatus = status == 2 ? MediaPlaybackStatus.Paused :
            status == 3 || status == 4 || status == 5 ? MediaPlaybackStatus.Playing : MediaPlaybackStatus.Changing;
        double speed;
        double rate = status == 3 && Double.TryParse(Text(media, "rate"), NumberStyles.Float,
            CultureInfo.InvariantCulture, out speed) && speed > 0 && !Double.IsInfinity(speed) ? speed : 1.0;
        if (first || playbackRate != rate) {
            controls.PlaybackRate = rate;
            playbackRate = rate;
        }
        if (!Program.Settings.NoTimeline) {
            var timelineValues = new SystemMediaTransportControlsTimelineProperties();
            if (timeline) {
                timelineValues.StartTime = TimeSpan.Zero;
                timelineValues.EndTime = TimeSpan.FromMilliseconds(duration);
                timelineValues.Position = TimeSpan.FromMilliseconds(Math.Min(position, duration));
                timelineValues.MinSeekTime = seekSubscribed ? timelineValues.StartTime : timelineValues.Position;
                timelineValues.MaxSeekTime = seekSubscribed ? timelineValues.EndTime : timelineValues.Position;
            }
            controls.UpdateTimelineProperties(timelineValues);
        }
        mediaGeneration = generation;
        if (first) {
            primeAttempts = 0;
            if (!Reconcile()) prime.Start();
            reconcile.Start();
        }
        if (Program.Settings.Verbose && (update || artworkUpdated)) Program.Log("Published " + Text(media, "title"));
    }

    private bool PublishArtwork()
    {
        artworkRetry.Stop();
        if (controls == null || requestedThumbnail == thumbnailData) return false;
        InMemoryRandomAccessStream next = null;
        InMemoryRandomAccessStream previous = null;
        try {
            string image = requestedThumbnail;
            if (image != null)
                next = System.Threading.Tasks.Task.Run(() => MediaArtwork.Create(Convert.FromBase64String(image))).GetAwaiter().GetResult();

            var updater = controls.DisplayUpdater;
            var previousThumbnail = updater.Thumbnail;
            updater.Thumbnail = next == null ? null : RandomAccessStreamReference.CreateFromStream(next);
            try { updater.Update(); }
            catch {
                updater.Thumbnail = previousThumbnail;
                throw;
            }

            previous = art;
            art = next;
            next = null;
            thumbnailData = image;
            artworkAttempts = 0;
            return true;
        } catch (Exception error) {
            artworkAttempts++;
            Program.Log("Windows artwork (attempt " + artworkAttempts + "): " + error.Message);
            if (artworkAttempts < MaxArtworkAttempts) artworkRetry.Start();
            return false;
        } finally {
            if (next != null) next.Dispose();
            if (previous != null) previous.Dispose();
        }
    }

    private bool Reconcile()
    {
        try {
            if (manager == null) {
                manager = new NowPlayingSessionManager();
                manager.SessionListChanged += OnNpsmChange;
            }
            var sessions = manager.GetSessions();
            try {
                if (media == null) {
                    WatchNative(sessions.FirstOrDefault(item => item.SourceAppId == NativeWsa &&
                        IsWsaClient(item.PID)));
                    return true;
                }
                UnwatchNative();
                if (Program.Settings.KeepNative) return true;
                var own = sessions.FirstOrDefault(item => item.PID == pid && item.SourceAppId == sourceAppId);
                if (own == null) return false;
                foreach (var session in sessions.Where(item => item.SourceAppId == NativeWsa)) {
                    if (!IsWsaClient(session.PID)) continue;
                    using (var info = session.GetSessionInfo()) {
                        if (manager.RemoveSession(info)) Program.Log("Removed native WSA SMTC session.");
                    }
                }
            } finally {
                foreach (var session in sessions) session.Dispose();
            }
            return true;
        } catch (Exception error) {
            Program.Log("NPSM session monitor: " + error.Message);
            CloseManager();
            reconcile.Start();
            return false;
        }
    }

    private void WatchNative(Playhead.Sessions.NowPlayingSession session)
    {
        if (session == null) {
            UnwatchNative();
            return;
        }
        if (watchedProcess == session.PID && watchedWindow == session.Hwnd) return;

        UnwatchNative();
        watchedProcess = session.PID;
        watchedWindow = session.Hwnd;
        pipe.Wake();
        try {
            watchedNative = session.ActivateMediaPlaybackDataSource();
            if (watchedNative == null) return;
            watchedState = watchedNative.GetMediaPlaybackInfo().PlaybackState;
            watchedNative.MediaPlaybackDataChanged += OnNativePlaybackChange;
        } catch (Exception error) {
            if (Program.Settings.Verbose) Program.Log("Native playback events: " + error.Message);
        }
    }

    private void OnNativePlaybackChange(object sender, Playhead.Models.MediaPlaybackDataChangedArgs args)
    {
        if (args.DataChangedEvent != Playhead.Enums.MediaPlaybackDataChangedEvent.PlaybackInfoChanged) return;
        Post(delegate {
            if (media != null || watchedNative == null || !ReferenceEquals(watchedNative, sender)) return;
            try {
                var playback = watchedNative.GetMediaPlaybackInfo().PlaybackState;
                if (playback != watchedState && (playback == Playhead.Enums.MediaPlaybackState.Playing ||
                    playback == Playhead.Enums.MediaPlaybackState.Paused)) pipe.Wake();
                watchedState = playback;
            } catch (Exception error) {
                if (Program.Settings.Verbose) Program.Log("Native playback state: " + error.Message);
            }
        });
    }

    private void UnwatchNative()
    {
        var watcher = watchedNative;
        watchedNative = null;
        watchedProcess = 0;
        watchedWindow = IntPtr.Zero;
        watchedState = null;
        if (watcher == null) return;
        try { watcher.MediaPlaybackDataChanged -= OnNativePlaybackChange; }
        finally { watcher.Dispose(); }
    }

    private static bool IsWsaClient(uint processId)
    {
        try { using (var process = Process.GetProcessById((int)processId)) return process.ProcessName == "WsaClient"; }
        catch (ArgumentException) { return false; }
    }

    private void OnNpsmChange(object sender, Playhead.Models.NowPlayingSessionManagerEventArgs e)
    {
        if (Interlocked.Exchange(ref reconcilePending, 1) != 0) return;
        Post(delegate {
            Interlocked.Exchange(ref reconcilePending, 0);
            Reconcile();
        });
    }

    private void CloseManager()
    {
        try { UnwatchNative(); } catch (Exception error) { Program.Log("Native playback disconnect: " + error.Message); }
        if (manager == null) return;
        try { manager.SessionListChanged -= OnNpsmChange; manager.Dispose(); }
        catch (Exception error) { Program.Log("NPSM disconnect: " + error.Message); }
        finally { manager = null; }
    }

    private void SetEvents(bool seek, bool rate, bool repeat, bool shuffle)
    {
        if (seek != seekSubscribed) {
            if (seek) controls.PlaybackPositionChangeRequested += OnSeek;
            else controls.PlaybackPositionChangeRequested -= OnSeek;
            seekSubscribed = seek;
        }
        if (rate != rateSubscribed) {
            if (rate) controls.PlaybackRateChangeRequested += OnRate;
            else controls.PlaybackRateChangeRequested -= OnRate;
            rateSubscribed = rate;
        }
        if (repeat != repeatSubscribed) {
            if (repeat) controls.AutoRepeatModeChangeRequested += OnRepeat;
            else controls.AutoRepeatModeChangeRequested -= OnRepeat;
            repeatSubscribed = repeat;
        }
        if (shuffle != shuffleSubscribed) {
            if (shuffle) controls.ShuffleEnabledChangeRequested += OnShuffle;
            else controls.ShuffleEnabledChangeRequested -= OnShuffle;
            shuffleSubscribed = shuffle;
        }
    }

    private void OnButton(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        var button = args.Button;
        Post(delegate {
            switch (button) {
                case SystemMediaTransportControlsButton.Play: Send("play", 4 | 512); break;
                case SystemMediaTransportControlsButton.Pause: Send("pause", 2 | 512); break;
                case SystemMediaTransportControlsButton.Stop: Send("stop", 1); break;
                case SystemMediaTransportControlsButton.Next: Send("next", 32); break;
                case SystemMediaTransportControlsButton.Previous: Send("previous", 16); break;
                case SystemMediaTransportControlsButton.FastForward: Send("fastforward", 64); break;
                case SystemMediaTransportControlsButton.Rewind: Send("rewind", 8); break;
            }
        });
    }

    private void OnSeek(SystemMediaTransportControls sender, PlaybackPositionChangeRequestedEventArgs args)
    {
        double request = args.RequestedPlaybackPosition.TotalMilliseconds;
        Post(delegate {
            if (seekSubscribed) Send("seek", 256, (long)Math.Max(0, Math.Min(duration, request)));
        });
    }

    private void OnRate(SystemMediaTransportControls sender, PlaybackRateChangeRequestedEventArgs args)
    {
        double request = args.RequestedPlaybackRate;
        Post(delegate { Send("speed", 4194304, request); });
    }

    private void OnRepeat(SystemMediaTransportControls sender, AutoRepeatModeChangeRequestedEventArgs args)
    {
        int request = (int)args.RequestedAutoRepeatMode;
        Post(delegate { Send("repeat", 262144, request); });
    }

    private void OnShuffle(SystemMediaTransportControls sender, ShuffleEnabledChangeRequestedEventArgs args)
    {
        int request = args.RequestedShuffleEnabled ? 1 : 0;
        Post(delegate { Send("shuffle", 2097152, request); });
    }

    private void Send(string command, long required, object value = null)
    {
        if (media == null || idleTimer.Enabled || mediaGeneration != generation || !Has(required)
            || !controlEnabled.WaitOne(0)) return;
        string packageId = Text(media, "packageName");
        if (!System.Text.RegularExpressions.Regex.IsMatch(packageId, @"^[A-Za-z0-9_.]+$")) return;
        string request = command + " " + packageId + " " + Number(media, "token").ToString(CultureInfo.InvariantCulture);
        if (value != null) request += " " + Convert.ToString(value, CultureInfo.InvariantCulture);
        pipe.Request(generation, request);
    }

    internal void OpenActivity()
    {
        if (media == null || idleTimer.Enabled || mediaGeneration != generation) return;
        string packageId = Text(media, "packageName");
        if (!System.Text.RegularExpressions.Regex.IsMatch(packageId, @"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z][A-Za-z0-9_]*)+$")) return;

        try {
            if (ShellIdentity.TryActivateRegisteredWindow(packageId)) {
                Program.Log("Reused the Windows window for " + packageId + ".");
                return;
            }
            using (Process.Start(new ProcessStartInfo(@"shell:AppsFolder\" + packageId) { UseShellExecute = true })) { }
            Program.Log("Opened the Windows app registered for " + packageId + ".");
        } catch (System.ComponentModel.Win32Exception error) {
            Program.Log("Could not open the Windows app registered for " + packageId + ": " + error.Message);
        }
    }

    private bool Has(long bit) { return (actionBits & bit) != 0; }
    private uint TrackValue(string name) { return (uint)Math.Max(0, Math.Min(UInt32.MaxValue, Number(media, name))); }

    private static string Text(Dictionary<string,object> data, string field)
    {
        object value;
        return data.TryGetValue(field, out value) ? Convert.ToString(value, CultureInfo.InvariantCulture) ?? "" : "";
    }

    private static long Number(Dictionary<string,object> data, string field)
    {
        long value;
        return Int64.TryParse(Text(data, field), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) ? value : 0;
    }

    private void Withdraw()
    {
        if (mediaWindow == null) return;
        prime.Stop();
        reconcile.Stop();
        artworkRetry.Stop();
        try {
            SetEvents(false, false, false, false);
            controls.ButtonPressed -= OnButton;
            controls.PlaybackStatus = MediaPlaybackStatus.Closed;
            controls.IsEnabled = false;
        } catch (Exception error) {
            Program.Log("SMTC withdrawal: " + error.Message);
        } finally {
            // The media window owns this SMTC registration.
            mediaWindow.Dispose();
            mediaWindow = null;
            controls = null;
            cardIdentity.Dispose();
            cardIdentity = null;
            sourceAppId = null;
            media = null;
            actionBits = duration = 0;
            seekSubscribed = rateSubscribed = repeatSubscribed = shuffleSubscribed = false;
            metadataKey = requestedThumbnail = thumbnailData = null;
            artworkAttempts = 0;
            if (art != null) { art.Dispose(); art = null; }
        }
    }

    public void Dispose()
    {
        disposed = true;
        pipe.Snapshot -= OnSnapshot;
        Withdraw();
        CloseManager();
        idleTimer.Dispose();
        artworkRetry.Dispose();
        prime.Dispose();
        reconcile.Dispose();
    }
}

internal static class ShellIdentity
{
    internal const string WsaAppId = Program.AppId + ".WSA";
    internal const string AirPlayAppId = Program.AppId + ".AirPlay";

    [DllImport("shell32.dll")]
    private static extern int SHGetPropertyStoreForWindow(IntPtr window, ref Guid id,
        [MarshalAs(UnmanagedType.Interface)] out IPropertyStore store);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("SmtcEnhancedQuickSettings.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ActivateRegisteredWindow(string appId);

    internal static bool TryActivateRegisteredWindow(string appId)
    {
        try { return ActivateRegisteredWindow(appId); }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink {}

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ILink
    {
        void GetPath(IntPtr path, int size, IntPtr data, uint flags);
        void GetIDList(out IntPtr list);
        void SetIDList(IntPtr list);
        void GetDescription(IntPtr text, int size);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string text);
        void GetWorkingDirectory(IntPtr text, int size);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string text);
        void GetArguments(IntPtr text, int size);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string text);
        void GetHotkey(out short key);
        void SetHotkey(short key);
        void GetShowCmd(out int command);
        void SetShowCmd(int command);
        void GetIconLocation(IntPtr text, int size, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string text, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string text, uint reserved);
        void Resolve(IntPtr window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey { internal Guid Format; internal uint Id; }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant {
        [FieldOffset(0)] internal ushort Kind;
        [FieldOffset(8)] internal IntPtr Pointer;
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropVariant value);
        void SetValue(ref PropertyKey key, ref PropVariant value);
        void Commit();
    }

    private static void SetAppId(IPropertyStore store, string appId)
    {
        var property = new PropertyKey { Format = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), Id = 5 };
        var value = new PropVariant { Kind = 31, Pointer = Marshal.StringToCoTaskMemUni(appId) };
        try { store.SetValue(ref property, ref value); }
        finally { Marshal.FreeCoTaskMem(value.Pointer); }
    }

    internal static SystemMediaTransportControls MediaControls(IntPtr window, string appId,
        out string sourceAppId, bool allowFallback = false)
    {
        Guid storeId = typeof(IPropertyStore).GUID;
        sourceAppId = appId;
        try {
            IPropertyStore store;
            Marshal.ThrowExceptionForHR(SHGetPropertyStoreForWindow(window, ref storeId, out store));
            try { SetAppId(store, appId); }
            finally { Marshal.ReleaseComObject(store); }
        } catch (COMException error) when (allowFallback) {
            sourceAppId = Program.AppId;
            Program.Log("Could not assign " + appId + "; using " + sourceAppId + ": " + error.Message);
        }

        var factory = (ISmtcForWindow)(object)WindowsRuntimeMarshal.GetActivationFactory(typeof(SystemMediaTransportControls));
        Guid iid = new Guid("99FA3FF4-1742-42A6-902E-087D41F965EC");
        return (SystemMediaTransportControls)factory.GetForWindow(window, ref iid);
    }

    internal static void Register()
    {
        var exe = Assembly.GetEntryAssembly().Location;
        using (var identities = Registry.CurrentUser.CreateSubKey(@"Software\Classes\AppUserModelId")) {
            using (var key = identities.CreateSubKey(Program.AppId)) {
                if ((string)key.GetValue("DisplayName") != Program.DisplayName) key.SetValue("DisplayName", Program.DisplayName);
                if ((string)key.GetValue("IconUri") != exe) key.SetValue("IconUri", exe);
            }
            RemoveOldSourceRegistrations(identities, Path.GetFileName(exe));
        }

        using (var registration = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + Program.AppId))
            if (String.Equals(registration?.GetValue("InstallLocation") as string, Path.GetDirectoryName(exe),
                StringComparison.OrdinalIgnoreCase)) return;

        string programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        string shortcut = Path.Combine(programs, Program.Name + ".lnk");
        var link = (ILink)new ShellLink();
        try {
            link.SetPath(exe);
            link.SetWorkingDirectory(Path.GetDirectoryName(exe));
            link.SetDescription(Program.DisplayName);
            link.SetIconLocation(exe, 0);
            var store = (IPropertyStore)link;
            SetAppId(store, Program.AppId);
            store.Commit();
            ((IPersistFile)link).Save(shortcut, true);
        } finally { Marshal.ReleaseComObject(link); }
    }

    private static void RemoveOldSourceRegistrations(RegistryKey identities, string executableName)
    {
        foreach (string id in new[] { WsaAppId, AirPlayAppId, Program.AppId + ".Windows" }) {
            bool owned;
            using (var key = identities.OpenSubKey(id)) {
                var icon = key?.GetValue("IconUri") as string;
                owned = icon != null && key.SubKeyCount == 0 &&
                    String.Equals(key.GetValue("DisplayName") as string, Program.DisplayName, StringComparison.Ordinal) &&
                    String.Equals(Path.GetFileName(icon), executableName, StringComparison.OrdinalIgnoreCase);
            }
            if (owned) identities.DeleteSubKey(id, false);
        }
    }
}
