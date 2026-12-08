namespace Aronia.Content;

/// <summary>
/// Fractional sort keys: reordering one page changes that page's key only. Keys are base-62 strings compared
/// ordinally, with no trailing zero digit, so there is always room between two keys.
/// </summary>
public static class FractionalIndex
{
    private const string Digits = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    /// <summary>
    /// The fewest digits an open-ended key steps at (<see cref="Between"/> with one bound null): appending after "V"
    /// gives "V01", "V02", …, so 3 844 appends under one leading digit, and a key stays this short for about 119 000
    /// appends after the first.
    /// </summary>
    private const int StepWidth = 3;

    /// <summary>
    /// A key strictly between <paramref name="before"/> and <paramref name="after"/>; null means open-ended. Aronia never
    /// writes a key ending in '0', and siblings never share one; for keys that do anyway, a lower bound ending in '0'
    /// works as it is, an upper one drops its trailing zeros (a key below the shorter one is below it too), and where no
    /// key fits at all (equal keys, or "b" and "b0") the answer is <c>conflict</c>/<c>noRoomBetween</c>, never a crash.
    /// <para>
    /// With both bounds the key is a midpoint. With one bound open it is a step from the other, so appending or
    /// prepending one page at a time keeps keys short (they used to grow by about one digit per six appends): after a
    /// key, the key read as a base-62 number of at least <see cref="StepWidth"/> digits plus one in its last digit
    /// (carrying, and dropping the trailing zeros a carry leaves); before a key, the same minus one. A key that has no
    /// room at that width ("zzz" after, "001" before) steps at three digits more ("zzz001", "000zzz"). Every key made
    /// before keeps its place: keys are compared as they always were, and a step from an old key is just a larger one.
    /// </para>
    /// </summary>
    public static string Between(string? before, string? after)
    {
        var a = before ?? "";
        var b = after?.TrimEnd('0');
        if (b is not null && (b.Length == 0 || string.CompareOrdinal(a, b) >= 0))
        {
            throw Problems.Fail.Conflict(Problems.ConflictReason.NoRoomBetween,
                $"No sort key fits between the neighbours' keys '{before}' and '{after}': they are equal, or adjacent (as 'b' and 'b0').",
                "Move one of the neighbours (it gets a new key), then try again.");
        }
        if (b is null && a.Length > 0)
        {
            return Step(a, +1);
        }
        if (b is not null && a.Length == 0)
        {
            return Step(b, -1);
        }
        return Midpoint(a, b);
    }

    /// <summary>
    /// <paramref name="key"/> read as a base-62 number of at least <see cref="StepWidth"/> digits (zeros appended), plus
    /// or minus one in its last digit, without trailing zeros; three digits wider when that runs out of room.
    /// </summary>
    private static string Step(string key, int delta)
    {
        if (key.Any(c => Digits.IndexOf(c, StringComparison.Ordinal) < 0))
        {
            // A key written outside Aronia with a character that isn't a base-62 digit: halve as keys always did.
            return delta > 0 ? Midpoint(key, null) : Midpoint("", key);
        }
        var width = Math.Max(key.Length, StepWidth);
        return TryStep(key, width, delta) ?? TryStep(key, width + StepWidth, delta)!;
    }

    private static string? TryStep(string key, int width, int delta)
    {
        var digits = new int[width];
        for (var i = 0; i < width; i++)
        {
            digits[i] = i < key.Length ? Digits.IndexOf(key[i], StringComparison.Ordinal) : 0;
        }
        var position = width - 1;
        while (true)
        {
            if (position < 0)
            {
                // Out of room at this width (every digit was the largest, or the key was the smallest step).
                return null;
            }
            var digit = digits[position] + delta;
            if (digit >= 0 && digit < Digits.Length)
            {
                digits[position] = digit;
                break;
            }
            digits[position] = delta > 0 ? 0 : Digits.Length - 1;
            position--;
        }
        var length = width;
        while (length > 0 && digits[length - 1] == 0)
        {
            length--;
        }
        // A key of zeros only would sort before every key (and isn't one): there is no room below at this width.
        return length == 0 ? null : string.Concat(digits.Take(length).Select(d => Digits[d]));
    }

    private static string Midpoint(string a, string? b)
    {
        if (b is not null)
        {
            var n = 0;
            while (n < b.Length && (n < a.Length ? a[n] : '0') == b[n])
            {
                n++;
            }
            if (n > 0)
            {
                return b[..n] + Midpoint(n < a.Length ? a[n..] : "", b[n..]);
            }
        }

        var digitA = a.Length > 0 ? Digits.IndexOf(a[0], StringComparison.Ordinal) : 0;
        var digitB = b is { Length: > 0 } ? Digits.IndexOf(b[0], StringComparison.Ordinal) : Digits.Length;
        if (digitB - digitA > 1)
        {
            return Digits[(digitA + digitB + 1) / 2].ToString();
        }
        if (b is { Length: > 1 })
        {
            return b[..1];
        }
        return Digits[digitA] + Midpoint(a.Length > 0 ? a[1..] : "", null);
    }
}
