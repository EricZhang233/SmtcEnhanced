using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using System.Threading;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

[ComVisible(true), Guid("53E31837-6600-4A81-9395-75CFFE746F94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface INotificationActivationCallback
{
    void Activate([MarshalAs(UnmanagedType.LPWStr)] string app, [MarshalAs(UnmanagedType.LPWStr)] string args,
        IntPtr input, uint count);
}

[ComVisible(true), Guid("6D3E3498-1A6B-442D-854F-C190CE3D3DC6"), ClassInterface(ClassInterfaceType.None)]
public sealed class UpdateActivation : INotificationActivationCallback
{
    internal static readonly ManualResetEvent Ready = new ManualResetEvent(false);
    internal static string Action;

    public void Activate(string app, string args, IntPtr input, uint count)
    {
        if (app != Program.AppId) return;
        if (Interlocked.CompareExchange(ref Action, args ?? "", null) == null) Ready.Set();
    }
}

internal static class UpdateToast
{
    private const string Identity = @"Software\Classes\AppUserModelId\";
    private static readonly string ClassId = typeof(UpdateActivation).GUID.ToString("B");
    private static readonly string Server = @"Software\Classes\CLSID\" + ClassId;
    private static readonly string Exe = Assembly.GetExecutingAssembly().Location;
    private static readonly string Command = "\"" + Exe + "\" --toast-server";

    internal static void Register()
    {
        using (var server = Registry.CurrentUser.CreateSubKey(Server + @"\LocalServer32"))
            server.SetValue("", Command);
        using (var app = Registry.CurrentUser.CreateSubKey(Identity + Program.AppId)) {
            app.SetValue("DisplayName", Program.DisplayName);
            app.SetValue("IconUri", IconPath());
            app.SetValue("CustomActivator", ClassId);
        }
    }

    private static string IconPath()
    {
        Directory.CreateDirectory(Program.Cache);
        string path = Path.Combine(Program.Cache, "NotificationIcon.png");
        using (var input = new MemoryStream(Program.ReadResource("AppIcon.png")))
        using (var source = new Bitmap(input))
        using (var icon = new Bitmap(source.Width, source.Height))
        using (var output = new MemoryStream()) {
            using (var graphics = Graphics.FromImage(icon)) {
                graphics.Clear(Color.FromArgb(2, Color.White));
                graphics.DrawImageUnscaled(source, 0, 0);
            }
            icon.Save(output, ImageFormat.Png);
            var png = output.ToArray();
            if (!File.Exists(path) || !System.Linq.Enumerable.SequenceEqual(File.ReadAllBytes(path), png))
                File.WriteAllBytes(path, png);
        }
        return path;
    }

    internal static void Cleanup()
    {
        try {
            using (var server = Registry.CurrentUser.OpenSubKey(Server + @"\LocalServer32"))
                if (!String.Equals(server?.GetValue("") as string, Command, StringComparison.OrdinalIgnoreCase)) return;
            using (var app = Registry.CurrentUser.OpenSubKey(Identity + Program.AppId, true))
                if (app?.GetValue("CustomActivator") as string == ClassId) {
                    app.DeleteValue("CustomActivator", false);
                    app.SetValue("IconUri", Exe);
                }
            Registry.CurrentUser.DeleteSubKeyTree(Server, false);
            ToastNotificationManager.History.Remove("update", "releases", Program.AppId);
        } catch (Exception e) { Program.Log("Notification cleanup: " + e.Message); }
    }

    internal static int Listen()
    {
        var services = new RegistrationServices();
        int cookie = services.RegisterTypeForComClients(typeof(UpdateActivation),
            RegistrationClassContext.LocalServer, RegistrationConnectionType.MultipleUse);
        try {
            if (!UpdateActivation.Ready.WaitOne(TimeSpan.FromSeconds(30))) return 1;
            return Updates.Activate(UpdateActivation.Action);
        } finally {
            services.UnregisterTypeForComClients(cookie);
        }
    }

    internal static void Show(string version, string title)
    {
        string prefix = version + ":";
        Publish(Text.F("Title", Program.Name, version), title, Button(prefix, "Install") +
            Button(prefix, "Later") + Button(prefix, "Ignore"));
    }

    internal static void ShowFailure(string version, string detail)
    {
        string prefix = version == null ? "" : version + ":";
        Publish(Text.F("FailureTitle", Program.Name), detail, Button(prefix, "Retry") +
            (version == null ? "" : Button(prefix, "Later") + Button(prefix, "Ignore")));
    }

    private static void Publish(string headline, string title, string actions)
    {
        var xml = new XmlDocument();
        xml.LoadXml("<toast launch=\"dismiss\"><visual><binding template=\"ToastGeneric\"><text>" +
            SecurityElement.Escape(headline) + "</text><text>" + SecurityElement.Escape(title) +
            "</text></binding></visual><actions>" + actions + "</actions></toast>");
        var toast = new ToastNotification(xml) { Tag = "update", Group = "releases",
            ExpirationTime = DateTimeOffset.Now.AddDays(1) };
        toast.Failed += (sender, failure) => Program.Log("Toast failed: " + failure.ErrorCode);
        var notifier = ToastNotificationManager.CreateToastNotifier(Program.AppId);
        notifier.Show(toast);
        Program.Log("Update notification: " + headline);
    }

    private static string Button(string prefix, string key)
    {
        return "<action activationType=\"foreground\" arguments=\"" + prefix + key +
            "\" content=\"" + SecurityElement.Escape(Text.T(key)) + "\"/>";
    }
}
