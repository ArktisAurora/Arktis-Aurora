using System.ComponentModel;
using System.Runtime.InteropServices;

namespace ArctisAurora.Core.Security
{
    // Bytes only the current Windows user can open again, on this machine.
    public static class UserSeal
    {
        private const int CRYPTPROTECT_UI_FORBIDDEN = 1;

        // Whether this machine can seal at all.
        public static bool CanSeal => OperatingSystem.IsWindows();

        // The same entropy opens it again.
        public static byte[] Protect(byte[] bytes, byte[] entropy) =>
            TryWrap(bytes, entropy, true, out byte[] output) ? output : throw new Win32Exception(Marshal.GetLastWin32Error());

        // False when the bytes are damaged, another person's or sealed with other entropy.
        public static bool TryUnprotect(byte[] bytes, byte[] entropy, out byte[] output) => TryWrap(bytes, entropy, false, out output);

        private static unsafe bool TryWrap(byte[] bytes, byte[] entropy, bool isProtecting, out byte[] result)
        {
            fixed (byte* from = bytes)
            fixed (byte* salt = entropy)
            {
                DATA_BLOB input = new DATA_BLOB { cbData = bytes.Length, pbData = (nint)from };
                DATA_BLOB extra = new DATA_BLOB { cbData = entropy.Length, pbData = (nint)salt };
                bool isDone = isProtecting
                    ? CryptProtectData(in input, null, in extra, 0, 0, CRYPTPROTECT_UI_FORBIDDEN, out DATA_BLOB output)
                    : CryptUnprotectData(in input, 0, in extra, 0, 0, CRYPTPROTECT_UI_FORBIDDEN, out output);
                if (!isDone)
                {
                    result = Array.Empty<byte>();
                    return false;
                }

                result = new byte[output.cbData];
                Marshal.Copy(output.pbData, result, 0, result.Length);
                new Span<byte>((void*)output.pbData, output.cbData).Clear();
                LocalFree(output.pbData);
                return true;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DATA_BLOB
        {
            public int cbData;
            public nint pbData;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(in DATA_BLOB input, string? description, in DATA_BLOB entropy, nint reserved, nint prompt, int flags, out DATA_BLOB output);

        [DllImport("crypt32.dll", SetLastError = true)]
        private static extern bool CryptUnprotectData(in DATA_BLOB input, nint description, in DATA_BLOB entropy, nint reserved, nint prompt, int flags, out DATA_BLOB output);

        [DllImport("kernel32.dll")]
        private static extern nint LocalFree(nint memory);
    }
}
