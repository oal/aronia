using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Aronia.Webhooks;

/// <summary>
/// Signatures in the Standard Webhooks convention (https://www.standardwebhooks.com), so common libraries verify them:
/// <c>webhook-id</c> (the message id, the same on every retry), <c>webhook-timestamp</c> (Unix seconds) and
/// <c>webhook-signature</c> (<c>v1,</c> + base64 HMAC-SHA256 of <c>{id}.{timestamp}.{body}</c>, keyed by the secret's
/// bytes: the base64 after <c>whsec_</c>).
/// </summary>
public static class WebhookSignature
{
    public const string Prefix = "whsec_";

    /// <summary>A new secret: <c>whsec_</c> and 32 random bytes in base64.</summary>
    public static string NewSecret() => Prefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    public static bool IsValidSecret(string secret)
    {
        if (!secret.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }
        Span<byte> buffer = stackalloc byte[128];
        return Convert.TryFromBase64String(secret[Prefix.Length..], buffer, out var written) && written >= 24;
    }

    public static string Sign(string secret, string messageId, long timestamp, string body)
    {
        var key = Convert.FromBase64String(secret[Prefix.Length..]);
        var content = Encoding.UTF8.GetBytes($"{messageId}.{timestamp.ToString(CultureInfo.InvariantCulture)}.{body}");
        return "v1," + Convert.ToBase64String(HMACSHA256.HashData(key, content));
    }

    /// <summary>
    /// Checks a delivery (what a receiver does): one of the space-separated <c>v1,</c> signatures matches, and the
    /// timestamp is within <paramref name="tolerance"/> of <paramref name="now"/> (replays of old messages fail).
    /// </summary>
    public static bool Verify(string secret, string messageId, string timestamp, string signatures, string body, DateTimeOffset now, TimeSpan tolerance)
    {
        if (!long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || Math.Abs((now - DateTimeOffset.FromUnixTimeSeconds(seconds)).TotalSeconds) > tolerance.TotalSeconds)
        {
            return false;
        }
        var expected = Encoding.ASCII.GetBytes(Sign(secret, messageId, seconds, body));
        return signatures.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Any(s => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(s), expected));
    }
}
