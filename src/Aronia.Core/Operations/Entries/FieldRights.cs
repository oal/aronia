using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations.Access;
using Aronia.Schema;

namespace Aronia.Operations.Entries;

/// <summary>
/// Which of an entry's fields the actor may change, and what follows for the ones they may not
/// (docs/spec/09-security.md#permissions): a field with a <c>[RequiresPermission]</c> the actor doesn't have where the entry
/// is, which a whole value around it leaves out, keeps the value the write starts from. One they send is compared as any
/// other (<see cref="EntryWrites.CheckFieldWrites"/>), and one they may change is reset by leaving it out.
/// </summary>
internal sealed class FieldRights
{
    private readonly OperationContext _ctx;
    private readonly ContentTypeSchema _type;
    private readonly EntryPlace? _place;
    private readonly string? _locale;
    private readonly Dictionary<(string Permission, bool Localized), bool> _allowed = [];
    private readonly Dictionary<FieldSchema, bool> _keeps = new(ReferenceEqualityComparer.Instance);

    private FieldRights(OperationContext ctx, ContentTypeSchema type, EntryPlace? place, string? locale)
    {
        _ctx = ctx;
        _type = type;
        _place = place;
        _locale = locale;
    }

    /// <summary>
    /// The actor's rights on an entry as the layer it was loaded in has it, writing in <paramref name="locale"/>. Where the
    /// entry is matters (and is read) only when a limited grant gives a permission of one of the type's fields.
    /// </summary>
    public static async ValueTask<FieldRights> ForAsync(OperationContext ctx, LoadedEntry loaded, string? locale, CancellationToken ct)
    {
        var place = ctx.Actor.Limited && loaded.Type.Fields.Any(f => EntryWrites.HasRules(ctx, ctx.Schema, f, []))
            ? await EntryLimits.PlaceAsync(ctx, loaded, [null], ct).ConfigureAwait(false)
            : null;
        return new FieldRights(ctx, loaded.Type, place, locale);
    }

    /// <summary>
    /// For an entry being created, which holds nothing yet but its type's defaults: a permission only a limited grant gives
    /// counts as held, and is asked for at the new entry's place when the create writes the field.
    /// </summary>
    public static FieldRights ForNew(OperationContext ctx, ContentTypeSchema type) => new(ctx, type, null, null);

    /// <summary>
    /// Whether a nested field a whole value leaves out may have to keep its value: the actor may not change it (in some
    /// part), or it is a plain object that holds one they may not. False for every field of an actor with every permission,
    /// so nothing is noted, or walked, for them.
    /// </summary>
    public bool Keeps(FieldSchema field)
    {
        if (_keeps.TryGetValue(field, out var keeps))
        {
            return keeps;
        }
        _keeps[field] = false; // an object inside itself
        return _keeps[field] = !MayWrite(field, localized: false) || !MayWrite(field, localized: true)
            || (field is { Kind: FieldKind.Object, Object: { } obj } && obj.Fields.Any(Keeps));
    }

    /// <summary>
    /// Gives the nested fields a patch's whole values left out (<see cref="ValueNormalizer.LeftOut"/>), and the actor may not
    /// change, the value <paramref name="held"/> has in the same object, or the item, component or rich-text component with
    /// the same key and type. Anything new keeps the default. A plain object left out takes its defaults but for such values
    /// in it. Returns the fields it gave a value, with the objects they are in.
    /// </summary>
    public IReadOnlyList<(JsonObject Fields, FieldSchema Field)> Carry(JsonObject held, IEnumerable<PreparedChange> changes, IReadOnlyDictionary<JsonObject, HashSet<string>> leftOut)
    {
        var carried = new List<(JsonObject, FieldSchema)>();
        if (leftOut.Count == 0)
        {
            return carried;
        }
        var positions = new ItemPositions();
        foreach (var change in changes)
        {
            if (!change.Unset && change.Value is JsonObject or JsonArray && change.Schema is { } field)
            {
                var localized = Localized(change.Field);
                RetiredFields.Beside(_ctx.Schema, field, change.Value, RetiredFields.At(held, change.Segments, positions), change.Segments[^1].Key is not null,
                    (set, w, h) => Into(set, w, h, localized));
            }
        }
        return carried;

        void Into(IFieldSet set, JsonObject written, JsonObject from, bool localized)
        {
            var left = leftOut.GetValueOrDefault(written);
            foreach (var field in set.Fields)
            {
                if (left?.Contains(field.Key) != true)
                {
                    RetiredFields.Beside(_ctx.Schema, field, written[field.Key], from[field.Key], item: false, (inner, w, h) => Into(inner, w, h, localized));
                }
                else if (from.TryGetPropertyValue(field.Key, out var there) && Kept(field, there, localized, out var value))
                {
                    written[field.Key] = value;
                    carried.Add((written, field));
                }
            }
        }
    }

    /// <summary>
    /// What a field left out keeps of the value held, if anything: all of it when the actor may not change it, and for a
    /// plain object that holds a value they can't clear, its defaults with what they may not change in it as held.
    /// </summary>
    private bool Kept(FieldSchema field, JsonNode? held, bool localized, out JsonNode? value)
    {
        value = null;
        if (!MayWrite(field, localized))
        {
            value = held?.DeepClone();
            return true;
        }
        if (field is not { Kind: FieldKind.Object, Object: { } obj } || held is not JsonObject fields || !Holds(obj, fields, localized, MayWrite))
        {
            return false;
        }
        var result = field.CreateDefault() as JsonObject ?? Defaults(obj);
        foreach (var inner in obj.Fields)
        {
            if (fields.TryGetPropertyValue(inner.Key, out var there) && Kept(inner, there, localized, out var kept))
            {
                result[inner.Key] = kept;
            }
        }
        value = result;
        return true;
    }

