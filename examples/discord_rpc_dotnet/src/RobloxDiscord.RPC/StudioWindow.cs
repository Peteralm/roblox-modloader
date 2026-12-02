using System.Runtime.InteropServices;
using System.Text;

namespace DiscordRpc;

/// <summary>
/// Reads the place name from this Studio's main window title. A local file's DataModel keeps
/// the generic name "Place1", but Studio titles the window after the file:
/// <c>C:\Games\PartRain.rbxl - Roblox Studio</c>.
/// </summary>
internal static class StudioWindow
{
    private const string TitleSuffix = " - Roblox Studio";

    /// <summary>
    /// The file or place name in the title, or null when no Studio window shows one. Call it off
    /// Studio's threads: it walks every top-level window.
    /// </summary>
    public static string? PlaceName()
    {
        try
        {
            var pid = (uint)Environment.ProcessId;
            string? found = null;

            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd)) return true;

                GetWindowThreadProcessId(hwnd, out var owner);
                if (owner != pid) return true;

                var title = Title(hwnd);
                var cut = title.IndexOf(TitleSuffix, StringComparison.Ordinal);
                if (cut <= 0) return true;

                found = title[..cut].Trim();
                return false;
            }, IntPtr.Zero);

            if (found is null) return null;

            // A local file shows its full path; keep the file name ("PartRain.rbxl").
            return Path.GetFileName(found.Replace('/', '\\').Split('\\')[^1]);
        }
        catch (Exception ex)
        {
            DiscordRpc.Logger.Error($"Failed to read the Studio window title: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Reads the title Windows stores for the window. GetWindowText would ask the window's own
    /// thread, and that is Studio's UI thread, which may be busy or waiting on this mod.
    /// </summary>
    private static string Title(IntPtr hwnd)
    {
        var buffer = new StringBuilder(512);
        var length = InternalGetWindowText(hwnd, buffer, buffer.Capacity);
        return length > 0 ? buffer.ToString() : "";
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int InternalGetWindowText(IntPtr hwnd, StringBuilder text, int maxCount);
}
