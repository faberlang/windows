using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Faber.Windows;

/// <summary>
/// Per-user secret storage backed by Windows DPAPI (<c>CryptProtectData</c> / <c>CryptUnprotectData</c>)
/// under <c>%LOCALAPPDATA%\&lt;AppName&gt;\vault\</c>.
/// </summary>
public sealed class FaberWindowsVault
{
    private const uint CryptProtectUiForbidden = 0x01;
    private readonly string _vaultDir;

    public FaberWindowsVault(string vaultDir)
    {
        _vaultDir = vaultDir;
    }

    public bool Set(string service, string account, string secret)
    {
        if (string.IsNullOrEmpty(service) || string.IsNullOrEmpty(account)) return false;
        try
        {
            Directory.CreateDirectory(_vaultDir);
            var plain = Encoding.UTF8.GetBytes(secret);
            var payload = OperatingSystem.IsWindows() ? ProtectDpapi(plain) : plain;
            File.WriteAllBytes(EntryPath(service, account), payload);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public string Get(string service, string account)
    {
        if (string.IsNullOrEmpty(service) || string.IsNullOrEmpty(account)) return string.Empty;
        var path = EntryPath(service, account);
        if (!File.Exists(path)) return string.Empty;
        try
        {
            var payload = File.ReadAllBytes(path);
            var plain = OperatingSystem.IsWindows() ? UnprotectDpapi(payload) : payload;
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return string.Empty;
        }
    }

    public bool Exists(string service, string account)
    {
        if (string.IsNullOrEmpty(service) || string.IsNullOrEmpty(account)) return false;
        return File.Exists(EntryPath(service, account));
    }

    public bool Delete(string service, string account)
    {
        if (string.IsNullOrEmpty(service) || string.IsNullOrEmpty(account)) return false;
        var path = EntryPath(service, account);
        if (!File.Exists(path)) return false;
        try
        {
            File.Delete(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Return the on-disk path for a given service/account pair (hashed to prevent path traversal).</summary>
    internal string EntryPath(string service, string account)
    {
        var keyBytes = Encoding.UTF8.GetBytes($"{service}\0{account}");
        var hash = Convert.ToHexString(SHA256.HashData(keyBytes)).ToLowerInvariant();
        return Path.Combine(_vaultDir, $"{hash}.bin");
    }

    private static byte[] ProtectDpapi(byte[] plain)
    {
        var inHandle = GCHandle.Alloc(plain, GCHandleType.Pinned);
        var outBlob = default(DATA_BLOB);
        try
        {
            var inBlob = new DATA_BLOB
            {
                cbData = (uint)plain.Length,
                pbData = plain.Length > 0 ? inHandle.AddrOfPinnedObject() : IntPtr.Zero,
            };
            if (!CryptProtectData(ref inBlob, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob))
            {
                throw new InvalidOperationException($"CryptProtectData failed (Win32 error {Marshal.GetLastWin32Error()}).");
            }
            var result = new byte[outBlob.cbData];
            if (outBlob.cbData > 0)
            {
                Marshal.Copy(outBlob.pbData, result, 0, (int)outBlob.cbData);
            }
            return result;
        }
        finally
        {
            inHandle.Free();
            if (outBlob.pbData != IntPtr.Zero)
            {
                LocalFree(outBlob.pbData);
            }
        }
    }

    private static byte[] UnprotectDpapi(byte[] cipher)
    {
        var inHandle = GCHandle.Alloc(cipher, GCHandleType.Pinned);
        var outBlob = default(DATA_BLOB);
        try
        {
            var inBlob = new DATA_BLOB
            {
                cbData = (uint)cipher.Length,
                pbData = cipher.Length > 0 ? inHandle.AddrOfPinnedObject() : IntPtr.Zero,
            };
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob))
            {
                throw new InvalidOperationException($"CryptUnprotectData failed (Win32 error {Marshal.GetLastWin32Error()}).");
            }
            var result = new byte[outBlob.cbData];
            if (outBlob.cbData > 0)
            {
                Marshal.Copy(outBlob.pbData, result, 0, (int)outBlob.cbData);
            }
            return result;
        }
        finally
        {
            inHandle.Free();
            if (outBlob.pbData != IntPtr.Zero)
            {
                LocalFree(outBlob.pbData);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public uint cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