    private static JsonObject Defaults(ObjectSchema set) => new(set.Fields.Select(f => KeyValuePair.Create(f.Key, f.CreateDefault())));

    /// <summary>
    /// Values for the patch that puts top-level fields to <paramref name="values"/> where the entry holds
    /// <paramref name="held"/>, without what the actor can't change (read-only fields included) and the entry has another
    /// value of: leaving it out keeps it. A plain object that would be null, but holds such a value, is its defaults instead.
    /// Changes <paramref name="values"/> in place.
    /// </summary>
    public void LeaveOut(JsonObject values, JsonObject held)
    {
        foreach (var field in _type.Fields.Where(f => values.ContainsKey(f.Key) && EntryWrites.HasRules(_ctx, _ctx.Schema, f, [])))
        {
            Leave(field, values, held, Localized(field.Key));
        }
    }

    private void Leave(FieldSchema field, JsonObject values, JsonObject held, bool localized)
    {
        var other = held[field.Key];
        if (!Changeable(field, localized))
        {
            if (!EntryWrites.Same(field, values[field.Key], other))
            {
                values.Remove(field.Key);
            }
            return;
        }
        if (values[field.Key] is null && field is { Kind: FieldKind.Object, Object: { } obj } && other is JsonObject there && Holds(obj, there, localized, Changeable))
        {
            values[field.Key] = Defaults(obj);
        }
        if (field.Kind is FieldKind.Object && other is null)
        {
            // The object isn't there (a fork whose shared draft has none), so neither is a value in it they can't give.
            other = new JsonObject();
        }
        RetiredFields.Beside(_ctx.Schema, field, values[field.Key], other, item: false, (set, w, h) =>
        {
            foreach (var inner in set.Fields)
            {
                Leave(inner, w, h, localized);
            }
        });
    }

    /// <summary>
    /// Takes what the actor can't change (read-only fields included), at every depth, out of values copied into a new place from
    /// another part of the entry, which holds nothing of its own yet: a top-level field is left out, a nested one gets its default.
    /// Changes <paramref name="values"/> in place, and returns the top-level fields that lost a value for want of a permission.
    /// </summary>
    public IReadOnlyList<string> LeaveOutOfCopy(JsonObject values)
    {
        var lost = new List<string>();
        foreach (var field in _type.Fields.Where(f => values.ContainsKey(f.Key) && EntryWrites.HasRules(_ctx, _ctx.Schema, f, [])))
        {
            var localized = Localized(field.Key);
            var missing = false;
            if (!Changeable(field, localized))
            {
                missing = !EntryWrites.ReadOnly(field) && !EntryWrites.Same(field, values[field.Key], null);
                values.Remove(field.Key);
            }
            else if (values[field.Key] is { } value)
            {
                RetiredFields.Walk(_ctx.Schema, field, value, (set, fields) => missing |= Empty(set, fields, localized));
            }
            if (missing)
            {
                lost.Add(field.Key);
            }
        }
        return lost;
    }

    private bool Empty(IFieldSet set, JsonObject fields, bool localized)
    {
        var missing = false;
        foreach (var field in set.Fields)
        {
            if (fields[field.Key] is not { } value)
            {
                continue;
            }
            if (!Changeable(field, localized))
            {
                missing |= !EntryWrites.ReadOnly(field) && !EntryWrites.Same(field, value, null);
                fields[field.Key] = field.CreateDefault();
            }
            else
            {
                RetiredFields.Walk(_ctx.Schema, field, value, (inner, w) => missing |= Empty(inner, w, localized));
            }
        }
        return missing;
    }

    /// <summary>Whether setting the plain object to null would clear a value the actor can't change (an item or component in it is a removal, which is theirs to do).</summary>
    private static bool Holds(ObjectSchema set, JsonObject fields, bool localized, Func<FieldSchema, bool, bool> changeable) => set.Fields.Any(f =>
        changeable(f, localized) ? f is { Kind: FieldKind.Object, Object: { } obj } && fields[f.Key] is JsonObject inner && Holds(obj, inner, localized, changeable)
            : !EntryWrites.Same(f, fields[f.Key], null));

    /// <summary>Whether the actor may change a field in this context (localized: in a variant, else shared): its rules, a field permission, and where the entry is when a limited grant gives the permission only somewhere.</summary>
    public bool CanWrite(FieldSchema field, bool localized) => Changeable(field, localized);

    private bool Changeable(FieldSchema field, bool localized) => !EntryWrites.ReadOnly(field) && MayWrite(field, localized);

    private bool MayWrite(FieldSchema field, bool localized) => field.MissingPermission(_ctx.Actor) is null
        && (_place is null || !EntryWrites.Narrowed(_ctx, field) || field.RequiredPermissions.All(p => MayAt(p, localized)));

    private bool MayAt(string permission, bool localized)
    {
        if (!_allowed.TryGetValue((permission, localized), out var allowed))
        {
            _allowed[(permission, localized)] = allowed =
                _ctx.Policy.AuthorizeEntries(_ctx.Actor, _ctx.Operation, [permission], [_place! with { Locales = [localized ? _locale : null] }]) is null;
        }
        return allowed;
    }

    private bool Localized(string field) => _type.HasVariants && _type.FindField(field) is { Localized: true };
}
