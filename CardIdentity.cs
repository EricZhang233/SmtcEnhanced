// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Threading;

internal sealed class CardIdentity : IDisposable
{
    private const int FieldLength = 256;
    private const int IconCapacity = 8192;
    private readonly string name;
    private Mutex gate;
    private MemoryMappedFile mapping;
    private MemoryMappedViewAccessor view;
    private string publishedApp, publishedMode, publishedIcon, publishedPackage;
    private bool unavailable;

    internal CardIdentity(string appId)
    {
        name = @"Local\" + appId + ".CardIdentity.3";
    }

    internal void Publish(string appName, string mode, string icon, string packageId = "")
    {
        if (unavailable || (appName == publishedApp && mode == publishedMode && icon == publishedIcon &&
            packageId == publishedPackage)) return;
        try {
            if (view == null) {
                gate = new Mutex(false, name + ".Lock");
                mapping = MemoryMappedFile.CreateNew(name, 6 * FieldLength + sizeof(int) + IconCapacity);
                view = mapping.CreateViewAccessor();
            }
            bool acquired;
            try { acquired = gate.WaitOne(0); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) return;
            try {
                const int iconOffset = 6 * FieldLength;
                byte[] envelope = new byte[iconOffset + sizeof(int) + IconCapacity];
                WriteField(appName, envelope, 0);
                WriteField(mode, envelope, 2 * FieldLength);
                WriteField(packageId, envelope, 4 * FieldLength);
                if (icon.Length <= 4 * ((IconCapacity + 2) / 3)) {
                    try {
                        var png = Convert.FromBase64String(icon);
                        if (png.Length <= IconCapacity) {
                            BitConverter.GetBytes(png.Length).CopyTo(envelope, iconOffset);
                            png.CopyTo(envelope, iconOffset + sizeof(int));
                        }
                    } catch (FormatException) {}
                }
                view.WriteArray(0, envelope, 0, envelope.Length);
                publishedApp = appName;
                publishedMode = mode;
                publishedIcon = icon;
                publishedPackage = packageId;
            } finally { gate.ReleaseMutex(); }
        } catch (Exception error) {
            unavailable = true;
            Program.Log("Quick Settings identity: " + error.Message);
            Dispose();
        }
    }

    private static void WriteField(string value, byte[] destination, int offset)
    {
        var text = value.Replace('\r', ' ').Replace('\n', ' ').Replace('\0', ' ').Trim();
        int length = Math.Min(text.Length, FieldLength - 1);
        if (length > 0 && Char.IsHighSurrogate(text[length - 1])) length--;
        Encoding.Unicode.GetBytes(text, 0, length, destination, offset);
    }

    public void Dispose()
    {
        if (view != null) view.Dispose();
        if (mapping != null) mapping.Dispose();
        if (gate != null) gate.Dispose();
        view = null;
        mapping = null;
        gate = null;
    }
}
