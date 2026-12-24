using System.Runtime.InteropServices;
using System.Text;

namespace Aronia.Plans;

/// <summary>
/// A place in a plan (<c>/steps/3/fields/heading</c>) as a step from the place around it, so that a name is held once however many
/// values are below it. It is written out only for what an answer lists, with names longer than <see cref="MaxName"/> shortened, since a
/// name can be as long as the plan. Two places are the same when their <see cref="Hash"/> is: of all the characters, whole names included.
/// </summary>
internal sealed class PlanPath
{
    /// <summary>The most characters of a name that are shown.</summary>
    public const int MaxName = PlanStep.MaxKey;

    /// <summary>The most names <see cref="Append"/> takes apart (JSON is read 64 deep): the rest of a longer pointer is one name.</summary>
    private const int MaxNames = 128;

    /// <summary>The plan itself.</summary>
    public static readonly PlanPath Root = new(null, "", Seed());

    private PlanPath(PlanPath? parent, string name, UInt128 hash)
    {
        Parent = parent;
        Name = name;
        Hash = hash;
        Depth = parent is null ? 0 : parent.Depth + 1;
    }

    public PlanPath? Parent { get; }

    /// <summary>The name as it is shown and ordered by: escaped as in a JSON Pointer, and shortened.</summary>
    private string Name { get; }

    public UInt128 Hash { get; }

    private int Depth { get; }

    /// <summary>The value under a property.</summary>
    public PlanPath Property(string name) => Child(Escape(name));

    /// <summary>The value at a place in a list.</summary>
    public PlanPath Item(int index) => Child(index.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>The place a JSON Pointer leads to from here.</summary>
    public PlanPath Append(string pointer)
    {
        var at = this;
        for (var (start, names) = (0, 1); start < pointer.Length; names++)
        {
            start += pointer[start] == '/' ? 1 : 0;
            var end = names < MaxNames ? pointer.IndexOf('/', start) : -1;
            end = end < 0 ? pointer.Length : end;
            at = at.Child(pointer[start..end]);
            start = end;
        }
        return at;
    }

    private PlanPath Child(string name)
    {
        var hash = Add(Hash, '/');
        foreach (var c in name)
        {
            hash = Add(hash, c);
        }
        return new PlanPath(this, Shorten(name, MaxName), hash);
    }

    /// <summary>A hash of this place and of what is said about it.</summary>
    public UInt128 HashWith(params ReadOnlySpan<string> texts)
    {
        var hash = Hash;
        foreach (var text in texts)
        {
            hash = Add(hash, '\0');
            foreach (var c in text)
            {
                hash = Add(hash, c);
            }
        }
        return hash;
    }

    // FNV-1a over UTF-16 units, 128 bits wide, from a start of the process's own.
    // Names can be chosen so that two places get the same hash. That only makes the counts of the caller's own check too low: applying a plan never goes by it.
    private static UInt128 Add(UInt128 hash, char c) => (hash ^ c) * new UInt128(0x0000000001000000, 0x000000000000013B);

    private static UInt128 Seed() => MemoryMarshal.Read<UInt128>(Guid.NewGuid().ToByteArray());

    /// <summary>A text of at most <paramref name="max"/> characters, ending in <c>…</c> when it was longer.</summary>
    public static string Shorten(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }
        // Not between the halves of a character, or of an escaped one.
        var end = char.IsHighSurrogate(text[max - 1]) || text[max - 1] == '~' ? max - 1 : max;
        return string.Concat(text.AsSpan(0, end), "…");
    }

    private static string Escape(string name) => name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    /// <summary>The order of the places as they are shown, by ordinal comparison, without writing them out.</summary>
    public static int Compare(PlanPath a, PlanPath b) => Compare(a, b, false, false);

    /// <summary><see cref="Compare(PlanPath, PlanPath)"/>, saying whether more names come after either.</summary>
    private static int Compare(PlanPath a, PlanPath b, bool moreA, bool moreB)
    {
        if (a.Hash == b.Hash)
        {
            return moreA.CompareTo(moreB);
        }
        if (a.Depth > b.Depth)
        {
            return Compare(a.Parent!, b, true, moreB);
        }
        if (b.Depth > a.Depth)
        {
            return Compare(a, b.Parent!, moreA, true);
        }
        if (Compare(a.Parent!, b.Parent!, true, true) is not 0 and var above)
        {
            return above;
        }
        var same = a.Name.AsSpan().CommonPrefixLength(b.Name);
        // After a name comes a slash, or nothing.
        var (nextA, nextB) = (Next(a.Name, same, moreA), Next(b.Name, same, moreB));
        return nextA != nextB ? nextA.CompareTo(nextB) : a.Name.Length.CompareTo(b.Name.Length);

        static int Next(string name, int at, bool more) => at < name.Length ? name[at] : more ? '/' : -1;
    }

    public override string ToString()
    {
        var names = new Stack<string>();
        for (var at = this; at.Parent is { } parent; at = parent)
        {
            names.Push(at.Name);
        }
        var text = new StringBuilder();
        foreach (var name in names)
        {
            text.Append('/').Append(name);
        }
        return text.ToString();
    }
}
