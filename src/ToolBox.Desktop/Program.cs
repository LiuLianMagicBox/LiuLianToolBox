using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LiuLian.ToolBox.Desktop;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        var background = args.Contains("--background", StringComparer.OrdinalIgnoreCase);
        using var openWindow = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\LiuLianToolBox.OpenWindow");
        using var instance = new Mutex(true, @"Local\LiuLianToolBox.Desktop", out var first);
        if (!first)
        {
            if (!background) openWindow.Set();
            return;
        }
        var text = new Catalog(null);
        var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LiuLianToolBox");
        try
        {
            using var lease = new VencordShareLease(Path.Combine(data, "vencord-share.json"));
            var store = new SettingsStore(Path.Combine(data, "settings.json"));
            using var form = new MainForm(store, store.Load(), lease, openWindow);
            form.FormClosed += (_, _) => Application.ExitThread();
            form.Start(background);
            Application.Run();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            MessageBox.Show(text["SettingsError"], "LiuLianToolBox", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}

internal static class WindowsEnvironment
{
    public static string Protect(string token) => Convert.ToBase64String(ProtectedData.Protect(
        Encoding.UTF8.GetBytes(token), null, DataProtectionScope.CurrentUser));
    public static string Unprotect(string value) => Encoding.UTF8.GetString(ProtectedData.Unprotect(
        Convert.FromBase64String(value), null, DataProtectionScope.CurrentUser));

    private delegate bool WindowCallback(nint handle, nint data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, nint data);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint handle);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(nint handle);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint handle, StringBuilder value, int length);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint handle, out int id);

    [StructLayout(LayoutKind.Sequential)]
    private struct PointAtMonitor { public int X, Y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size;
        public int Left, Top, Right, Bottom, WorkLeft, WorkTop, WorkRight, WorkBottom;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
    }

    private static readonly int MonitorInfoSize = Marshal.SizeOf<MonitorInfo>();

    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(PointAtMonitor point, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    private static string? ScreenHandle(Screen screen)
    {
        var bounds = screen.Bounds;
        var monitor = MonitorFromPoint(new() { X = bounds.Left + bounds.Width / 2, Y = bounds.Top + bounds.Height / 2 }, 0);
        if (monitor == 0) return null;
        var info = new MonitorInfo { Size = MonitorInfoSize, DeviceName = "" };
        return GetMonitorInfo(monitor, ref info) && string.Equals(info.DeviceName, screen.DeviceName, StringComparison.OrdinalIgnoreCase)
            ? ((nuint)monitor).ToString(CultureInfo.InvariantCulture) : null;
    }

    public static List<LocalShareSource> Sources(Catalog text, string? kind = null, string? selectedId = null,
        bool includeShareMetadata = false)
    {
        var sources = new List<LocalShareSource>();
        if (kind is null or "screen")
        {
            foreach (var screen in Screen.AllScreens)
            {
                var id = "screen:" + screen.DeviceName;
                if (selectedId is not null && id != selectedId) continue;
                sources.Add(new(id, text.Format("Screen", screen.DeviceName), "screen", screen.DeviceName,
                    includeShareMetadata ? ScreenHandle(screen) : null));
            }
        }
        if (kind == "screen") return sources;

        nint selectedHandle = 0;
        if (selectedId is not null && !nint.TryParse(selectedId.AsSpan(selectedId.LastIndexOf(':') + 1),
            NumberStyles.None, CultureInfo.InvariantCulture, out selectedHandle)) return sources;
        var title = new StringBuilder(256);
        EnumWindows((handle, _) =>
        {
            if (selectedId is not null && !includeShareMetadata && selectedHandle != handle) return true;
            if (!IsWindowVisible(handle)) return true;
            title.EnsureCapacity(GetWindowTextLength(handle) + 2);
            var length = GetWindowText(handle, title, title.Capacity);
            if (length == 0) return true;
            GetWindowThreadProcessId(handle, out var pid);
            if (pid == Environment.ProcessId || pid <= 0) return true;
            string? id = null;
            if (selectedId is null || selectedHandle == handle)
            {
                try
                {
                    using var process = System.Diagnostics.Process.GetProcessById(pid);
                    id = string.Create(CultureInfo.InvariantCulture, $"window:{pid}:{process.StartTime.ToUniversalTime().Ticks}:{handle}");
                }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
            if (id is null && !includeShareMetadata) return true;
            var name = title.ToString();
            // Other windows with a title but no selectable identity still count toward label ambiguity.
            sources.Add(new(id, id is null ? name : text.Format("Window", name), "window",
                length < title.Capacity - 1 ? name : null));
            return true;
        }, 0);
        return sources;
    }
}
