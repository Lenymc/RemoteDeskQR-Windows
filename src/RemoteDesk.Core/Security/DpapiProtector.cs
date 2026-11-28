using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace RemoteDesk.Core.Security;

/// <summary>
/// 基于 Windows DPAPI（CryptProtectData）的本地加密，用于在 profiles.json 中保存密码。
/// 密文与当前 Windows 用户账户 + 机器绑定，拷贝到其他机器/账户无法解密。
/// </summary>
public static class DpapiProtector
{
    private const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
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
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    /// <summary>加密为 Base64 字符串；空字符串返回空字符串。</summary>
    public static string Protect(string? plainText)
    {
        if (string.IsNullOrEmpty(plainText))
        {
            return string.Empty;
        }

        var bytes = Encoding.UTF8.GetBytes(plainText);
        var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var input = new DATA_BLOB { cbData = bytes.Length, pbData = pinned.AddrOfPinnedObject() };
            if (!CryptProtectData(ref input, "RemoteDesk", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    CRYPTPROTECT_UI_FORBIDDEN, out var output))
            {
                throw new CryptographicException(
                    $"DPAPI 加密失败，Win32 错误码 {Marshal.GetLastWin32Error()}");
            }

            try
            {
                var cipher = new byte[output.cbData];
                Marshal.Copy(output.pbData, cipher, 0, output.cbData);
                return Convert.ToBase64String(cipher);
            }
            finally
            {
                if (output.pbData != IntPtr.Zero)
                {
                    LocalFree(output.pbData);
                }
            }
        }
        finally
        {
            pinned.Free();
            Array.Clear(bytes);
        }
    }

    /// <summary>解密 Base64 密文；失败或为空时返回空字符串（不抛异常，避免坏配置导致整个列表打不开）。</summary>
    public static string Unprotect(string? cipherBase64)
    {
        if (string.IsNullOrEmpty(cipherBase64))
        {
            return string.Empty;
        }

        byte[] cipher;
        try
        {
            cipher = Convert.FromBase64String(cipherBase64);
        }
        catch (FormatException)
        {
            return string.Empty;
        }

        var pinned = GCHandle.Alloc(cipher, GCHandleType.Pinned);
        try
        {
            var input = new DATA_BLOB { cbData = cipher.Length, pbData = pinned.AddrOfPinnedObject() };
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    CRYPTPROTECT_UI_FORBIDDEN, out var output))
            {
                return string.Empty;
            }

            try
            {
                var plain = new byte[output.cbData];
                Marshal.Copy(output.pbData, plain, 0, output.cbData);
                var text = Encoding.UTF8.GetString(plain);
                Array.Clear(plain);
                return text;
            }
            finally
            {
                if (output.pbData != IntPtr.Zero)
                {
                    LocalFree(output.pbData);
                }
            }
        }
        finally
        {
            pinned.Free();
        }
    }
}
