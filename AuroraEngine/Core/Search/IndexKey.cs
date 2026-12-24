using ArctisAurora.Core.Security;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace ArctisAurora.Core.Search
{
    // The key each index is sealed under: <folder>/<index id>.key, wrapped by Windows for the current user.
    internal static class IndexKey
    {
        private static readonly byte[] entropy = "Aurora.SearchIndex"u8.ToArray();

        // Whether this machine can keep a key.
        internal static bool CanKeep => OperatingSystem.IsWindows();

        // Names this person on this machine without saying who they are.
        internal static string Owner()
        {
            byte[] name = Encoding.UTF8.GetBytes($"{Environment.UserDomainName}\\{Environment.UserName}@{Environment.MachineName}");
            return Convert.ToHexStringLower(SHA256.HashData(name).AsSpan(0, 8));
        }

        internal static byte[] Create(string folder, Guid id)
        {
            byte[] key = Cipher.NewKey();
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(PathOf(folder, id), Wrap(key, true));
            return key;
        }

        // Null when the key is not here or is another person's.
        internal static byte[]? Find(string folder, Guid id)
        {
            string path = PathOf(folder, id);
            if (!File.Exists(path)) return null;
            try
            {
                byte[] key = Wrap(File.ReadAllBytes(path), false);
                return key.Length == Cipher.keySize ? key : null;
            }
            catch (Win32Exception)
            {
                return null;
            }
        }

        internal static void Delete(string folder, Guid id) => File.Delete(PathOf(folder, id));

        private static string PathOf(string folder, Guid id) => Path.Combine(folder, id.ToString("N") + ".key");

        #region ---- Windows ----
        private const int CRYPTPROTECT_UI_FORBIDDEN = 1;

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

        private static unsafe byte[] Wrap(byte[] bytes, bool isProtecting)
        {
            fixed (byte* from = bytes)
            fixed (byte* salt = entropy)
            {
                DATA_BLOB input = new DATA_BLOB { cbData = bytes.Length, pbData = (nint)from };
                DATA_BLOB extra = new DATA_BLOB { cbData = entropy.Length, pbData = (nint)salt };
                bool isDone = isProtecting
                    ? CryptProtectData(in input, null, in extra, 0, 0, CRYPTPROTECT_UI_FORBIDDEN, out DATA_BLOB output)
                    : CryptUnprotectData(in input, 0, in extra, 0, 0, CRYPTPROTECT_UI_FORBIDDEN, out output);
                if (!isDone) throw new Win32Exception(Marshal.GetLastWin32Error());

                byte[] result = new byte[output.cbData];
                Marshal.Copy(output.pbData, result, 0, result.Length);
                new Span<byte>((void*)output.pbData, output.cbData).Clear();
                LocalFree(output.pbData);
                return result;
            }
        }
        #endregion
    }
}
