using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LumiaView;

/// <summary>Windows' own wireless display (Miracast) receiver, which is what a Lumia shows Continuum on.</summary>
internal static class Continuum
{
    private const string Package = "Microsoft.PPIProjection_cw5n1h2txyewy";

    public static bool Installed =>
        Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SystemApps", Package));

    /// <summary>Opens the receiver, or the settings page that offers to install it.</summary>
    public static void Open()
    {
        if (Installed) Process.Start("explorer.exe", $"shell:AppsFolder\\{Package}!Microsoft.PPIProjection")?.Dispose();
        else Process.Start(new ProcessStartInfo("ms-settings:project") { UseShellExecute = true })?.Dispose();
    }

    /// <summary>The receiver's top-level window, or zero if it isn't open.</summary>
    public static IntPtr FindWindow()
    {
        IntPtr found = 0;
        EnumWindows((window, _) =>
        {
            // Store apps live in a frame window that belongs to another process; the app owns the child inside it.
            if (!IsWindowVisible(window) || FindWindowEx(window, 0, "Windows.UI.Core.CoreWindow", null) is not (not 0 and var inner)) return true;
            GetWindowThreadProcessId(inner, out int pid);
            try
            {
                using var p = Process.GetProcessById(pid);
                if (!p.ProcessName.Equals("Receiver", StringComparison.OrdinalIgnoreCase)) return true;
            }
            catch (ArgumentException) { return true; }
            found = window;
            return false;
        }, 0);
        return found;
    }

    private delegate bool EnumProc(IntPtr window, IntPtr state);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc callback, IntPtr state);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "FindWindowExW")] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string? title);
    [DllImport("user32.dll")] private static extern int GetWindowThreadProcessId(IntPtr window, out int pid);
}
