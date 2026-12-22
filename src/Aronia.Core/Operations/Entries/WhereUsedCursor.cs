using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// The cursor of <c>entries.whereUsed</c>'s pages (docs/spec/06-api.md#where-used): the last row's
/// <see cref="ReferenceKey"/>, bound to the walk (the entry, the direction, published only or not, and the layer) and
/// signed like <see cref="Query.TreeCursor"/>. Layout: a format byte, the walk's fingerprint (12 bytes), the other
/// entry's id and the changeset's (16 bytes each, big-endian), the draft flag, the row's identity (8 bytes), the locale
/// and the field path (each length-prefixed UTF-8); an HMAC-SHA256 tag (16 bytes) over all of it follows, and the whole
/// is base64url. The key is the system key <c>authoring.cursor</c>, made once and shared by every replica. A cursor that
/// doesn't verify, parse, or belong to the walk is <c>usage</c>/<c>badCursor</c>.
/// </summary>
internal static class WhereUsedCursor
{
    private const byte Format = 1;
    private const int TagLength = 16;
    private const int FingerprintLength = 12;
    private const int MaxText = ushort.MaxValue;

    private static readonly ConditionalWeakTable<IStorage, byte[]> Keys = [];

    /// <summary>The signing key, read once per storage (each host's database has its own).</summary>
    public static async ValueTask<byte[]> KeyAsync(IStorage storage, CancellationToken ct)
    {
        if (Keys.TryGetValue(storage, out var key))
        {
            return key;
        }
        key = await storage.Query.GetSystemKeyAsync(SystemKeys.AuthoringCursor, ct).ConfigureAwait(false);
        Keys.AddOrUpdate(storage, key);
        return key;
    }

    /// <summary>What a cursor is bound to: the entry, the direction, published only or not, and the layer.</summary>
    public static byte[] Fingerprint(Guid entry, bool incoming, bool publishedOnly, Guid? changeset) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", "entries.whereUsed", entry.ToString("N"), incoming ? "in" : "out",
            publishedOnly ? "published" : "drafts", changeset?.ToString("N") ?? "")))[..FingerprintLength];

    public static string Encode(ReferenceKey position, byte[] fingerprint, byte[] key)
    {
        var body = new MemoryStream();
        body.WriteByte(Format);
        body.Write(fingerprint);
        Span<byte> buffer = stackalloc byte[16];
        position.Other.TryWriteBytes(buffer, bigEndian: true, out _);
        body.Write(buffer);
        position.Changeset.TryWriteBytes(buffer, bigEndian: true, out _);
        body.Write(buffer);
        body.WriteByte(position.Draft ? (byte)1 : (byte)0);
        BinaryPrimitives.WriteInt64BigEndian(buffer, position.Id);
        body.Write(buffer[..8]);
        WriteText(body, position.Locale);
        WriteText(body, position.Path);
        var signed = body.ToArray();
        var tag = HMACSHA256.HashData(key, signed).AsSpan(0, TagLength);
        return Convert.ToBase64String([.. signed, .. tag]).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>The position a cursor continues after, checked against the walk.</summary>
    public static ReferenceKey Decode(string cursor, byte[] fingerprint, byte[] key)
    {
        byte[] bytes;
        try
        {
            var padded = cursor.Replace('-', '+').Replace('_', '/');
            if (padded.Length % 4 == 1)
            {
                throw new FormatException();
            }
            bytes = Convert.FromBase64String(padded + new string('=', (4 - padded.Length % 4) % 4));
        }
        catch (FormatException)
        {
            throw Bad("it doesn't parse");
        }
        if (bytes.Length < 1 + TagLength)
        {
            throw Bad("it doesn't parse");
        }
        var signed = bytes.AsSpan(0, bytes.Length - TagLength);
        if (!CryptographicOperations.FixedTimeEquals(bytes.AsSpan(bytes.Length - TagLength), HMACSHA256.HashData(key, signed).AsSpan(0, TagLength)))
        {
            throw Bad("it isn't one this server issued");
        }
        try
        {
            var at = 0;
            ReadOnlySpan<byte> Take(ReadOnlySpan<byte> span, int count)
            {
                var slice = span.Slice(at, count);
                at += count;
                return slice;
            }
            if (Take(signed, 1)[0] != Format)
            {
                throw Bad("it doesn't parse");
            }
            if (!Take(signed, FingerprintLength).SequenceEqual(fingerprint))
            {
                throw Bad("it belongs to another entry, direction or layer");
            }
            var other = new Guid(Take(signed, 16), bigEndian: true);
            var changeset = new Guid(Take(signed, 16), bigEndian: true);
            var draft = Take(signed, 1)[0] switch
            {
                0 => false,
                1 => true,
                _ => throw Bad("it doesn't parse"),
            };
            var id = BinaryPrimitives.ReadInt64BigEndian(Take(signed, 8));
            string Text(ReadOnlySpan<byte> span)
            {
                var length = BinaryPrimitives.ReadUInt16BigEndian(Take(span, 2));
                return Strict.GetString(Take(span, length));
            }
            var locale = Text(signed);
            var path = Text(signed);
            if (at != signed.Length)
            {
                throw Bad("it doesn't parse");
            }
            return new ReferenceKey(other, locale, draft, changeset, path, id);
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or ArgumentException or DecoderFallbackException)
        {
            throw Bad("it doesn't parse");
        }
    }

    private static void WriteText(MemoryStream body, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > MaxText)
        {
            throw new InvalidOperationException("A where-used key's text is longer than a cursor carries.");
        }
        Span<byte> length = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)bytes.Length);
        body.Write(length);
        body.Write(bytes);
    }

    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static ProblemException Bad(string why) =>
        Fail.Usage(UsageReason.BadCursor, $"The cursor can't be used: {why}.", "Pass the 'next' of the previous page, unchanged, with the same entry, direction, published and changeset.",
            [new ProblemError("/cursor", "badCursor", why)]);
}
