using System.Runtime.InteropServices;
using System.Windows;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace NetworkLedger;

static class WindowsToasts
{
    public const string AppId = "DesignKF.NetworkLedger";
    static bool initialized;
    static string? cachedIconUri;
    static int sequence;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    public static void Initialize()
    {
        if (initialized || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)) return;
        initialized = true;
        try { SetCurrentProcessExplicitAppUserModelID(AppId); }
        catch { }
        try
        {
            cachedIconUri = EnsureIconFile();
            using var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{AppId}");
            key?.SetValue("DisplayName", "Network Ledger", RegistryValueKind.String);
            if (!string.IsNullOrEmpty(cachedIconUri))
                key?.SetValue("IconUri", cachedIconUri, RegistryValueKind.String);
        }
        catch { }
    }

    static string? EnsureIconFile()
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetworkLedger");
            Directory.CreateDirectory(dir);
            var target = Path.Combine(dir, "app-icon.ico");
            if (!File.Exists(target))
            {
                var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Ledger.ico"))?.Stream;
                if (stream != null)
                {
                    using (stream)
                    using (var fs = File.Create(target))
                        stream.CopyTo(fs);
                }
            }
            return File.Exists(target) ? new Uri(target).AbsoluteUri : null;
        }
        catch
        {
            return null;
        }
    }

    static readonly Queue<ToastNotification> active = new();

    public static bool TryShow(Alert notice, string extra, bool canBlock, Action<ToastAction> onActivated)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)) return false;
        try
        {
            Initialize();
            string xmlText = ToastNotifier.BuildToastXml(notice, extra, canBlock, cachedIconUri);
            var doc = new XmlDocument();
            doc.LoadXml(xmlText);
            var toast = new ToastNotification(doc)
            {
                Tag = "nl-" + (Interlocked.Increment(ref sequence) & 0xFFFF),
                Group = "NetworkLedger",
                ExpirationTime = DateTimeOffset.Now.AddHours(4)
            };
            toast.Activated += (_, args) =>
            {
                string? raw = (args as ToastActivatedEventArgs)?.Arguments;
                if (ToastNotifier.TryParseArgs(raw, out var parsed))
                {
                    try { onActivated(parsed); }
                    catch { }
                }
            };
            lock (active)
            {
                active.Enqueue(toast);
                while (active.Count > 16) active.Dequeue();
            }
            ToastNotificationManager.CreateToastNotifier(AppId).Show(toast);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
