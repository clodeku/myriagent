using System.Security.Cryptography;
using System.Text;
using Myriagent.Core;
using Myriagent.Security;

namespace Myriagent.Platform
{
    /// <summary>
    /// 這個使用者的秘密（Windows 用 DPAPI）：以一把只有自己讀得到的金鑰檔（0600）做 AES-GCM。保護程度和 ~/.ssh 的私鑰一樣——
    /// 不用鑰匙圈：那要跟著 app 的簽章授權，更新或從終端機執行時會跳出詢問，背景執行就卡住
    /// </summary>
    internal static class MacSecrets
    {
        private const int KeyBytes = 32, NonceBytes = 12, TagBytes = 16;

        public const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        private const UnixFileMode PrivateFolder = Private | UnixFileMode.UserExecute;

        /// <summary>金鑰的資料夾：跟著資料根目錄（測試與探針各用各的）</summary>
        public static string Folder => Path.Combine(AppPaths.Root, "keys");

        public static void WritePrivate(string path, byte[] data)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!, PrivateFolder);
            var temp = path + ".tmp";
            File.Delete(temp);
            using (var stream = new FileStream(temp, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = Private }))
            {
                stream.Write(data);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }

        private static readonly object KeyGate = new();
        private static (string Path, byte[] Key)? loaded;

        /// <summary>金鑰：第一次用的時候建立。檔案在、內容卻不對（被截斷、改掉）時不能悄悄換一把——以前存的全部就解不開了，要說出來</summary>
        private static byte[] Key()
        {
            var path = Path.Combine(Folder, "secrets.key");
            lock (KeyGate)
            {
                if (loaded is { } known && known.Path == path && File.Exists(path))
                    return known.Key;
                byte[] key;
                if (File.Exists(path))
                {
                    key = File.ReadAllBytes(path);
                    if (key.Length != KeyBytes)
                        throw new CryptographicException($"金鑰檔的內容不對（{path}）");
                }
                else
                {
                    key = RandomNumberGenerator.GetBytes(KeyBytes);
                    WritePrivate(path, key);
                }
                loaded = (path, key);
                return key;
            }
        }

        public static byte[] Protect(byte[] plain, byte[] entropy)
        {
            var result = new byte[NonceBytes + TagBytes + plain.Length];
            RandomNumberGenerator.Fill(result.AsSpan(0, NonceBytes));
            using var aes = new AesGcm(Key(), TagBytes);
            aes.Encrypt(result.AsSpan(0, NonceBytes), plain, result.AsSpan(NonceBytes + TagBytes), result.AsSpan(NonceBytes, TagBytes), entropy);
            return result;
        }

        public static byte[] Unprotect(byte[] data, byte[] entropy)
        {
            if (data.Length < NonceBytes + TagBytes)
                throw new CryptographicException("資料不完整");
            var plain = new byte[data.Length - NonceBytes - TagBytes];
            using var aes = new AesGcm(Key(), TagBytes);
            aes.Decrypt(data.AsSpan(0, NonceBytes), data.AsSpan(NonceBytes + TagBytes), data.AsSpan(NonceBytes, TagBytes), plain, entropy);
            return plain;
        }
    }
}

namespace System.Security.Cryptography
{
    internal enum DataProtectionScope
    {
        CurrentUser,
    }

    /// <summary>和 Windows 的 DPAPI 同名同用法（DeviceFile、RemoteExecSecretStore 共用同一份程式）</summary>
    internal static class ProtectedData
    {
        public static byte[] Protect(byte[] data, byte[] entropy, DataProtectionScope scope) => Myriagent.Platform.MacSecrets.Protect(data, entropy);

        public static byte[] Unprotect(byte[] data, byte[] entropy, DataProtectionScope scope) => Myriagent.Platform.MacSecrets.Unprotect(data, entropy);
    }
}

namespace Myriagent.Sync
{
    /// <summary>
    /// 這台的裝置金鑰（P-256；Windows 的對應在 Sync/DeviceKey.cs 的 CNG）：私鑰存成只有自己讀得到的 PKCS#8 檔。永遠回報成軟體金鑰
    /// </summary>
    internal sealed class DeviceKey : IDeviceSigner
    {
        public const string NamePrefix = "Myriagent.Device.";

        private readonly ECDsa key;
        private bool disposed;

        private DeviceKey(ECDsa key, string name)
        {
            this.key = key;
            Name = name;
            PublicSpki = P256KeyRules.ExportSpki(key);
        }

        public string Name { get; }

        public string KeyStorage => PairingRules.KeyStorageSoftware;

        public string PublicSpki { get; }

        public static string NewKeyName(string prefix = NamePrefix) => prefix + CrockfordBase32.Encode(RandomNumberGenerator.GetBytes(16));

        private static string PathOf(string keyName) => Path.Combine(Myriagent.Platform.MacSecrets.Folder, Path.GetFileName(keyName) + ".p8");

        public static DeviceKey Create(string keyName, bool tryTpm, Action<string>? log = null)
        {
            if (string.IsNullOrWhiteSpace(keyName))
                throw new ArgumentException("金鑰名稱不可以是空的", nameof(keyName));
            var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            try
            {
                Myriagent.Platform.MacSecrets.WritePrivate(PathOf(keyName), key.ExportPkcs8PrivateKey());
                return new DeviceKey(key, keyName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                key.Dispose();
                throw new CryptographicException("無法建立裝置金鑰", ex);
            }
        }

        public static DeviceKey? Open(string keyName, string keyStorage)
        {
            if (!Exists(keyName, keyStorage))
                return null;
            var key = ECDsa.Create();
            try
            {
                key.ImportPkcs8PrivateKey(File.ReadAllBytes(PathOf(keyName)), out _);
                return new DeviceKey(key, keyName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                key.Dispose();
                throw new CryptographicException("讀不到裝置金鑰", ex);
            }
        }

        public static bool Delete(string keyName, string keyStorage)
        {
            if (!Exists(keyName, keyStorage))
                return false;
            File.Delete(PathOf(keyName));
            return true;
        }

        public static bool Exists(string keyName, string keyStorage)
            => keyStorage == PairingRules.KeyStorageSoftware && !string.IsNullOrWhiteSpace(keyName) && File.Exists(PathOf(keyName));

        public string Sign(ReadOnlySpan<byte> data)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return P256KeyRules.Sign(key, data);
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            key.Dispose();
        }
    }
}
