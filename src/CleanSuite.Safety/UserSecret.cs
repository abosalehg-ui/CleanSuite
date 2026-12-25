using System.Runtime.InteropServices;

namespace CleanSuite.Safety;

/// <summary>Encrypts small data so that only the signed-in Windows user can decrypt it (DPAPI: CryptProtectData).</summary>
internal static class UserSecret
{
    private const int UiForbidden = 0x1;

    public static byte[]? Protect(byte[] data) => Run(data, protect: true);

    /// <summary>The data, or null when it was encrypted for another user or is damaged.</summary>
    public static byte[]? Unprotect(byte[] data) => Run(data, protect: false);

    private static byte[]? Run(byte[] data, bool protect)
    {
        if (data.Length == 0) return null;
        var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
        var result = default(Blob);
        try
        {
            var input = new Blob { Length = data.Length, Data = pin.AddrOfPinnedObject() };
            bool ok = protect
                ? CryptProtectData(ref input, "CleanSuite", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, out result)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, out result);
            if (!ok || result.Data == IntPtr.Zero) return null;
            var bytes = new byte[result.Length];
            Marshal.Copy(result.Data, bytes, 0, bytes.Length);
            return bytes;
        }
        finally
        {
            pin.Free();
            if (result.Data != IntPtr.Zero) LocalFree(result.Data);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob
    {
        public int Length;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CryptProtectData(ref Blob input, string description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
