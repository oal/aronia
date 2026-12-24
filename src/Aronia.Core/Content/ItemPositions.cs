using System.Text.Json;
using System.Text.Json.Nodes;

namespace Aronia.Content;

/// <summary>
/// Where the items of keyed lists are, by key: each list is read through once, however many of a patch's paths go through
/// it. Whoever replaces an item of a list it was asked about tells it (<see cref="Replace"/>); a list that changes in
/// another way needs a new one.
/// </summary>
internal sealed class ItemPositions
{
    private readonly Dictionary<JsonArray, Keys> _lists = new(ReferenceEqualityComparer.Instance);

    /// <summary>The position of the first item with a key, or -1.</summary>
    public int Find(JsonArray list, string key)
    {
        if (!_lists.TryGetValue(list, out var keys))
        {
            _lists[list] = keys = new Keys(list);
        }
        return keys.Find(key);
    }

    /// <summary>The first item with a key, or null.</summary>
    public JsonObject? Item(JsonArray list, string key) => Find(list, key) is >= 0 and var index ? (JsonObject)list[index]! : null;

    /// <summary>Puts another item, or the same one changed, in a place of a list.</summary>
    public void Replace(JsonArray list, int index, JsonNode? value)
    {
        var before = KeyOf(list[index]);
        list[index] = value;
        if (KeyOf(value) is var after && after != before && _lists.TryGetValue(list, out var keys))
        {
            keys.Change(index, before, after);
        }
    }

    /// <summary>An item's key, or null for anything that has none.</summary>
    public static string? KeyOf(JsonNode? item) =>
        item is JsonObject obj && obj["key"] is JsonValue key && key.GetValueKind() == JsonValueKind.String ? key.GetValue<string>() : null;

    private sealed class Keys
    {
        private readonly Dictionary<string, int> _first = new(StringComparer.Ordinal);

        // Every position of a key that more than one item has: not in what is stored, but in what a patch may give.
        private Dictionary<string, SortedSet<int>>? _repeated;

        public Keys(JsonArray list)
        {
            for (var i = 0; i < list.Count; i++)
            {
                Add(KeyOf(list[i]), i);
            }
        }

        public int Find(string key) => _first.GetValueOrDefault(key, -1);

        public void Change(int index, string? before, string? after)
        {
            if (before is not null)
            {
                if (_repeated?.GetValueOrDefault(before) is { Count: > 1 } positions)
                {
                    positions.Remove(index);
                    _first[before] = positions.Min;
                }
                else
                {
                    _first.Remove(before);
                    _repeated?.Remove(before);
                }
            }
            Add(after, index);
        }

        private void Add(string? key, int index)
        {
            if (key is null || _first.TryAdd(key, index))
            {
                return;
            }
            _repeated ??= new Dictionary<string, SortedSet<int>>(StringComparer.Ordinal);
            if (!_repeated.TryGetValue(key, out var positions))
            {
                _repeated[key] = positions = [_first[key]];
            }
            positions.Add(index);
            _first[key] = positions.Min;
        }
    }
}
