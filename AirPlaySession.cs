using System;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Windows.Media;
using Windows.Storage.Streams;

internal static partial class AirPlayBackend
{
    internal const string AppId = Program.AppId + ".AirPlay";
    private const int PollMs = 150;
    private const int DriftGuardSec = 12;
    private static readonly string Work = Path.Combine(Program.Cache, "AirPlay");
    private static readonly string ArtFile = Path.Combine(Work, "artwork.jpg");
    private static EventWaitHandle stopEvent, controlEnabled;
    private static QuickSettingsIntegration quickSettings;
    private static bool Verbose;
    private static int DisconnectSecCfg;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryEx(string path, IntPtr reserved, uint flags);

    internal static void Run(EventWaitHandle stop, EventWaitHandle relay, QuickSettingsIntegration integration)
    {
        stopEvent = stop;
        controlEnabled = relay;
        quickSettings = integration;
        Verbose = Program.Settings.Verbose;
        DisconnectSecCfg = Program.Settings.AirPlayDisconnectSeconds;

        try {
            const uint trustedDirectories = 0x00000900;
            string library = Path.Combine(Environment.SystemDirectory, "Npcap", "Packet.dll");
            if (!File.Exists(library)) library = Path.Combine(Environment.SystemDirectory, "Packet.dll");
            if (LoadLibraryEx(library, IntPtr.Zero, trustedDirectories) == IntPtr.Zero)
                throw new DllNotFoundException(library);
            SnifferRef = new Sniffer();
            string opened = SnifferRef.Open();
            Log(opened);
            if (!opened.StartsWith("OK", StringComparison.Ordinal)) return;

            using (var discovery = new System.Threading.Timer(DiscoverAirPlayPort, null, 0, 120000)) {
                NetworkAddressChangedEventHandler changed = (sender, args) => {
                    if (stopEvent.WaitOne(0)) return;
                    try { discovery.Change(500, 120000); } catch (ObjectDisposedException) { }
                };
                NetworkChange.NetworkAddressChanged += changed;
                try {
                    while (!stopEvent.WaitOne(0)) {
                        try { Tick(); }
                        catch (Exception error) { Log(error.Message); stopEvent.WaitOne(500); }
                    }
                } finally {
                    NetworkChange.NetworkAddressChanged -= changed;
                    using (var finished = new ManualResetEvent(false)) {
                        if (discovery.Dispose(finished)) finished.WaitOne();
                    }
                }
            }
        } catch (DllNotFoundException) {
            Log("Npcap is unavailable. Install Npcap to enable AirPlay capture.");
        } catch (Exception error) {
            Log("Capture stopped: " + error.Message);
        } finally {
            Smtc.Stop();
            if (SnifferRef != null) SnifferRef.Close();
        }
    }

    private static void Log(string message) { Program.Log("AirPlay: " + message); }

    private static class Smtc
    {
        private static Form window;
        private static SystemMediaTransportControls controls;
        private static SystemMediaTransportControlsDisplayUpdater display;
        private static InMemoryRandomAccessStream artwork;
        private static CardIdentity identity;
        private static readonly string cardIcon = Convert.ToBase64String(Program.ReadResource("AppIcon.png"));
        internal static bool Active { get { return controls != null; } }

        internal static void Start()
        {
            if (Active) return;
            window = new Form { ShowInTaskbar = false, Text = "AirPlay" };
            try {
                controls = ShellIdentity.MediaControls(window.Handle, AppId);
                controls.IsPlayEnabled = controls.IsPauseEnabled = true;
                controls.IsNextEnabled = controls.IsPreviousEnabled = true;
                controls.IsStopEnabled = controls.IsFastForwardEnabled = controls.IsRewindEnabled = true;
                controls.ButtonPressed += OnButton;
                display = controls.DisplayUpdater;
                display.Type = MediaPlaybackType.Music;
                controls.IsEnabled = true;
                SetStatus(St.Status);
                identity = new CardIdentity(AppId);
                quickSettings.Start();
            } catch {
                Stop();
                throw;
            }
        }

        internal static void RefreshIdentity(string deviceName)
        {
            if (identity != null) identity.Publish(deviceName.Length == 0 ? Program.Name : deviceName, "AirPlay", cardIcon);
        }

        internal static void Stop()
        {
            if (controls != null) {
                try {
                    controls.ButtonPressed -= OnButton;
                    controls.IsEnabled = false;
                }
                catch (Exception error) { Log("Could not withdraw media session: " + error.Message); }
                controls = null;
                display = null;
            }
            if (window != null) { window.Dispose(); window = null; }
            if (artwork != null) { artwork.Dispose(); artwork = null; }
            if (identity != null) { identity.Dispose(); identity = null; }
        }

        private static void OnButton(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
        {
            string command;
            switch (args.Button) {
                case SystemMediaTransportControlsButton.Play: command = "play"; break;
                case SystemMediaTransportControlsButton.Pause: command = "pause"; break;
                case SystemMediaTransportControlsButton.Stop: command = "stop"; break;
                case SystemMediaTransportControlsButton.Next: command = "nextitem"; break;
                case SystemMediaTransportControlsButton.Previous: command = "previtem"; break;
                case SystemMediaTransportControlsButton.FastForward: command = "beginff"; break;
                case SystemMediaTransportControlsButton.Rewind: command = "beginrew"; break;
                default: return;
            }
            if (!Dacp.Enabled) return;
            string token = Dacp.Token;
            string peer = SnifferRef.ActivePeer;
            Interlocked.Increment(ref Dacp.SmtcEvents);
            ThreadPool.QueueUserWorkItem(_ => {
                if (command == "beginff" || command == "beginrew") Dacp.ScanOnce(command, token, peer);
                else Dacp.Send(command, "smtc", token, peer);
            });
        }

        internal static void SetStatus(string status)
        {
            if (!Active) return;
            controls.PlaybackStatus = status == "Playing" ? MediaPlaybackStatus.Playing : MediaPlaybackStatus.Paused;
        }

        internal static void SetMeta(string title, string artist, string album)
        {
            if (!Active) return;
            display.MusicProperties.Title = title;
            display.MusicProperties.Artist = artist;
            display.MusicProperties.AlbumTitle = album;
            display.Update();
        }

        internal static bool SetArtwork(string path)
        {
            if (!Active) return false;
            InMemoryRandomAccessStream next = null;
            try {
                next = MediaArtwork.Create(File.ReadAllBytes(path));
                var previous = display.Thumbnail;
                display.Thumbnail = RandomAccessStreamReference.CreateFromStream(next);
                try { display.Update(); }
                catch { display.Thumbnail = previous; throw; }
                if (artwork != null) artwork.Dispose();
                artwork = next;
                next = null;
                return true;
            } catch (Exception error) {
                Log("Artwork: " + error.Message);
                return false;
            } finally {
                if (next != null) next.Dispose();
            }
        }

        internal static void SetTimeline(double position, double duration)
        {
            if (!Active || Program.Settings.NoTimeline || duration <= 0) return;
            var current = TimeSpan.FromSeconds(Math.Max(0, Math.Min(duration, position)));
            controls.UpdateTimelineProperties(new SystemMediaTransportControlsTimelineProperties {
                StartTime = TimeSpan.Zero,
                EndTime = TimeSpan.FromSeconds(duration),
                Position = current,
                MinSeekTime = current,
                MaxSeekTime = current
            });
        }
    }
}
