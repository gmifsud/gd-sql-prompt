using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace SqlCompanion.History;

/// <summary>
/// Encrypts what history stores. A random key encrypts every value (AES-256-GCM); the key itself is stored protected
/// by Windows for this user account (DPAPI), so the file is unreadable from a backup, another account or another
/// machine. It does not protect against programs running as the same user. Outside Windows (development and tests)
/// the key is stored as is, and the file's permissions are the only protection.
/// </summary>
internal sealed class HistoryProtection
{
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private static readonly byte[] Purpose = Encoding.UTF8.GetBytes("SqlCompanion.History.v1");

    private readonly byte[] _macKey;
    private readonly byte[] _encryptionKey;

    private HistoryProtection(byte[] key)
    {
        _encryptionKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, key, 32, info: "encrypt"u8.ToArray());
        _macKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, key, 32, info: "match"u8.ToArray());
    }

    public static (HistoryProtection Protection, byte[] StoredKey) Create()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        return (new HistoryProtection(key), OperatingSystem.IsWindows() ? ProtectedData.Protect(key, Purpose, DataProtectionScope.CurrentUser) : key);
    }

    /// <exception cref="CryptographicException">The key belongs to another account or machine.</exception>
    public static HistoryProtection Open(byte[] storedKey) =>
        new(OperatingSystem.IsWindows() ? ProtectedData.Unprotect(storedKey, Purpose, DataProtectionScope.CurrentUser) : storedKey);

    public byte[] Encrypt(string text)
    {
        using var buffer = new MemoryStream();
        using (var brotli = new BrotliStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        {
            brotli.Write(Encoding.UTF8.GetBytes(text));
        }

        var plain = buffer.ToArray();
        var result = new byte[NonceSize + plain.Length + TagSize];
        var nonce = result.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(_encryptionKey, TagSize); // not thread-safe, so one per call
        aes.Encrypt(nonce, plain, result.AsSpan(NonceSize, plain.Length), result.AsSpan(NonceSize + plain.Length));
        return result;
    }

    /// <exception cref="CryptographicException">The value was damaged or altered.</exception>
    public string Decrypt(byte[] value)
    {
        if (value.Length < NonceSize + TagSize)
        {
            throw new CryptographicException("The value is too short.");
        }

        var plain = new byte[value.Length - NonceSize - TagSize];
        using var aes = new AesGcm(_encryptionKey, TagSize);
        aes.Decrypt(value.AsSpan(0, NonceSize), value.AsSpan(NonceSize, plain.Length), value.AsSpan(NonceSize + plain.Length), plain);
        using var brotli = new BrotliStream(new MemoryStream(plain), CompressionMode.Decompress);
        using var reader = new StreamReader(brotli, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
        return reader.ReadToEnd();
    }

    /// <summary>A keyed hash, so an address or a text can be found again without being stored in clear.</summary>
    public byte[] Match(string value) => HMACSHA256.HashData(_macKey, Encoding.UTF8.GetBytes(value));
}
