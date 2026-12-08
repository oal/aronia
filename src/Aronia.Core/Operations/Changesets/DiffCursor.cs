using System.Security.Cryptography;
using Aronia.Problems;

namespace Aronia.Operations.Changesets;

/// <summary>
/// The cursor of <c>changesets.diff</c>'s pages: the last entry id of a page, bound to its changeset. Layout: a format
/// byte, the changeset's id and the entry's id (16 bytes each, big-endian), and a check (the first 4 bytes of a SHA-256
/// over the rest), base64url. It holds nothing secret and moves no boundary (whoever reads a page may read every page of
/// it), so it is checked rather than signed: a cursor that doesn't parse, check or belong to the changeset is
/// <c>usage</c>/<c>badCursor</c>.
/// </summary>
internal static class DiffCursor
{
    private const byte Format = 1;
    private const int BodyLength = 1 + 16 + 16;
    private const int CheckLength = 4;

    public static string Encode(Guid changeset, Guid entry)
    {
        var bytes = new byte[BodyLength + CheckLength];
        bytes[0] = Format;
        changeset.TryWriteBytes(bytes.AsSpan(1, 16), bigEndian: true, out _);
        entry.TryWriteBytes(bytes.AsSpan(17, 16), bigEndian: true, out _);
        Check(bytes.AsSpan(0, BodyLength)).CopyTo(bytes.AsSpan(BodyLength));
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>The entry id a cursor continues after, checked against the changeset.</summary>
    public static Guid Decode(string cursor, Guid changeset)
    {
        byte[] bytes;
        try
        {
            var padded = cursor.Replace('-', '+').Replace('_', '/');
            bytes = Convert.FromBase64String(padded + new string('=', (4 - padded.Length % 4) % 4));
        }
        catch (FormatException)
        {
            throw Bad("it doesn't parse");
        }
        if (bytes.Length != BodyLength + CheckLength || bytes[0] != Format ||
            !Check(bytes.AsSpan(0, BodyLength)).AsSpan().SequenceEqual(bytes.AsSpan(BodyLength)))
        {
            throw Bad("it isn't one changesets.diff gave out");
        }
        if (new Guid(bytes.AsSpan(1, 16), bigEndian: true) != changeset)
        {
            throw Bad("it belongs to another changeset");
        }
        return new Guid(bytes.AsSpan(17, 16), bigEndian: true);
    }

    private static byte[] Check(ReadOnlySpan<byte> body)
    {
        byte[] checkedBytes = [.. "changesets.diff\n"u8, .. body];
        return SHA256.HashData(checkedBytes)[..CheckLength];
    }

    private static ProblemException Bad(string why) =>
        Fail.Usage(UsageReason.BadCursor, $"The cursor can't be used: {why}.", "Send back the next value of the previous page unchanged, with the same changeset.",
            [new ProblemError("/cursor", "badCursor", why)]);
}
