using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace Aronia.Sqlite;

/// <summary>
/// The SQL/JSON paths schema plans ask about stored values with (<c>SchemaPlanner.InstancePaths</c>), which SQLite has no
/// counterpart for: <c>$.** ? (@."type" == "hero" || @."componentType" == "hero")."fields"."links"[*] ? (exists(@."title"))</c>.
/// Members, every item, everything at any depth, and filters that compare members with strings or ask whether one exists;
/// anything else is refused.
/// As in Postgres's lax mode a member of an array is its items', and <c>[*]</c> of anything else is the thing itself.
/// </summary>
internal sealed class StoredPath
{
    private abstract record Step;

    private sealed record Member(string Key) : Step;

    private sealed record Items : Step;

    /// <summary>The value itself and everything in it, at any depth.</summary>
    private sealed record Everything : Step;

    /// <summary>Keeps what has one of the values under its key (or in the list there), or for a key with no value given, the key.</summary>
    private sealed record Filter(IReadOnlyList<(string Key, string? Value)> Any) : Step;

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
            _steps.Add(Take("[*]") ? new Items() : Take(".**") ? new Everything() : Take(" ? (") ? ReadFilter() : ReadMember());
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
            case Everything:
                return Exists(value, step + 1) || value switch
                {
                    JsonArray inner => inner.Any(i => Exists(i, step)),
                    JsonObject inner => inner.Any(p => Exists(p.Value, step)),
                    _ => false,
                };
            case Items:
                return value is JsonArray items ? items.Any(i => Exists(i, step + 1)) : Exists(value, step + 1);
            case { } when value is JsonArray unwrapped:
                return unwrapped.Any(i => i is not JsonArray && Exists(i, step));
            case Member(var key):
                return value is JsonObject of && of.TryGetPropertyValue(key, out var member) && Exists(member, step + 1);
            case Filter(var any):
                return value is JsonObject filtered && any.Any(a => filtered.TryGetPropertyValue(a.Key, out var held)
                    && (a.Value is null || (held is JsonArray list ? list : (IEnumerable<JsonNode?>)[held]).Any(h => h is JsonValue v && v.TryGetValue<string>(out var text) && text == a.Value))) && Exists(value, step + 1);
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
            return new Filter([(held, null)]);
        }
        var any = new List<(string, string?)>();
        do
        {
            Expect("@.");
            var name = ReadQuoted();
            Expect(" == ");
            any.Add((name, ReadQuoted()));
        }
        while (Take(" || "));
        Expect(")");
        return new Filter(any);
    }
}
