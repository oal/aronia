using System.Security.Cryptography;

namespace Aronia.Query;

/// <summary>
/// How the Query API's cursors are written: encrypted and authenticated (AES-GCM) under keys derived from the cursor key, so a cursor
/// says nothing about the row it stands at. It can be passed on, in a page's link for one, to readers who don't see that row.
/// The nonce is a keyed hash of what is sealed, so the same position is the same cursor on every replica: answers stay
/// cacheable, and compare equal.
/// </summary>
internal static class CursorSeal
{
    private const int NonceLength = 12;
    private const int TagLength = 16;

    public static string Seal(ReadOnlySpan<byte> body, byte[] key)
    {
        var bytes = new byte[NonceLength + body.Length + TagLength];
        var nonce = bytes.AsSpan(0, NonceLength);
        HMACSHA256.HashData(Derived(key, "aronia cursor nonce v1"u8), body).AsSpan(0, NonceLength).CopyTo(nonce);
        using var aes = new AesGcm(Derived(key, "aronia cursor seal v1"u8), TagLength);
        aes.Encrypt(nonce, body, bytes.AsSpan(NonceLength, body.Length), bytes.AsSpan(NonceLength + body.Length));
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>What was sealed; null when it wasn't sealed with this key. Throws <see cref="FormatException"/> on text that is no cursor.</summary>
    public static byte[]? Open(string cursor, byte[] key)
    {
        var padded = cursor.Replace('-', '+').Replace('_', '/');
        var bytes = Convert.FromBase64String(padded + new string('=', (4 - padded.Length % 4) % 4));
        if (bytes.Length < NonceLength + TagLength)
        {
            throw new FormatException();
        }
        var body = new byte[bytes.Length - NonceLength - TagLength];
        using var aes = new AesGcm(Derived(key, "aronia cursor seal v1"u8), TagLength);
        try
        {
            aes.Decrypt(bytes.AsSpan(0, NonceLength), bytes.AsSpan(NonceLength, body.Length), bytes.AsSpan(NonceLength + body.Length), body);
        }
        catch (AuthenticationTagMismatchException)
        {
            return null;
        }
        return body;
    }

    private static byte[] Derived(byte[] key, ReadOnlySpan<byte> purpose) => HMACSHA256.HashData(key, purpose);
}
