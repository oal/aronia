using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace Aronia.Sqlite;

/// <summary>
/// The SQL/JSON paths schema plans ask about stored values with (<c>SchemaPlanner.InstancePaths</c>), which SQLite has no
/// counterpart for: <c>$."sections"[*] ? (@."type" == "hero" || @."type" == "banner")."fields" ? (exists(@."title"))</c>.
/// Members, every item, and filters that compare a member with strings or ask whether it exists; anything else is refused.
/// As in Postgres's lax mode a member of an array is its items', and <c>[*]</c> of anything else is the thing itself.
/// </summary>
internal sealed class StoredPath
{
    private abstract record Step;

    private sealed record Member(string Key) : Step;

    private sealed record Items : Step;

    /// <summary>Keeps what has one of the values under the key, or with none given, the key.</summary>
    private sealed record Filter(string Key, IReadOnlyList<string>? Values) : Step;

    private static readonly ConcurrentDictionary<string, StoredPath> Parsed = new(StringComparer.Ordinal);

    private readonly List<Step> _steps = [];
    private readonly string _path;
    private int _at;

    private StoredPath(string path)
    {
        _path = path;
        Expect("$");
        while (_at < _path.Length)
        {
            _steps.Add(Take("[*]") ? new Items() : Take(" ? (") ? ReadFilter() : ReadMember());
        }
    }

    /// <summary>A path's text follows from the model, so there are few.</summary>
    public static StoredPath Parse(string path) => Parsed.GetOrAdd(path, p => new StoredPath(p));

    public bool Exists(JsonNode? value) => Exists(value, 0);

    private bool Exists(JsonNode? value, int step)
    {
        if (step == _steps.Count)
        {
            return true;
        }
        switch (_steps[step])
        {
            case Items:
                return value is JsonArray items ? items.Any(i => Exists(i, step + 1)) : Exists(value, step + 1);
            case { } when value is JsonArray unwrapped:
                return unwrapped.Any(i => i is not JsonArray && Exists(i, step));
            case Member(var key):
                return value is JsonObject of && of.TryGetPropertyValue(key, out var member) && Exists(member, step + 1);
            case Filter(var key, var values):
                return value is JsonObject filtered && filtered.TryGetPropertyValue(key, out var held)
                    && (values is null || (held is JsonValue v && v.TryGetValue<string>(out var text) && values.Contains(text))) && Exists(value, step + 1);
            default:
                return false;
        }
    }

    private bool Take(string text)
    {
        if (string.CompareOrdinal(_path, _at, text, 0, text.Length) != 0)
        {
            return false;
        }
        _at += text.Length;
        return true;
    }

    private void Expect(string text)
    {
        if (!Take(text))
        {
            throw new NotSupportedException($"The stored value path '{_path}' isn't written for SQLite (at {_at}, expected '{text}').");
        }
    }

    private string ReadQuoted()
    {
        Expect("\"");
        var end = _path.IndexOf('"', _at);
        if (end < 0 || _path.AsSpan(_at, end - _at).Contains('\\'))
        {
            throw new NotSupportedException($"The stored value path '{_path}' isn't written for SQLite (a name at {_at}).");
        }
        var name = _path[_at..end];
        _at = end + 1;
        return name;
    }

    private Member ReadMember()
    {
        Expect(".");
        return new Member(ReadQuoted());
    }

    private Filter ReadFilter()
    {
        if (Take("exists(@."))
        {
            var held = ReadQuoted();
            Expect("))");
            return new Filter(held, null);
        }
        string? key = null;
        var values = new List<string>();
        do
        {
            Expect("@.");
            var name = ReadQuoted();
            if (key is not null && key != name)
            {
                throw new NotSupportedException($"The stored value path '{_path}' isn't written for SQLite (a filter over two members).");
            }
            key = name;
            Expect(" == ");
            values.Add(ReadQuoted());
        }
        while (Take(" || "));
        Expect(")");
        return new Filter(key, values);
    }
}
