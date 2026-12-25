using ArctisAurora.Core.Security;
using System.Security.Cryptography;
using System.Text;

namespace ArctisAurora.Core.Search
{
    // The key each index is sealed under: <folder>/<index id>.key, wrapped by Windows for the current user.
    internal static class IndexKey
    {
        private static readonly byte[] entropy = "Aurora.SearchIndex"u8.ToArray();

        // Whether this machine can keep a key.
        internal static bool CanKeep => UserSeal.CanSeal;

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
            File.WriteAllBytes(PathOf(folder, id), UserSeal.Protect(key, entropy));
            return key;
        }

        // Null when the key is not here or is another person's.
        internal static byte[]? Find(string folder, Guid id)
        {
            string path = PathOf(folder, id);
            if (!File.Exists(path)) return null;
            return UserSeal.TryUnprotect(File.ReadAllBytes(path), entropy, out byte[] key) && key.Length == Cipher.keySize ? key : null;
        }

        internal static void Delete(string folder, Guid id) => File.Delete(PathOf(folder, id));

        private static string PathOf(string folder, Guid id) => Path.Combine(folder, id.ToString("N") + ".key");
    }
}
