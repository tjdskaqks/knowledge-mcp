using System.Security.Cryptography;

namespace KnowledgeMcp.Storage;

/// <summary>
/// Monotonic Crockford Base32 ULID generator (zero external dependencies).
/// </summary>
public static class UlidGenerator
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private static readonly Lock Sync = new();
    private static long _lastMs;
    private static readonly byte[] LastRandom = new byte[10];

    public static string NewUlid(DateTimeOffset? timestamp = null)
    {
        var ms = (timestamp ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds();
        if (ms < 0)
        {
            ms = 0;
        }

        Span<byte> rand = stackalloc byte[10];
        lock (Sync)
        {
            if (ms <= _lastMs)
            {
                ms = _lastMs;
                IncrementRandom(LastRandom);
                LastRandom.CopyTo(rand);
            }
            else
            {
                _lastMs = ms;
                RandomNumberGenerator.Fill(LastRandom);
                LastRandom.CopyTo(rand);
            }
        }

        Span<char> chars = stackalloc char[26];

        // Encode 48-bit timestamp (10 Crockford Base32 chars)
        var t = (ulong)ms;
        for (var i = 9; i >= 0; i--)
        {
            chars[i] = Alphabet[(int)(t & 31UL)];
            t >>= 5;
        }

        // Encode 80-bit randomness (16 Crockford Base32 chars)
        chars[10] = Alphabet[(rand[0] & 0xF8) >> 3];
        chars[11] = Alphabet[((rand[0] & 0x07) << 2) | ((rand[1] & 0xC0) >> 6)];
        chars[12] = Alphabet[(rand[1] & 0x3E) >> 1];
        chars[13] = Alphabet[((rand[1] & 0x01) << 4) | ((rand[2] & 0xF0) >> 4)];
        chars[14] = Alphabet[((rand[2] & 0x0F) << 1) | ((rand[3] & 0x80) >> 7)];
        chars[15] = Alphabet[(rand[3] & 0x7C) >> 2];
        chars[16] = Alphabet[((rand[3] & 0x03) << 3) | ((rand[4] & 0xE0) >> 5)];
        chars[17] = Alphabet[rand[4] & 0x1F];
        chars[18] = Alphabet[(rand[5] & 0xF8) >> 3];
        chars[19] = Alphabet[((rand[5] & 0x07) << 2) | ((rand[6] & 0xC0) >> 6)];
        chars[20] = Alphabet[(rand[6] & 0x3E) >> 1];
        chars[21] = Alphabet[((rand[6] & 0x01) << 4) | ((rand[7] & 0xF0) >> 4)];
        chars[22] = Alphabet[((rand[7] & 0x0F) << 1) | ((rand[8] & 0x80) >> 7)];
        chars[23] = Alphabet[(rand[8] & 0x7C) >> 2];
        chars[24] = Alphabet[((rand[8] & 0x03) << 3) | ((rand[9] & 0xE0) >> 5)];
        chars[25] = Alphabet[rand[9] & 0x1F];

        return new string(chars);
    }

    private static void IncrementRandom(byte[] bytes)
    {
        for (var i = bytes.Length - 1; i >= 0; i--)
        {
            if (++bytes[i] != 0)
            {
                return;
            }
        }
    }
}
