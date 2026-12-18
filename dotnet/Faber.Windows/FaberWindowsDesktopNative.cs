using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Faber.Windows;

/// <summary>
/// Read-only Windows desktop introspection and overlay window helpers (active foreground
/// window info, process window bounds, running OS process checks, and Win32 click-through
/// / non-activating overlay styles) commonly needed by desktop companion tools.
/// </summary>
public static class FaberWindowsDesktopNative
{
    private const int GwlExStyle = -20;
    private const long WsExTransparent = 0x00000020L;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExLayered = 0x00080000L;
    private const long WsExNoActivate = 0x08000000L;

    /// <summary>Return the title of the currently focused Win32 foreground window, or empty string.</summary>
    public static string GetActiveWindowTitle()
    {
        if (!OperatingSystem.IsWindows()) return string.Empty;
        var hwnd = GetForegroundWindow();
        return hwnd == IntPtr.Zero ? string.Empty : ReadWindowTitle(hwnd);
    }

    /// <summary>
    /// Return a JSON snapshot of the active foreground window:
    /// <c>{"found":true,"pid":1234,"process":"app","title":"...","x":0,"y":0,"width":1920,"height":1080}</c>,
    /// or <c>{"found":false}</c> when no foreground window is available (e.g. headless CI).
    /// </summary>
    public static string GetForegroundWindowInfoJson()
    {
        if (!OperatingSystem.IsWindows())
        {
            return """{"found":false}""";
        }

        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
        {
            return """{"found":false}""";
        }

        _ = GetWindowThreadProcessId(hwnd, out var pid);
        var processName = TryGetProcessName((int)pid);
        var title = ReadWindowTitle(hwnd);
        var hasRect = GetWindowRect(hwnd, out var rect);
        return JsonSerializer.Serialize(new
        {
            found = true,
            pid = (long)pid,
            process = processName,
            title,
            x = hasRect ? rect.Left : 0,
            y = hasRect ? rect.Top : 0,
            width = hasRect ? Math.Max(0, rect.Right - rect.Left) : 0,
            height = hasRect ? Math.Max(0, rect.Bottom - rect.Top) : 0,
        });
    }

    /// <summary>
    /// Locate the first visible main window for <paramref name="processName"/> (with or without
    /// <c>.exe</c>) and return its screen bounds as JSON, or <c>{"found":false}</c>.
    /// Useful for snapping a companion HUD overlay to a target application window.
    /// </summary>
    public static string GetProcessWindowBoundsJson(string processName)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(processName))
        {
            return """{"found":false}""";
        }

        var normalized = NormalizeProcessName(processName);
        var matches = Process.GetProcessesByName(normalized);
        try
        {
            foreach (var proc in matches)
            {
                var hwnd = proc.MainWindowHandle;
                if (hwnd == IntPtr.Zero) continue;
                if (!GetWindowRect(hwnd, out var rect)) continue;
                var width = rect.Right - rect.Left;
                var height = rect.Bottom - rect.Top;
                if (width <= 0 || height <= 0) continue;

                return JsonSerializer.Serialize(new
                {
                    found = true,
                    pid = (long)proc.Id,
                    process = proc.ProcessName,
                    title = ReadWindowTitle(hwnd),
                    x = rect.Left,
                    y = rect.Top,
                    width,
                    height,
                });
            }
            return """{"found":false}""";
        }
        finally
        {
            foreach (var p in matches)
            {
                p.Dispose();
            }
        }
    }

    /// <summary>Return true if at least one OS process with <paramref name="processName"/> is running.</summary>
    public static bool IsSystemProcessRunning(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        var normalized = NormalizeProcessName(processName);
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

    /// <summary>
    /// Configure an existing Win32 window handle (WPF <c>WindowInteropHelper.Handle</c> or
    /// WinUI 3 <c>WindowNative.GetWindowHandle</c>) as a non-activating overlay HUD, optionally
    /// enabling click-through mouse pass-through (<c>WS_EX_TRANSPARENT | WS_EX_LAYERED</c>).
    /// </summary>
    public static bool ConfigureOverlayWindow(IntPtr hwnd, bool clickThrough, bool hideFromAltTab = true)
    {
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero) return false;
        var current = GetWindowLongPtrW(hwnd, GwlExStyle).ToInt64();
        var next = current | WsExNoActivate;
        if (hideFromAltTab) next |= WsExToolWindow;
        if (clickThrough)
        {
            next |= WsExTransparent | WsExLayered;
        }
        else
        {
            next &= ~WsExTransparent;
        }
        _ = SetWindowLongPtrW(hwnd, GwlExStyle, new IntPtr(next));
        return true;
    }

    private static string NormalizeProcessName(string processName)
    {
        var normalized = processName.Trim();
        if (normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[..^4];
        }
        return normalized;
    }

    private static string TryGetProcessName(int pid)
    {
        if (pid <= 0) return string.Empty;
        try
        {
            using var proc = Process.GetProcessById(pid);
            return proc.ProcessName;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string ReadWindowTitle(IntPtr hwnd)
    {
        var length = GetWindowTextLengthW(hwnd);
        if (length <= 0) return string.Empty;
        var buffer = new char[length + 1];
        var copied = GetWindowTextW(hwnd, buffer, buffer.Length);
        return copied > 0 ? new string(buffer, 0, copied) : string.Empty;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect lpRect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetWindowTextLengthW(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetWindowTextW(IntPtr hWnd, [Out] char[] lpString, int nMaxCount);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
}
