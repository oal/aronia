using System.Buffers;
using System.Text;

#if ARONIA_CLI
namespace Aronia.Cli.Content;
#else
namespace Aronia.Content;
#endif

/// <summary>
/// Stega marks (docs/spec/07-frontend.md#stega): a field's address (<c>entryId:locale:path</c>, what <c>editable()</c>
/// emits) written in invisible characters at the end of a value, so the admin's preview pane maps text on the page
/// back to its field without attributes. A mark is U+2064, the address's UTF-8 bytes as four characters each (two bits
/// per character, high bits first: U+200B 0, U+200C 1, U+200D 2, U+2060 3), then U+2064. Every one of them is
/// default-ignorable, and none is whitespace to <c>Trim</c>. Written twice, on purpose: here and in
/// <c>@aronia-cms/preview</c>'s <c>stega.ts</c>; both run <c>tests/fixtures/stega/cases.json</c>.
/// </summary>
public static class Stega
{
    /// <summary>The character that opens and closes a mark.</summary>
    public const char Delimiter = '⁤';

    private static readonly char[] Digits = ['​', '‌', '‍', '⁠'];

    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>The address <c>{entryId}:{locale}:{path}</c>.</summary>
    public static string Address(Guid entryId, string locale, string path) => $"{entryId}:{locale}:{path}";

    /// <summary>The mark for an address.</summary>
    public static string Encode(string address)
    {
        var bytes = Encoding.UTF8.GetBytes(address);
        return string.Create(bytes.Length * 4 + 2, bytes, static (span, bytes) =>
        {
            span[0] = Delimiter;
            for (var i = 0; i < bytes.Length; i++)
            {
                var b = bytes[i];
                span[1 + i * 4] = Digits[(b >> 6) & 3];
                span[2 + i * 4] = Digits[(b >> 4) & 3];
                span[3 + i * 4] = Digits[(b >> 2) & 3];
                span[4 + i * 4] = Digits[b & 3];
            }
            span[^1] = Delimiter;
        });
    }

    /// <summary>
    /// <paramref name="value"/> with the mark for <paramref name="address"/> appended; an empty value, or one already
    /// carrying a mark (any U+2064), comes back as it is.
    /// </summary>
    public static string Mark(string value, string address) =>
        value.Length == 0 || value.Contains(Delimiter, StringComparison.Ordinal) ? value : value + Encode(address);

    /// <summary>
    /// <paramref name="value"/> with the mark for <paramref name="address"/> before it: how a rich-text block's first text
    /// is marked, so the overlay can tell a block's mark (its region is the block) from a plain value's, which is appended
    /// (its region is the element holding it). An empty value, or one already carrying a mark, comes back as it is.
    /// </summary>
    public static string MarkBefore(string value, string address) =>
        value.Length == 0 || value.Contains(Delimiter, StringComparison.Ordinal) ? value : Encode(address) + value;

    /// <summary>A piece of a marked string: its text (marks removed) up to a mark, and the mark's address (null after the last).</summary>
    public readonly record struct Segment(string Text, string? Address);

    /// <summary>
    /// Splits a marked string into its pieces: the text up to each mark with the mark's address, and text after the last
    /// mark with a null address. Marks that don't decode to an address are removed and don't end a piece.
    /// </summary>
    public static IReadOnlyList<Segment> Split(string value)
    {
        var segments = new List<Segment>();
        var text = new StringBuilder();
        var i = 0;
        while (i < value.Length)
        {
            if (value[i] != Delimiter)
            {
                text.Append(value[i++]);
                continue;
            }
            var j = i + 1;
            while (j < value.Length && Digit(value[j]) >= 0)
            {
                j++;
            }
            var closed = j < value.Length && value[j] == Delimiter;
            var address = closed ? AddressOf(value.AsSpan(i + 1, j - i - 1)) : null;
            i = closed ? j + 1 : j;
            if (address is not null)
            {
                segments.Add(new Segment(text.ToString(), address));
                text.Clear();
            }
        }
        if (text.Length > 0)
        {
            segments.Add(new Segment(text.ToString(), null));
        }
        return segments;
    }

    /// <summary>The address of the first mark in <paramref name="value"/> that holds one, or null.</summary>
    public static string? Decode(string value) =>
        value.Contains(Delimiter, StringComparison.Ordinal) ? Split(value).FirstOrDefault(s => s.Address is not null).Address : null;

