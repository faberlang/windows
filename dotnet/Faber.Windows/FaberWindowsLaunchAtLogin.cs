using System.Runtime.InteropServices;
using System.Text;

namespace Faber.Windows;

/// <summary>
/// Per-user Windows startup registration via <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c>
/// using direct <c>advapi32.dll</c> P/Invoke (zero extra NuGet dependencies).
/// </summary>
public static class FaberWindowsLaunchAtLogin
{
    private static readonly IntPtr HkeyCurrentUser = unchecked((IntPtr)0x80000001);
    private const string RunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const uint KeyQueryValue = 0x0001;
    private const uint KeySetValue = 0x0002;
    private const uint RegSz = 1;

    public static bool IsEnabled(string appName)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(appName)) return false;
        if (RegOpenKeyExW(HkeyCurrentUser, RunSubKey, 0, KeyQueryValue, out var hKey) != 0) return false;
        try
        {
            uint size = 0;
            return RegQueryValueExW(hKey, appName, IntPtr.Zero, out var type, IntPtr.Zero, ref size) == 0
                && type == RegSz
                && size > 2;
        }
        finally
        {
            RegCloseKey(hKey);
        }
    }

    public static bool SetEnabled(string appName, bool enabled, string? executablePath = null)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(appName)) return false;
        if (RegOpenKeyExW(HkeyCurrentUser, RunSubKey, 0, KeySetValue, out var hKey) != 0) return false;
        try
        {
            if (!enabled)
            {
                var rc = RegDeleteValueW(hKey, appName);
                // ERROR_SUCCESS (0) or ERROR_FILE_NOT_FOUND (2) both mean disabled.
                return rc == 0 || rc == 2;
            }
            var exe = executablePath ?? Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe)) return false;
            var value = $"\"{exe}\"";
            var bytes = Encoding.Unicode.GetBytes(value + "\0");
            return RegSetValueExW(hKey, appName, 0, RegSz, bytes, (uint)bytes.Length) == 0;
        }
        finally
        {
            RegCloseKey(hKey);
        }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyExW(IntPtr hKey, string lpSubKey, uint ulOptions, uint samDesired, out IntPtr phkResult);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegQueryValueExW(IntPtr hKey, string lpValueName, IntPtr lpReserved, out uint lpType, IntPtr lpData, ref uint lpcbData);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegSetValueExW(IntPtr hKey, string lpValueName, uint reserved, uint dwType, byte[] lpData, uint cbData);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegDeleteValueW(IntPtr hKey, string lpValueName);

    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(IntPtr hKey);
}
