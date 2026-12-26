using System.Text.Json;
using System.Text.Json.Nodes;

namespace Aronia.Cli.Plans;

/// <summary>
/// The kinds of the values <c>export --into</c> reads in a plan file (docs/spec/08-agents.md#plans). <c>apply</c> sends the
/// file to the host, which judges it; export reads it itself, so it refuses a wrong kind where it would take one, and only
/// what the host refuses too. It has no list of the properties or directives a plan may hold: a host newer than this CLI may
/// take more, so every name it doesn't read is left alone.
/// </summary>
internal static class PlanShape
{
    private static readonly string[] Targets = ["set", "move", "delete", "unpublish", "parent", "after", "before"];

    public static void Check(JsonObject plan, string display)
    {
        var shape = new Reader(display);
        shape.Uuid(plan["namespace"], "/namespace");
        if (!plan.TryGetPropertyValue("steps", out var value))
        {
            return;
        }
        shape.Require(value is JsonArray, "/steps", "a list", value);
        var steps = (JsonArray)value!;
        for (var i = 0; i < steps.Count; i++)
        {
            shape.Step(steps[i], $"/steps/{i}");
        }
    }

    private sealed class Reader(string display)
    {
        private CliProblemException Refuse(string at, string what) =>
            new(new CliProblem("usage", "badPlan", $"{display}: {(at.Length <= 200 ? at : at[..200] + "…")} {what}", Hint: "See docs/spec/08-agents.md#plans."));

        public void Require(bool holds, string at, string expected, JsonNode? value)
        {
            if (!holds)
            {
                throw Refuse(at, $"must be {expected}, not {KindOf(value)}.");
            }
        }

        private void OptionalString(JsonNode? value, string at) => Require(value is null || Text(value) is not null, at, "a text", value);

        /// <summary>A UUID as the host's input takes one (with hyphens), or nothing.</summary>
        public void Uuid(JsonNode? value, string at)
        {
            OptionalString(value, at);
            if (value is not null && !Guid.TryParseExact(Text(value), "D", out _))
            {
                throw Refuse(at, "must be a UUID.");
            }
        }

        public void Step(JsonNode? value, string at)
        {
            Require(value is JsonObject, at, "a mapping", value);
            var step = (JsonObject)value!;
            OptionalString(step["create"], at + "/create");
            OptionalString(step["key"], at + "/key");
            OptionalString(step["locale"], at + "/locale");
            Uuid(step["id"], at + "/id");
            foreach (var name in Targets)
            {
                Target(step[name], $"{at}/{name}");
            }
            if (step["fields"] is { } fields)
            {
                Require(fields is JsonObject, at + "/fields", "a mapping", fields);
                Directives(fields, at + "/fields");
            }
        }

        /// <summary>A target is an id (in any form a GUID is written in) or a mapping that names one by <c>$key</c> or <c>id</c>.</summary>
        private void Target(JsonNode? value, string at)
        {
            if (value is JsonObject target)
            {
                OptionalString(target["$key"], at + "/$key");
                Id(target["id"], at + "/id");
            }
            else
            {
                Require(value is null || Text(value) is not null, at, "an id or a mapping", value);
                Id(value, at);
            }
        }

        private void Id(JsonNode? value, string at)
        {
            OptionalString(value, at);
            if (value is not null && !Guid.TryParse(Text(value), out _))
            {
                throw Refuse(at, "must be an id.");
            }
        }

        /// <summary>The directives export follows, wherever they are in a step's fields.</summary>
        private void Directives(JsonNode? value, string at)
        {
            switch (value)
            {
                case JsonArray a:
                    for (var i = 0; i < a.Count; i++)
                    {
                        Directives(a[i], $"{at}/{i}");
                    }
                    break;
                case JsonObject o:
                    if (o.ContainsKey(PlanAssets.ReservedKey))
                    {
                        throw Refuse(at, $"uses '{PlanAssets.ReservedKey}', which isn't a plan key.");
                    }
                    if (o.TryGetPropertyValue("$asset", out var asset))
                    {
                        Require(asset is JsonObject || Text(asset) is not null, at + "/$asset", "a file (\"@files/hero.jpg\") or an uploaded blob", asset);
                    }
                    else if (o.Count == 1 && o.First() is { Key: "$markdown" or "$html" } only)
                    {
                        Require(Text(only.Value) is not null, $"{at}/{only.Key}", "a text", only.Value);
                    }
                    foreach (var (name, child) in o)
                    {
                        Directives(child, $"{at}/{Escape(name)}");
                    }
                    break;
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