    /// <summary>The value without its marks (junk marks included).</summary>
    public static string Clean(string value)
    {
        if (!value.Contains(Delimiter, StringComparison.Ordinal))
        {
            return value;
        }
        var text = new StringBuilder(value.Length);
        var i = 0;
        while (i < value.Length)
        {
            if (value[i] != Delimiter)
            {
                text.Append(value[i++]);
                continue;
            }
            i++;
            while (i < value.Length && Digit(value[i]) >= 0)
            {
                i++;
            }
            if (i < value.Length && value[i] == Delimiter)
            {
                i++;
            }
        }
        return text.ToString();
    }

    /// <summary>
    /// The value without its well-formed marks (those that decode to an address), for writes: text dragged or pasted out
    /// of the preview pane mustn't carry addresses into stored content. None is left: taking one out can bring the parts
    /// of another together, which then goes too. Anything else, junk marks included, is left as written (it may be text
    /// someone meant). Linear (each character is decoded once, whatever is taken out around it), and free for a value
    /// without U+2064.
    /// </summary>
    public static string Unmark(string value)
    {
        if (!value.Contains(Delimiter, StringComparison.Ordinal))
        {
            return value;
        }
        var kept = new char[value.Length];
        var length = 0;
        // The kept delimiters a mark can still start at: only data characters and delimiters since the first of them.
        var open = new Stack<OpenMark>();
        foreach (var c in value)
        {
            if (c == Delimiter)
            {
                if (open.TryPeek(out var mark) && mark.IsAddress(kept.AsSpan(mark.Start + 1, length - mark.Start - 1)))
                {
                    length = mark.Start;
                    open.Pop();
                    continue;
                }
                open.Push(new OpenMark(length));
            }
            else if (Digit(c) < 0)
            {
                open.Clear();
            }
            kept[length++] = c;
        }
        return length == value.Length ? value : new string(kept, 0, length);
    }

    /// <summary>
    /// A delimiter that may open a mark, with how far the data after it has been read: the data can grow when a mark
    /// after it is taken out, and is read on from there, never again from the start.
    /// </summary>
    private sealed class OpenMark(int start)
    {
        private int _read;
        private int _first = -1;
        private int _second = -1;
        private bool _invalid;

        public int Start { get; } = start;

        /// <summary>Whether the data (what was given before, and any more) is an address, as <see cref="AddressOf"/> says.</summary>
        public bool IsAddress(ReadOnlySpan<char> data)
        {
            var bytes = data.Length / 4;
            Span<byte> rune = stackalloc byte[4];
            while (!_invalid && _read < bytes)
            {
                var count = Math.Min(4, bytes - _read);
                for (var i = 0; i < count; i++)
                {
                    rune[i] = ByteAt(data, _read + i);
                }
                switch (Rune.DecodeFromUtf8(rune[..count], out var value, out var consumed))
                {
                    case OperationStatus.Done:
                        if (value.Value == ':' && _second < 0)
                        {
                            (_first, _second) = _first < 0 ? (_read, -1) : (_first, _read);
                        }
                        _read += consumed;
                        break;
                    case OperationStatus.NeedMoreData:
                        return false;
                    default:
                        _invalid = true;
                        break;
                }
            }
            return !_invalid && data.Length % 4 == 0 && _first > 0 && _second > _first + 1 && _second != bytes - 1;
        }
    }

    private static int Digit(char c) => c switch
    {
        '​' => 0,
        '‌' => 1,
        '‍' => 2,
        '⁠' => 3,
        _ => -1,
    };

    /// <summary>The byte that four data characters hold.</summary>
    private static byte ByteAt(ReadOnlySpan<char> data, int index)
    {
        var b = 0;
        foreach (var c in data.Slice(index * 4, 4))
        {
            b = (b << 2) | Digit(c);
        }
        return (byte)b;
    }

    private static string? AddressOf(ReadOnlySpan<char> data)
    {
        if (data.Length == 0 || data.Length % 4 != 0)
        {
            return null;
        }
        var bytes = new byte[data.Length / 4];
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = ByteAt(data, i);
        }
        string address;
        try
        {
            address = Strict.GetString(bytes);
        }
        catch (ArgumentException)
        {
            return null;
        }
        return IsAddress(address) ? address : null;
    }

    /// <summary>Whether text is an address: an entry, a locale and a path, none empty, separated by the first two colons.</summary>
    public static bool IsAddress(string value)
    {
        var first = value.IndexOf(':', StringComparison.Ordinal);
        var second = first < 0 ? -1 : value.IndexOf(':', first + 1);
        return first > 0 && second > first + 1 && second != value.Length - 1;
    }
}
