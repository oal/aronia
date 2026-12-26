using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Aronia.Cli.Plans;

/// <summary>
/// The kinds of values a plan file holds (docs/spec/08-agents.md#plans), for <c>export --into</c>, which reads the file
/// itself where <c>apply</c> sends it to the host. It refuses what applying the plan would refuse for its shape (the
/// host's input binding and <c>ApplyPlan.Validate</c>, and the directives in field values), and nothing applying takes.
/// What depends on the model or the database (types, fields, entries, limits) isn't looked at.
/// </summary>
internal static class PlanShape
{
    private static readonly string[] Actions = ["create", "set", "move", "delete", "unpublish"];

    public static void Check(JsonObject plan, string display)
    {
        var shape = new Reader(display);
        shape.Nul(plan, "");
        foreach (var (name, value) in plan)
        {
            var at = "/" + Escape(name);
            switch (name)
            {
                case "version":
                    shape.Require(value is JsonValue number && number.GetValueKind() == JsonValueKind.Number
                        && int.TryParse(number.ToJsonString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _), at, "a whole number", value);
                    break;
                case "namespace":
                    shape.Uuid(value, at);
                    break;
                case "changeset":
                    shape.Changeset(value, at);
                    break;
                case "steps":
                    shape.Steps(value, at);
                    break;
                case "publish":
                    shape.Require(value is JsonValue flag && flag.GetValueKind() is JsonValueKind.True or JsonValueKind.False, at, "true or false", value);
                    break;
                default:
                    throw shape.Refuse(at, "isn't a property of a plan (version, namespace, changeset, steps, publish).");
            }
        }
    }

    private sealed class Reader(string display)
    {
        public CliProblemException Refuse(string at, string what) =>
            new(new CliProblem("usage", "badPlan", $"{display}: {(at.Length <= 200 ? at : at[..200] + "…")} {what}", Hint: "See docs/spec/08-agents.md#plans."));

        public void Require(bool holds, string at, string expected, JsonNode? value)
        {
            if (!holds)
            {
                throw Refuse(at, $"must be {expected}, not {KindOf(value)}.");
            }
        }

        /// <summary>No input may carry a NUL character, and a file's path can't.</summary>
        public void Nul(JsonNode? node, string at)
        {
            switch (node)
            {
                case JsonObject o:
                    foreach (var (name, value) in o)
                    {
                        if (name.Contains('\0', StringComparison.Ordinal))
                        {
                            throw Refuse(at.Length == 0 ? "/" : at, "has a name with a NUL character in it.");
                        }
                        Nul(value, $"{at}/{Escape(name)}");
                    }
                    break;
                case JsonArray a:
                    for (var i = 0; i < a.Count; i++)
                    {
                        Nul(a[i], $"{at}/{i}");
                    }
                    break;
                default:
                    if (Text(node) is { } text && text.Contains('\0', StringComparison.Ordinal))
                    {
                        throw Refuse(at, "holds a NUL character.");
                    }
                    break;
            }
        }

        private void String(JsonNode? value, string at) => Require(Text(value) is not null, at, "a text", value);

        private void OptionalString(JsonNode? value, string at)
        {
            if (value is not null)
            {
                String(value, at);
            }
        }

        public void Uuid(JsonNode? value, string at)
        {
            if (value is null)
            {
                return;
            }
            String(value, at);
            if (!Guid.TryParseExact(Text(value), "D", out _))
            {
                throw Refuse(at, "must be a UUID.");
            }
        }

        public void Changeset(JsonNode? value, string at)
        {
            if (value is null)
            {
                return;
            }
            Require(value is JsonObject, at, "a mapping", value);
            var changeset = (JsonObject)value;
            String(changeset["title"], at + "/title");
            foreach (var (name, property) in changeset)
            {
                switch (name)
                {
                    case "title":
                        break;
                    case "description":
                        OptionalString(property, at + "/description");
                        break;
                    case "id":
                        Uuid(property, at + "/id");
                        break;
                    default:
                        throw Refuse($"{at}/{Escape(name)}", "isn't a property of a changeset (title, description, id).");
                }
            }
        }

        public void Steps(JsonNode? value, string at)
        {
            // None, as applying reads a null.
            if (value is null)
            {
                return;
            }
            Require(value is JsonArray, at, "a list", value);
            var steps = (JsonArray)value;
            for (var i = 0; i < steps.Count; i++)
            {
                Step(steps[i], $"{at}/{i}");
            }
        }

