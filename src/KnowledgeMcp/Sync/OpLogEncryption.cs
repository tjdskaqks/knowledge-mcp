using System.Security.Cryptography;
using System.Text;

namespace KnowledgeMcp.Sync;

/// <summary>
/// Optional passphrase-based AEAD encryption (AES-256-GCM + PBKDF2-SHA256) for Op-Log JSONL lines.
/// Uses .NET BCL cryptography only (zero external dependencies). Default OFF.
/// Envelope format: "ENC1:&lt;base64(16B salt || 12B nonce || 16B tag || ciphertext)&gt;".
/// </summary>
public static class OpLogEncryption
{
    public const string EnvelopePrefix = "ENC1:";
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;
    private const int Pbkdf2Iterations = 100_000;

    public static bool IsEncryptedLine(string line)
        => !string.IsNullOrEmpty(line) && line.StartsWith(EnvelopePrefix, StringComparison.Ordinal);

    public static string EncryptLine(string plaintextJson, string passphrase)
    {
        if (string.IsNullOrEmpty(passphrase))
        {
            throw new ArgumentException("Passphrase must not be empty.", nameof(passphrase));
        }

        var plaintext = Encoding.UTF8.GetBytes(plaintextJson);
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var tag = new byte[TagSize];
        var ciphertext = new byte[plaintext.Length];
        var key = DeriveKey(passphrase, salt);

        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Encrypt(nonce, plaintext, ciphertext, tag);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }

        var payload = new byte[SaltSize + NonceSize + TagSize + ciphertext.Length];
        Buffer.BlockCopy(salt, 0, payload, 0, SaltSize);
        Buffer.BlockCopy(nonce, 0, payload, SaltSize, NonceSize);
        Buffer.BlockCopy(tag, 0, payload, SaltSize + NonceSize, TagSize);
        Buffer.BlockCopy(ciphertext, 0, payload, SaltSize + NonceSize + TagSize, ciphertext.Length);

        return EnvelopePrefix + Convert.ToBase64String(payload);
    }

    public static bool TryDecryptLine(string line, string? passphrase, out string plaintextJson)
    {
        plaintextJson = string.Empty;
        if (!IsEncryptedLine(line) || string.IsNullOrEmpty(passphrase))
        {
            return false;
        }

        byte[] payload;
        try
        {
            payload = Convert.FromBase64String(line[EnvelopePrefix.Length..]);
        }
        catch (FormatException)
        {
            return false;
        }

        const int headerSize = SaltSize + NonceSize + TagSize;
        if (payload.Length < headerSize)
        {
            return false;
        }

        var salt = payload.AsSpan(0, SaltSize);
        var nonce = payload.AsSpan(SaltSize, NonceSize);
        var tag = payload.AsSpan(SaltSize + NonceSize, TagSize);
        var ciphertext = payload.AsSpan(headerSize);
        var plaintext = new byte[ciphertext.Length];
        var key = DeriveKey(passphrase, salt);

        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, ciphertext, tag, plaintext);
            plaintextJson = Encoding.UTF8.GetString(plaintext);
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static byte[] DeriveKey(string passphrase, ReadOnlySpan<byte> salt)
        => Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(passphrase),
            salt,
            Pbkdf2Iterations,
            HashAlgorithmName.SHA256,
            KeySize);
}
