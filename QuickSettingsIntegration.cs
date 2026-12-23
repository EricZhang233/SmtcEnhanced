// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;

internal sealed class QuickSettingsIntegration : IDisposable
{
    private const string AdapterName = "SmtcEnhancedQuickSettings.dll";
    private const string SharedName = "WsaSmtcQuickSettings.Shared.dll";
    private const int HostNotReady = unchecked((int)0x80070490);
    private readonly Timer timer;
    private EventWaitHandle active;
    private AttachAdapter attach;
    private int attaching, lastFailure;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int AttachAdapter();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryEx(string path, IntPtr file, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);

    internal QuickSettingsIntegration()
    {
        timer = new Timer(TryAttach);
    }

    internal void Start()
    {
        string directory = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
        if (!File.Exists(Path.Combine(directory, AdapterName))) return;
        try {
            active = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\SmtcEnhanced.QuickSettings.14.Active");
            timer.Change(0, 3000);
        } catch (Exception error) {
            Program.Log("Quick Settings card: " + error.Message);
        }
    }

    private void TryAttach(object ignored)
    {
        if (Interlocked.Exchange(ref attaching, 1) != 0) return;
        try {
            if (attach == null) attach = LoadAdapter();
            int result = attach();
            if (result < 0 && result != HostNotReady && lastFailure != result)
                Program.Log("Quick Settings card: " + Marshal.GetExceptionForHR(result).Message);
            lastFailure = result;
        } catch (Exception error) {
            Program.Log("Quick Settings card: " + error.Message);
            try { timer.Change(Timeout.Infinite, Timeout.Infinite); }
            catch (ObjectDisposedException) { }
        } finally {
            Interlocked.Exchange(ref attaching, 0);
        }
    }

    private static AttachAdapter LoadAdapter()
    {
        string directory = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
        byte[] payload = File.ReadAllBytes(Path.Combine(directory, AdapterName));
        string digest;
        using (var hash = SHA256.Create()) digest = BitConverter.ToString(hash.ComputeHash(payload)).Replace("-", "");
        string cache = Path.Combine(Program.Cache, "QuickSettings", digest);
        Directory.CreateDirectory(cache);
        // VolumeMixerExtender identifies its Quick Settings peer by this module name.
        string shadow = Path.Combine(cache, SharedName);
        // A loaded ShellHost DLL can remain mapped while the installer upgrades its payload.
        if (!File.Exists(shadow)) {
            string temporary = Path.Combine(cache, Guid.NewGuid().ToString("N") + ".tmp");
            try {
                File.WriteAllBytes(temporary, payload);
                try { File.Move(temporary, shadow); }
                catch (IOException) { if (!File.Exists(shadow)) throw; }
            } finally {
                File.Delete(temporary);
            }
        }
        const uint searchDllDirectoryAndSystem32 = 0x00000900;
        var module = LoadLibraryEx(shadow, IntPtr.Zero, searchDllDirectoryAndSystem32);
        if (module == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        var entry = GetProcAddress(module, "AttachQuickSettings");
        if (entry == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return Marshal.GetDelegateForFunctionPointer<AttachAdapter>(entry);
    }

    private static void ReleaseShellHost()
    {
        int session;
        using (var current = Process.GetCurrentProcess()) session = current.SessionId;
        string image = Path.Combine(Environment.SystemDirectory, "ShellHost.exe");
        string cache = Path.GetFullPath(Path.Combine(Program.Cache, "QuickSettings")) + Path.DirectorySeparatorChar;
        foreach (var host in Process.GetProcessesByName("ShellHost")) {
            using (host) {
                try {
                    if (host.SessionId != session || host.HasExited ||
                        !string.Equals(host.MainModule.FileName, image, StringComparison.OrdinalIgnoreCase)) continue;
                    foreach (ProcessModule loaded in host.Modules) {
                        if (!string.Equals(loaded.ModuleName, SharedName, StringComparison.OrdinalIgnoreCase) ||
                            !loaded.FileName.StartsWith(cache, StringComparison.OrdinalIgnoreCase)) continue;
                        host.Kill();
                        Program.Log(host.WaitForExit(5000)
                            ? "Quick Settings card: ShellHost stopped for system restart."
                            : "Quick Settings card: ShellHost shutdown timed out.");
                        break;
                    }
                } catch (Exception error) {
                    Program.Log("Quick Settings card cleanup: " + error.Message);
                }
            }
        }
    }

    public void Dispose()
    {
        using (var drained = new ManualResetEvent(false)) {
            if (!timer.Dispose(drained)) return;
            drained.WaitOne();
        }
        if (active == null) return;
        active.Dispose();
        try { ReleaseShellHost(); }
        catch (Exception error) { Program.Log("Quick Settings card cleanup: " + error.Message); }
    }
}
