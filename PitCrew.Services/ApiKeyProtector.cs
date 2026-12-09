using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace PitCrewSharp.Services;

/// <summary>
/// Encrypts/decrypts API keys using Windows DPAPI (current user scope).
/// Encrypted data is returned as a Base64 string suitable for JSON storage.
/// Backward compatible: plain-text keys from old settings files are returned as-is.
///
/// Outside Windows (the Linux build, Docs/LINUX-SUPPORT.md) there is no DPAPI: see <see cref="LocalKey"/>.
/// </summary>
public static class ApiKeyProtector
{
    private static readonly byte[] Entropy =
        Encoding.UTF8.GetBytes("PitCrew.AiSettings.v1");

    public static string Protect(string plainText)
    {
        if (string.IsNullOrEmpty(plainText)) return "";
        var data = Encoding.UTF8.GetBytes(plainText);
        if (!OperatingSystem.IsWindows()) return LocalKey.Protect(data);
        var encrypted = ProtectedData.Protect(data, Entropy,
            DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(encrypted);
    }

    public static string Unprotect(string base64Cipher)
    {
        if (string.IsNullOrEmpty(base64Cipher)) return "";
        if (!OperatingSystem.IsWindows()) return LocalKey.Unprotect(base64Cipher);
        try
        {
            var encrypted = Convert.FromBase64String(base64Cipher);
            var decrypted = ProtectedData.Unprotect(encrypted, Entropy,
                DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(decrypted);
        }
        catch (CryptographicException)
        {
            // Plain-text key from before encryption was added
            return base64Cipher;
        }
        catch (FormatException)
        {
            // Not valid Base64 — plain text leftover from old format
            return base64Cipher;
        }
    }

    /// <summary>
    /// AES-GCM with a key of this user's own: 32 random bytes, made the first time a key is saved, in a file only this user
    /// may read (0600) next to the app's data. That is what DPAPI's "current user" comes down to on one PC: another account
    /// can't read the keys, a copy of the settings file alone is useless. Saved keys start with <see cref="Prefix"/>, so a
    /// key typed in plain text (older settings) is still told apart. When the key file is gone, the saved keys can't be read
    /// back and have to be entered again.
    /// </summary>
    [UnsupportedOSPlatform("windows")]
    private static class LocalKey
    {
        private const string Prefix = "aes1:";
        private const int NonceSize = 12;
        private const int TagSize = 16;
        private static readonly object Gate = new();

        private static string KeyPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew", "api-keys.key");

        public static string Protect(byte[] data) => Protect(data, KeyPath);

        public static string Unprotect(string text) => Unprotect(text, KeyPath);

        // The key file as a parameter: a test can use a folder of its own.
        internal static string Protect(byte[] data, string keyPath)
        {
            var key = Load(keyPath, create: true)!;
            var nonce = RandomNumberGenerator.GetBytes(NonceSize);
            var sealedData = new byte[NonceSize + TagSize + data.Length];
            nonce.CopyTo(sealedData, 0);
            using (var aes = new AesGcm(key, TagSize))
                aes.Encrypt(nonce, data, sealedData.AsSpan(NonceSize + TagSize), sealedData.AsSpan(NonceSize, TagSize), Entropy);
            return Prefix + Convert.ToBase64String(sealedData);
        }

        internal static string Unprotect(string text, string keyPath)
        {
            if (!text.StartsWith(Prefix, StringComparison.Ordinal)) return text;
            try
            {
                var sealedData = Convert.FromBase64String(text[Prefix.Length..]);
                var key = Load(keyPath, create: false);
                if (key == null || sealedData.Length < NonceSize + TagSize) return "";
                var plain = new byte[sealedData.Length - NonceSize - TagSize];
                using (var aes = new AesGcm(key, TagSize))
                    aes.Decrypt(sealedData.AsSpan(0, NonceSize), sealedData.AsSpan(NonceSize + TagSize),
                        sealedData.AsSpan(NonceSize, TagSize), plain, Entropy);
                return Encoding.UTF8.GetString(plain);
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException or IOException or UnauthorizedAccessException)
            {
                return "";
            }
        }

        private static byte[]? Load(string path, bool create)
        {
            lock (Gate)
            {
                path = Path.GetFullPath(path);
                // File.Move(overwrite:false) is not an interprocess create-if-absent primitive on every Unix filesystem.
                // Serialize the complete publish/read operation, including independent desktop processes.
                var name = "PitCrew.ApiKey." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
                using var processLock = new Mutex(false, name);
                bool acquired;
                try { acquired = processLock.WaitOne(TimeSpan.FromSeconds(30)); }
                catch (AbandonedMutexException) { acquired = true; }
                if (!acquired) throw new CryptographicException("The PitCrew encryption key is busy");
                try { return LoadLocked(path, create); }
                finally { processLock.ReleaseMutex(); }
            }
        }

        private static byte[]? LoadLocked(string path, bool create)
        {
                if (File.Exists(path)) return ReadExisting(path);
                if (!create) return null;
                var directory = Path.GetDirectoryName(path)!;
                bool newDirectory = !Directory.Exists(directory);
                Directory.CreateDirectory(directory);
                if (newDirectory) File.SetUnixFileMode(directory,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                // Publish a complete key atomically. Another process must never see a half-written key or overwrite it.
                var temporary = Path.Combine(directory, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    var key = RandomNumberGenerator.GetBytes(32);
                    using (var file = new FileStream(temporary, new FileStreamOptions
                           {
                               Mode = FileMode.CreateNew,
                               Access = FileAccess.Write,
                               Share = FileShare.None,
                               UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                           }))
                    {
                        file.Write(key);
                        file.Flush(flushToDisk: true);
                    }
                    try { File.Move(temporary, path, overwrite: false); }
                    catch (IOException) when (File.Exists(path)) { return ReadExisting(path); }
                    return key;
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        private static byte[] ReadExisting(string path)
        {
            if (new FileInfo(path).LinkTarget != null)
                throw new CryptographicException("The PitCrew encryption key must be a regular private file");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var key = File.ReadAllBytes(path);
            if (key.Length != 32)
                throw new CryptographicException("The existing PitCrew encryption key is damaged; it was not replaced");
            return key;
        }
    }
}
