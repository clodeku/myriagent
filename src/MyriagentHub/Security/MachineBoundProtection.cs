using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace MyriagentHub.Security;

/// <summary>
/// Mac 上祕密檔的加密（Windows 是 DPAPI LocalMachine）：AES-256-GCM，金鑰由這台電腦的硬體識別碼（<c>gethostuuid</c>）與用途推得（HKDF-SHA256）。
/// 和 DPAPI LocalMachine 一樣的性質：檔案被複製到別台電腦（備份、換機）解不開，同一台電腦上讀得到檔案的程式才解得開——
/// 真正擋住別的帳號的是檔案權限（只有服務帳號與 root 讀得到，<see cref="SecretFiles"/>）。
/// 服務帳號沒有登入過、沒有自己的鑰匙圈，系統鑰匙圈要 root 才寫得進去，所以不用鑰匙圈
/// </summary>
internal static class MachineBoundProtection
{
    private const int NonceBytes = 12;
    private const int TagBytes = 16;

    /// <summary>格式標記：之後換做法時認得出舊檔</summary>
    private static ReadOnlySpan<byte> Magic => "MHS1"u8;

    public static byte[] Protect(byte[] data, string purpose) => Protect(data, purpose, HostUuid());

    public static byte[] Unprotect(byte[] data, string purpose) => Unprotect(data, purpose, HostUuid());

    internal static byte[] Protect(byte[] data, string purpose, byte[] machine)
    {
        var output = new byte[Magic.Length + NonceBytes + TagBytes + data.Length];
        Magic.CopyTo(output);
        var nonce = output.AsSpan(Magic.Length, NonceBytes);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(DeriveKey(machine, purpose), TagBytes);
        aes.Encrypt(nonce, data, output.AsSpan(Magic.Length + NonceBytes + TagBytes), output.AsSpan(Magic.Length + NonceBytes, TagBytes), Magic);
        return output;
    }

    /// <summary>解不開（別台電腦的、用途不對、被改過）丟 <see cref="CryptographicException"/>，同 DPAPI</summary>
    internal static byte[] Unprotect(byte[] data, string purpose, byte[] machine)
    {
        var header = Magic.Length + NonceBytes + TagBytes;
        if (data.Length < header || !data.AsSpan(0, Magic.Length).SequenceEqual(Magic))
            throw new CryptographicException("祕密檔的格式不對");
        var plain = new byte[data.Length - header];
        using var aes = new AesGcm(DeriveKey(machine, purpose), TagBytes);
        aes.Decrypt(data.AsSpan(Magic.Length, NonceBytes), data.AsSpan(header), data.AsSpan(Magic.Length + NonceBytes, TagBytes), plain, Magic);
        return plain;
    }

    private static byte[] DeriveKey(byte[] machine, string purpose) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, machine, 32, "MyriagentHub/secret-files/v1"u8.ToArray(), Encoding.UTF8.GetBytes(purpose));

    private static byte[] HostUuid()
    {
        var id = new byte[16];
        var wait = new TimeSpec { Seconds = 5 };
        if (gethostuuid(id, ref wait) != 0 || id.All(b => b == 0))
            throw new CryptographicException("讀不到這台電腦的硬體識別碼");
        return id;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TimeSpec
    {
        public long Seconds;
        public long Nanoseconds;
    }

    [DllImport("libSystem.dylib", SetLastError = true)]
    private static extern int gethostuuid([Out] byte[] id, ref TimeSpec wait);
}
