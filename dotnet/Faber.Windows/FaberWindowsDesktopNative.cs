using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Faber.Windows;

/// <summary>
/// Read-only Windows desktop introspection helpers (active foreground window title and
/// running OS process checks) commonly needed by desktop companion tools.
/// </summary>
public static class FaberWindowsDesktopNative
{
    /// <summary>Return the title of the currently focused Win32 foreground window, or empty string.</summary>
    public static string GetActiveWindowTitle()
    {
        if (!OperatingSystem.IsWindows()) return string.Empty;
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return string.Empty;
        var length = GetWindowTextLengthW(hwnd);
        if (length <= 0) return string.Empty;
        var buffer = new char[length + 1];
        var copied = GetWindowTextW(hwnd, buffer, buffer.Length);
        return copied > 0 ? new string(buffer, 0, copied) : string.Empty;
    }

    /// <summary>Return true if at least one OS process with <paramref name="processName"/> is running.</summary>
    public static bool IsSystemProcessRunning(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        var normalized = processName.Trim();
        if (normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[..^4];
        }
        var matches = Process.GetProcessesByName(normalized);
        try
        {
            return matches.Length > 0;
        }
        finally
        {
            foreach (var p in matches)
            {
                p.Dispose();
            }
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetWindowTextLengthW(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetWindowTextW(IntPtr hWnd, [Out] char[] lpString, int nMaxCount);
}
