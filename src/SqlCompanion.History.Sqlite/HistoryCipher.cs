using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace SqlCompanion.History;

/// <summary>Wraps the history key so that only the current user can unlock it.</summary>
public interface IKeyProtector
{
    byte[] Protect(byte[] key);

    /// <exception cref="CryptographicException">The key belongs to another user, or their credentials were reset.</exception>
    byte[] Unprotect(byte[] wrapped);
}

public static class KeyProtector
{
    /// <summary>Windows DPAPI for the signed-in user; null elsewhere, where history therefore stays off.</summary>
    public static IKeyProtector? ForCurrentUser() => OperatingSystem.IsWindows() ? new DpapiProtector() : null;

    [SupportedOSPlatform("windows")]
    private sealed class DpapiProtector : IKeyProtector
    {
        /// <summary>Not a secret: keeps another program's DPAPI data from being taken for this key.</summary>
        private static readonly byte[] Purpose = "SqlCompanion history key v1"u8.ToArray();

        public byte[] Protect(byte[] key) => ProtectedData.Protect(key, Purpose, DataProtectionScope.CurrentUser);

        public byte[] Unprotect(byte[] wrapped) => ProtectedData.Unprotect(wrapped, Purpose, DataProtectionScope.CurrentUser);
    }
}

/// <summary>
/// Encrypts history rows: AES-256-GCM with a fresh nonce, bound to the row (<c>context</c>), so a row that was changed
/// or moved does not decrypt. Longer text is compressed first. Safe for use by several threads.
/// </summary>
internal sealed class HistoryCipher
{
    public const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    /// <summary>Below this many bytes, starting a decompressor costs more than the space it saves.</summary>
    private const int CompressFrom = 512;

    /// <summary>Before the content, encrypted with it: the text's length in bytes when compressed, else 0.</summary>
    private const int LengthSize = sizeof(int);

    private readonly byte[] _encryptionKey;
    private readonly byte[] _macKey;

    /// <summary>Idle instances, one per thread at most: preparing one costs more than decrypting a typical row.</summary>
    private readonly ConcurrentBag<AesGcm> _idle = [];

    public HistoryCipher(byte[] key)
    {
        _encryptionKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, key, KeySize, info: "encrypt"u8.ToArray());
        _macKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, key, KeySize, info: "mac"u8.ToArray());
    }

    /// <summary>Recognises equal text without revealing it: unlike a plain hash, it cannot be compared with guesses.</summary>
    public byte[] Mac(string text) => HMACSHA256.HashData(_macKey, Encoding.UTF8.GetBytes(text));

    public byte[] Encrypt(string text, ReadOnlySpan<byte> context)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var isCompressed = bytes.Length >= CompressFrom;
        var content = new byte[LengthSize + (isCompressed ? BrotliEncoder.GetMaxCompressedLength(bytes.Length) : bytes.Length)];
        var length = bytes.Length;
        if (!isCompressed)
        {
            bytes.CopyTo(content.AsSpan(LengthSize));
        }
        else if (BrotliEncoder.TryCompress(bytes, content.AsSpan(LengthSize), out length, quality: 1, window: 22))
        {
            BinaryPrimitives.WriteInt32LittleEndian(content, bytes.Length);
        }
        else
        {
            throw new InvalidOperationException("The compression buffer is too small."); // it has the documented maximum
        }

        var plain = content.AsSpan(0, LengthSize + length);
        var row = new byte[NonceSize + TagSize + plain.Length];
        RandomNumberGenerator.Fill(row.AsSpan(0, NonceSize));
        var aes = Rent();
        aes.Encrypt(row.AsSpan(0, NonceSize), plain, row.AsSpan(NonceSize + TagSize), row.AsSpan(NonceSize, TagSize), context);
        _idle.Add(aes);
        return row;
    }

    /// <summary>
    /// What <paramref name="select"/> takes from the text; null also when the row was changed, moved, or written with
    /// another key. The text is in a reused buffer: a search reads hundreds of megabytes to keep a few lines.
    /// </summary>
    public string? Decrypt(byte[] row, ReadOnlySpan<byte> context, Func<ReadOnlySpan<char>, string?> select)
    {
        var length = row.Length - NonceSize - TagSize;
        if (length < LengthSize)
        {
            return null;
        }

        var plain = ArrayPool<byte>.Shared.Rent(length);
        byte[]? expanded = null;
        char[]? text = null;
        var aes = Rent();
        try
        {
            aes.Decrypt(row.AsSpan(0, NonceSize), row.AsSpan(NonceSize + TagSize), row.AsSpan(NonceSize, TagSize), plain.AsSpan(0, length), context);
            var content = plain.AsSpan(LengthSize, length - LengthSize);
            var size = BinaryPrimitives.ReadInt32LittleEndian(plain);
            if (size > 0)
            {
                expanded = ArrayPool<byte>.Shared.Rent(size);
                if (!BrotliDecoder.TryDecompress(content, expanded, out var written) || written != size)
                {
                    return null;
                }

                content = expanded.AsSpan(0, size);
            }

            text = ArrayPool<char>.Shared.Rent(content.Length); // never more characters than bytes
            return select(text.AsSpan(0, Encoding.UTF8.GetChars(content, text)));
        }
        catch (AuthenticationTagMismatchException)
        {
            return null;
        }
        finally
        {
            _idle.Add(aes);
            Return(ArrayPool<byte>.Shared, plain);
            Return(ArrayPool<byte>.Shared, expanded);
            Return(ArrayPool<char>.Shared, text);
        }
    }

    /// <summary>Cleared, so no query text stays in memory others will use.</summary>
    private static void Return<T>(ArrayPool<T> pool, T[]? buffer)
    {
        if (buffer is not null)
        {
            pool.Return(buffer, clearArray: true);
        }
    }

    private AesGcm Rent() => _idle.TryTake(out var aes) ? aes : new AesGcm(_encryptionKey, TagSize);
}
