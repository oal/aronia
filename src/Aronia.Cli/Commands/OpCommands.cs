using System.CommandLine;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Cli.Output;

namespace Aronia.Cli.Commands;

/// <summary>
/// <c>aronia op</c> and <c>aronia ops</c>: every operation in the host's catalog, modules' included, bound from
/// <c>GET /operations</c> (docs/spec/08-agents.md#commands-outline). Nothing about an operation is known in advance.
/// </summary>
internal static class OpCommands
{
    public static IEnumerable<Command> Create(CliContext context, Func<CliOutput> output)
    {
        yield return Op(context, output);
        yield return Ops(context, output);
    }

    private static Command Op(CliContext context, Func<CliOutput> output)
    {
        var name = new Argument<string>("name") { Description = "The operation (aronia ops lists them), such as entries.get." };
        var values = new Argument<string[]>("property=value") { Description = "Input properties, parsed by the operation's input schema (JSON for objects and lists).", Arity = ArgumentArity.ZeroOrMore };
        var input = new Option<string?>("--input", "-i") { Description = "The whole input as JSON: inline, @file, or - for stdin. property=value arguments go on top.", HelpName = "json" };
        var noWait = Common.NoWait();
        var full = Common.Full();
        var command = new Command("op", "Run any operation in the host's catalog by name, with its input as JSON or property=value arguments.") { name, values, input, noWait, full };
        var write = Common.WriteOptions.Add(command);
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            await connection.SignInAsync(ct).ConfigureAwait(false);
            var catalog = await connection.CatalogAsync(ct).ConfigureAwait(false);
            var operation = catalog.Get(parse.GetValue(name)!);
            var body = parse.GetValue(input) is { } json ? Exec.ParseObject(Exec.ReadValue(context, json), "--input") : [];
            foreach (var assignment in parse.GetValue(values) ?? [])
            {
                var eq = assignment.IndexOf('=');
                if (eq <= 0)
                {
                    throw new CliProblemException(new CliProblem("usage", "badInput", $"'{assignment}' isn't property=value.", Hint: $"See {Invocation.Prefix} ops {operation.Name} for its input."));
                }
                var property = assignment[..eq];
                var schema = operation.Input?["properties"]?[property] as JsonObject;
                if (schema is null)
                {
                    var known = (operation.Input?["properties"] as JsonObject)?.Select(p => p.Key).ToList() ?? [];
                    var close = Suggestions.Closest(property, known);
                    throw new CliProblemException(new CliProblem("usage", "unknownProperty", $"'{operation.Name}' has no input property '{property}'.",
                        Hint: close is not null ? $"Did you mean '{close}'?" : $"Its properties are: {string.Join(", ", known)}.",
                        Details: new JsonObject { ["suggestions"] = new JsonArray(close is null ? [] : [(JsonNode)close]) }));
                }
                body[property] = Coerce(schema, Exec.ReadValue(context, assignment[(eq + 1)..]));
            }
            var result = await Exec.RunAsync(connection, operation.Name, body, write.From(parse) with { Wait = !parse.GetValue(noWait) }, ct).ConfigureAwait(false);
            return Exec.Print(output(), result.Data, parse.GetValue(full));
        });
        return command;
    }

    /// <summary>A property's value by its JSON Schema type: numbers, booleans, JSON for objects and arrays, text otherwise.</summary>
    private static JsonNode? Coerce(JsonObject schema, string text)
    {
        var types = schema["type"] switch
        {
            JsonArray array => array.Select(t => (string?)t).ToList(),
            JsonValue value => [(string?)value],
            _ => [],
        };
        if (text == "null" && types.Contains("null"))
        {
            return null;
        }
        if (types.Contains("integer") && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer))
        {
            return integer;
        }
        if (types.Contains("number") && decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var number))
        {
            return number;
        }
        if (types.Contains("boolean") && bool.TryParse(text, out var flag))
        {
            return flag;
        }
        var trimmed = text.TrimStart();
        if ((types.Contains("object") || types.Contains("array") || types.Count == 0) && (trimmed.StartsWith('{') || trimmed.StartsWith('[')))
        {
            try
            {
                return JsonNode.Parse(text);
            }
            catch (System.Text.Json.JsonException e)
            {
                throw new CliProblemException(new CliProblem("usage", "badInput", $"'{text}' isn't valid JSON: {e.Message}"));
            }
        }
        if (types.Contains("array"))
        {
            return new JsonArray([.. text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(v => (JsonNode)v)]);
        }
        return text;
    }

    private static Command Ops(CliContext context, Func<CliOutput> output)
    {
        var name = new Argument<string?>("name") { Description = "Describe one operation: its input schema, examples and problem reasons.", Arity = ArgumentArity.ZeroOrOne };
        var command = new Command("ops", "List the host's operations (GET /operations) with their effect and summary, or describe one.") { name };
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            await connection.SignInAsync(ct).ConfigureAwait(false);
            var catalog = await connection.CatalogAsync(ct).ConfigureAwait(false);
            if (parse.GetValue(name) is { } one)
            {
                var operation = catalog.Get(one);
                var description = System.Text.Json.JsonSerializer.SerializeToNode(operation, CliJsonContext.Default.CatalogOperation)!.AsObject();
                description.Remove("needsConfirmation");
                description.Remove("isRead");
                var text = new StringBuilder($"{operation.Name} ({operation.Effect}, {operation.Scope}){(operation.Http is { } h ? $"  {h.Method} {h.Path}" : "")}\n{operation.Summary}\n");
                foreach (var (property, schema) in operation.Input?["properties"] as JsonObject ?? [])
                {
                    var required = operation.Input?["required"] is JsonArray req && req.Any(r => (string?)r == property);
                    text.Append($"  {property}{(required ? " (required)" : "")}: {schema?["type"]?.ToJsonString() ?? "any"}\n");
                }
                foreach (var example in operation.Examples)
                {
                    text.Append($"example: {example.Summary}\n  {Invocation.Prefix} op {operation.Name} --input '{example.Input.ToJsonString()}'\n");
                }
                return Exec.Print(output(), description, full: true, text: text.ToString().TrimEnd());
            }
            var items = new JsonArray([.. catalog.Operations.Select(o => (JsonNode)new JsonObject
            {
                ["name"] = o.Name,
                ["effect"] = o.Effect,
                ["scope"] = o.Scope,
                ["summary"] = o.Summary,
                ["input"] = o.Input?.DeepClone(),
            })]);
            return Exec.Print(output(), new JsonObject { ["items"] = items, ["catalogHash"] = catalog.Hash }, full: true,
                text: string.Join('\n', catalog.Operations.Select(o => $"{o.Name,-28} {o.Effect,-11} {o.Summary}")));
        });
        return command;
    }
}