        private void Step(JsonNode? value, string at)
        {
            Require(value is JsonObject, at, "a mapping", value);
            var step = (JsonObject)value!;
            foreach (var (name, property) in step)
            {
                var place = $"{at}/{Escape(name)}";
                switch (name)
                {
                    case "create" or "key" or "site" or "locale" or "mode":
                        OptionalString(property, place);
                        break;
                    case "id":
                        Uuid(property, place);
                        break;
                    case "set" or "move" or "delete" or "unpublish" or "after" or "before":
                        Target(property, place, parent: false);
                        break;
                    case "parent":
                        Target(property, place, parent: true);
                        break;
                    case "fields":
                        Fields(property, place);
                        break;
                    case "visibility" when property is not null:
                        Require(property is JsonArray, place, "a list", property);
                        var names = (JsonArray)property;
                        for (var i = 0; i < names.Count; i++)
                        {
                            String(names[i], $"{place}/{i}");
                        }
                        break;
                    case "visibility":
                        break;
                    case "publishedAt" when property is not null:
                        String(property, place);
                        if (!DateTimeOffset.TryParse(Text(property), CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                        {
                            throw Refuse(place, "must be a time, such as 2027-03-01T09:30:00Z.");
                        }
                        break;
                    case "publishedAt":
                        break;
                    default:
                        throw Refuse(place, "isn't a property of a step.");
                }
            }
            if (!Actions.Any(a => step[a] is not null))
            {
                throw Refuse(at, "names none of create, set, move, delete or unpublish.");
            }
        }

        /// <summary>A target is an id, <c>{ $key }</c> or <c>{ id }</c>; a parent may be <c>{ path, locale? }</c>.</summary>
        private void Target(JsonNode? value, string at, bool parent)
        {
            if (value is null)
            {
                return;
            }
            if (value is not JsonObject target)
            {
                Require(Text(value) is not null, at, "an id or a mapping", value);
                if (!Guid.TryParse(Text(value), out _))
                {
                    throw Refuse(at, "must be an id, { $key: … } or { id: … }.");
                }
                return;
            }
            foreach (var (name, property) in target)
            {
                var place = $"{at}/{Escape(name)}";
                if (name is not ("$key" or "id") && !(parent && name is "path" or "locale"))
                {
                    throw Refuse(place, "isn't a property of a target.");
                }
                if (property is not null || name != "locale")
                {
                    String(property, place);
                }
            }
            if (target["$key"] is null && !(parent && target["path"] is not null))
            {
                if (target["id"] is not { } id || !Guid.TryParse(Text(id), out _))
                {
                    throw Refuse(at, parent ? "must name an entry: { $key: … }, { id: … } or { path: … }." : "must name an entry: { $key: … } or { id: … }.");
                }
            }
        }

        private void Fields(JsonNode? value, string at)
        {
            if (value is null)
            {
                return;
            }
            Require(value is JsonObject, at, "a mapping", value);
            foreach (var (name, field) in (JsonObject)value)
            {
                if (name.StartsWith('$'))
                {
                    throw Refuse($"{at}/{Escape(name)}", "isn't a field: a name starting with '$' goes in a field's value.");
                }
                Value(field, $"{at}/{Escape(name)}");
            }
        }

        /// <summary>A field's value: any JSON, but for the names starting with <c>$</c>, which are the plan's own.</summary>
        private void Value(JsonNode? value, string at)
        {
            switch (value)
            {
                case JsonArray a:
                    for (var i = 0; i < a.Count; i++)
                    {
                        Value(a[i], $"{at}/{i}");
                    }
                    break;
                case JsonObject o when o.ContainsKey(PlanAssets.ReservedKey):
                    throw Refuse($"{at}/{PlanAssets.ReservedKey}", "isn't a plan key.");
                case JsonObject o when o.ContainsKey("$asset"):
                    Asset(o, at);
                    break;
                case JsonObject o when o.ContainsKey("$blob"):
                    if (Text(o["$blob"]) is not { Length: > 1 } file || file[0] != '@')
                    {
                        throw Refuse(at + "/$blob", "must name a file: \"@files/hero.jpg\".");
                    }
                    Siblings(o, at, "$blob");
                    break;
                case JsonObject o when o.Count == 1 && o.First().Key is "$key" or "$markdown" or "$html":
                    var (directive, text) = o.First();
                    String(text, $"{at}/{directive}");
                    break;
                case JsonObject o:
                    foreach (var (name, child) in o)
                    {
                        if (name.StartsWith('$'))
                        {
                            throw Refuse($"{at}/{Escape(name)}", name is "$key" or "$markdown" or "$html" ? "must be the only name in its mapping." : "isn't a plan directive.");
                        }
                        Value(child, $"{at}/{Escape(name)}");
                    }
                    break;
            }
        }

        private void Asset(JsonObject value, string at)
        {
            var spec = value["$asset"];
            if (spec is JsonObject blob)
            {
                String(blob["sha256"], at + "/$asset/sha256");
                OptionalString(blob["name"], at + "/$asset/name");
            }
            else
            {
                Require(Text(spec) is not null, at + "/$asset", "a file (\"@files/hero.jpg\") or an uploaded blob's sha256", spec);
            }
            OptionalString(value["type"], at + "/type");
            Siblings(value, at, "$asset");
        }

        /// <summary>The other properties beside <c>$asset</c> or <c>$blob</c>: the asset's or the blob's own.</summary>
        private void Siblings(JsonObject value, string at, string directive)
        {
            foreach (var (name, child) in value)
            {
                if (name == directive || (directive == "$asset" && name == "type"))
                {
                    continue;
                }
                if (name.StartsWith('$'))
                {
                    throw Refuse($"{at}/{Escape(name)}", $"can't stand beside {directive}.");
                }
                Value(child, $"{at}/{Escape(name)}");
            }
        }
    }

    private static string? Text(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private static string Escape(string name) => name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    private static string KindOf(JsonNode? node) => node switch
    {
        null => "empty",
        JsonObject => "a mapping",
        JsonArray => "a list",
        _ => node.GetValueKind() switch
        {
            JsonValueKind.Number => "a number",
            JsonValueKind.True or JsonValueKind.False => "true or false",
            _ => "a text",
        },
    };
}
