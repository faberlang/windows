using System.Globalization;
using System.Runtime.InteropServices;

namespace Faber.Windows;

/// <summary>
/// Win32 global hotkey registration (<c>RegisterHotKey</c>), live key/modifier polling
/// (<c>GetAsyncKeyState</c>), and synthetic <c>Ctrl+V</c> paste injection (<c>SendInput</c>).
/// </summary>
public static class FaberWindowsInput
{
    public const uint ModAlt = 0x0001;
    public const uint ModControl = 0x0002;
    public const uint ModShift = 0x0004;
    public const uint ModWin = 0x0008;
    public const uint ModNoRepeat = 0x4000;

    public const int VkControl = 0x11;
    public const int VkLControl = 0xA2;
    public const int VkRControl = 0xA3;
    public const int VkShift = 0x10;
    public const int VkLShift = 0xA0;
    public const int VkRShift = 0xA1;
    public const int VkMenu = 0x12; // Alt
    public const int VkLMenu = 0xA4;
    public const int VkRMenu = 0xA5;
    public const int VkLWin = 0x5B;
    public const int VkRWin = 0x5C;
    public const int VkV = 0x56;

    /// <summary>Parse a human-readable hotkey chord like <c>"Ctrl+Shift+Space"</c> into Win32 modifiers + VK.</summary>
    public static bool TryParseChord(string chord, out uint modifiers, out uint virtualKey)
    {
        modifiers = ModNoRepeat;
        virtualKey = 0;
        if (string.IsNullOrWhiteSpace(chord)) return false;

        var parts = chord.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var raw in parts)
        {
            var token = raw.ToUpperInvariant();
            switch (token)
            {
                case "CTRL" or "CONTROL": modifiers |= ModControl; break;
                case "ALT" or "OPTION": modifiers |= ModAlt; break;
                case "SHIFT": modifiers |= ModShift; break;
                case "WIN" or "SUPER" or "META" or "CMD": modifiers |= ModWin; break;
                case "SPACE": virtualKey = 0x20; break;
                case "ENTER" or "RETURN": virtualKey = 0x0D; break;
                case "TAB": virtualKey = 0x09; break;
                case "ESC" or "ESCAPE": virtualKey = 0x1B; break;
                case "BACKSPACE": virtualKey = 0x08; break;
                case "DELETE" or "DEL": virtualKey = 0x2E; break;
                case "UP": virtualKey = 0x26; break;
                case "DOWN": virtualKey = 0x28; break;
                case "LEFT": virtualKey = 0x25; break;
                case "RIGHT": virtualKey = 0x27; break;
                default:
                    if (token.Length == 1 && token[0] is >= 'A' and <= 'Z' or >= '0' and <= '9')
                    {
                        virtualKey = token[0];
                    }
                    else if (token.StartsWith('F') && int.TryParse(token[1..], CultureInfo.InvariantCulture, out var fn) && fn is >= 1 and <= 24)
                    {
                        virtualKey = (uint)(0x6F + fn);
                    }
                    else
                    {
                        return false;
                    }
                    break;
            }
        }
        return virtualKey != 0;
    }

    public static bool RegisterGlobalHotKey(IntPtr hwnd, int id, uint modifiers, uint vk)
        => OperatingSystem.IsWindows() && RegisterHotKey(hwnd, id, modifiers, vk);

    public static bool UnregisterGlobalHotKey(IntPtr hwnd, int id)
        => OperatingSystem.IsWindows() && UnregisterHotKey(hwnd, id);

    /// <summary>Return true if the given Win32 virtual key is currently pressed.</summary>
    public static bool IsVirtualKeyDown(int vk)
        => OperatingSystem.IsWindows() && (GetAsyncKeyState(vk) & 0x8000) != 0;

    /// <summary>
    /// Return a bitmask of currently held modifier keys:
    /// bit 0 = Shift, bit 1 = Ctrl, bit 2 = Alt, bit 3 = Win, bit 4 = Right Alt, bit 5 = Right Ctrl.
    /// </summary>
    public static long ModifierBitmask()
    {
        if (!OperatingSystem.IsWindows()) return 0;
        long mask = 0;
        if (IsVirtualKeyDown(VkShift)) mask |= 1L << 0;
        if (IsVirtualKeyDown(VkControl)) mask |= 1L << 1;
        if (IsVirtualKeyDown(VkMenu)) mask |= 1L << 2;
        if (IsVirtualKeyDown(VkLWin) || IsVirtualKeyDown(VkRWin)) mask |= 1L << 3;
        if (IsVirtualKeyDown(VkRMenu)) mask |= 1L << 4;
        if (IsVirtualKeyDown(VkRControl)) mask |= 1L << 5;
        return mask;
    }

    /// <summary>Synthesize a <c>Ctrl+V</c> paste chord into the focused Windows application via <c>SendInput</c>.</summary>
    public static bool SendCtrlV()
    {
        if (!OperatingSystem.IsWindows()) return false;
        var inputs = new INPUT[4];
        inputs[0] = KeyInput((ushort)VkControl, 0);
        inputs[1] = KeyInput((ushort)VkV, 0);
        inputs[2] = KeyInput((ushort)VkV, KeyeventfKeyup);
        inputs[3] = KeyInput((ushort)VkControl, KeyeventfKeyup);
        var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        return sent == inputs.Length;
    }

    private const uint InputKeyboard = 1;
    private const uint KeyeventfKeyup = 0x0002;

    private static INPUT KeyInput(ushort vk, uint flags) => new()
    {
        type = InputKeyboard,
        u = new INPUTUNION
        {
            ki = new KEYBDINPUT { wVk = vk, wScan = 0, dwFlags = flags, time = 0, dwExtraInfo = IntPtr.Zero },
        },
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public INPUTUNION u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, [In] INPUT[] pInputs, int cbSize);
}
