using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace DeskMateAssistant.Configuration;

internal static class WindowsSecretProtector
{
    private const uint CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob { public int Length; public IntPtr Data; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref DataBlob input, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    public static string Protect(string value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var input = CreateBlob(Encoding.UTF8.GetBytes(value));
        try
        {
            if (!CryptProtectData(ref input, "DeskMate Assistant service credential", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out var output))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try { return Convert.ToBase64String(Copy(output)); }
            finally { FreeOutput(output); }
        }
        finally { FreeInput(input); }
    }

    public static string Unprotect(string value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var input = CreateBlob(Convert.FromBase64String(value));
        try
        {
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out var output))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try { return Encoding.UTF8.GetString(Copy(output)); }
            finally { FreeOutput(output); }
        }
        finally { FreeInput(input); }
    }

    private static DataBlob CreateBlob(byte[] bytes)
    {
        var pointer = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, pointer, bytes.Length);
        return new DataBlob { Length = bytes.Length, Data = pointer };
    }

    private static byte[] Copy(DataBlob blob)
    {
        var bytes = new byte[blob.Length];
        Marshal.Copy(blob.Data, bytes, 0, blob.Length);
        return bytes;
    }

    private static void FreeInput(DataBlob blob) { if (blob.Data != IntPtr.Zero) Marshal.FreeHGlobal(blob.Data); }
    private static void FreeOutput(DataBlob blob) { if (blob.Data != IntPtr.Zero) LocalFree(blob.Data); }
}
