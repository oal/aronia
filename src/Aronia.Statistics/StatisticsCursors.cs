using System.Buffers.Binary;
using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Statistics;

/// <summary>
/// Where a list goes on: the last row's count and key, bound to the operation, its input and the day it was read, since the
/// counts of another day are in another order. That row can be one the reader isn't shown (<c>statistics.pages</c> goes through a
/// whole site's for a limited grant), so a cursor is encrypted and not only signed: a nonce (12 bytes), the count (8) and the
/// key in AES-256-GCM, whose tag (16) covers what it is bound to. The key is the system key <c>statistics.cursor</c>, the same for
/// every replica. Anything that doesn't open is <c>usage</c>/<c>badCursor</c>.
/// </summary>
internal sealed class StatisticsCursors(IStorage storage)
{
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private const int CountLength = 8;

    public const string KeyName = "statistics.cursor";

    private byte[]? _key;

    private async ValueTask<byte[]> KeyAsync(CancellationToken ct) => _key ??= await storage.Query.GetSystemKeyAsync(KeyName, ct).ConfigureAwait(false);

    public async ValueTask<string> WriteAsync(string list, StatisticsPeriod period, StatisticsAfter last, CancellationToken ct)
    {
        using var aes = new AesGcm(await KeyAsync(ct).ConfigureAwait(false), TagLength);
        var place = new byte[CountLength + Encoding.UTF8.GetByteCount(last.Key)];
        BinaryPrimitives.WriteInt64BigEndian(place, last.Count);
        Encoding.UTF8.GetBytes(last.Key, place.AsSpan(CountLength));
        var cursor = new byte[NonceLength + place.Length + TagLength];
        RandomNumberGenerator.Fill(cursor.AsSpan(0, NonceLength));
        aes.Encrypt(cursor.AsSpan(0, NonceLength), place, cursor.AsSpan(NonceLength, place.Length), cursor.AsSpan(NonceLength + place.Length), BoundTo(list, period));
        return Base64Url.EncodeToString(cursor);
    }

    public async ValueTask<StatisticsAfter?> ReadAsync(string? cursor, string list, StatisticsPeriod period, CancellationToken ct)
    {
        if (cursor is null)
        {
            return null;
        }
        if (!Base64Url.IsValid(cursor) || Base64Url.DecodeFromChars(cursor) is not { Length: > NonceLength + CountLength + TagLength } bytes)
        {
            throw Bad();
        }
        using var aes = new AesGcm(await KeyAsync(ct).ConfigureAwait(false), TagLength);
        var place = new byte[bytes.Length - NonceLength - TagLength];
        try
        {
            aes.Decrypt(bytes.AsSpan(0, NonceLength), bytes.AsSpan(NonceLength, place.Length), bytes.AsSpan(NonceLength + place.Length), place, BoundTo(list, period));
        }
        catch (AuthenticationTagMismatchException)
        {
            throw Bad();
        }
        return new StatisticsAfter(BinaryPrimitives.ReadInt64BigEndian(place), Encoding.UTF8.GetString(place.AsSpan(CountLength)));
    }

    private static byte[] BoundTo(string list, StatisticsPeriod period) =>
        Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{list}\n{period.From:yyyy-MM-dd}\n{period.To:yyyy-MM-dd}"));

    private static ProblemException Bad() =>
        Fail.Usage(UsageReason.BadCursor, "The cursor isn't one this list gave out today.", "Send back the cursor of the previous page unchanged, with the same input; begin again on a new day.",
            [new ProblemError("/cursor", "badCursor", "not a cursor of this list")]);
}
