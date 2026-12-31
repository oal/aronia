using System.CommandLine;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Cli.Output;

namespace Aronia.Cli.Commands;

/// <summary><c>aronia schema status|plan|apply</c> (docs/spec/04-schema.md#applying-plans), over <c>schema.get</c>, <c>schema.plan</c> and <c>schema.apply</c>.</summary>
internal static class SchemaCommands
{
    public static Command Create(CliContext context, Func<CliOutput> output)
    {
        var status = new Command("status", "Whether the host has applied the code's schema, and what a schema apply would do (schema.get, schema.plan).");
        Verb.Connected(status, context, output, async (parse, connection, ct) =>
        {
            var data = await StatusAsync(connection, ct).ConfigureAwait(false);
            return Exec.Print(output(), data, full: true, text: StatusText(data));
        });

        var plan = new Command("plan", "The schema plan (schema.plan): the steps from the applied manifest to the code's, each consumer-safe or breaking, destructive or not.");
        Verb.Connected(plan, context, output, async (parse, connection, ct) =>
        {
            var result = await Exec.RunAsync(connection, "schema.plan", [], new ExecOptions(), ct).ConfigureAwait(false);
            return Exec.Print(output(), result.Data, full: true, text: PlanText(result.Data?["plan"], (bool?)result.Data?["upToDate"] == true));
        });

        var expected = new Option<string?>("--expected-hash") { Description = "The manifest hash you reviewed; refused if the code's differs.", HelpName = "hash" };
        var destructive = new Option<bool>("--allow-destructive") { Description = "Apply destructive steps (prunes) too; outside development the plan must be one a person approved (--plan)." };
        var approvedPlan = new Option<string?>("--plan") { Description = "The approved plan's hash (from aronia schema plan); implies --allow-destructive. Refused if the plan changed since.", HelpName = "hash" };
        var apply = new Command("apply", "Apply the schema plan (schema.apply). Destructive steps need --allow-destructive and a confirmation, and outside development an approved plan (--plan).")
        {
            expected, destructive, approvedPlan,
        };
        var write = Common.WriteOptions.Add(apply);
        Verb.Connected(apply, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject();
            ContentCommands.Put(input, "expectedHash", parse.GetValue(expected));
            if (parse.GetValue(destructive) || parse.GetValue(approvedPlan) is not null)
            {
                input["allowDestructive"] = true;
            }
            ContentCommands.Put(input, "plan", parse.GetValue(approvedPlan));
            var result = await Exec.RunAsync(connection, "schema.apply", input, write.From(parse), ct).ConfigureAwait(false);
            return Exec.Print(output(), result.Data, full: true, text: $"{((bool?)result.Data?["applied"] == true ? "Applied" : "Nothing applied")} ({result.Data?["hash"]}).\n{PlanText(result.Data?["plan"], false)}");
        });
        var noBrowser = new Option<bool>("--no-browser") { Description = "Print the approval page's address instead of opening it." };
        var approve = new Command("approve",
            "Open the schema plan's approval page in the browser, where a person approves it with their passkey (outside development, destructive steps apply only as an approved plan). The CLI itself can't approve.")
        {
            noBrowser,
        };
        Verb.Connected(approve, context, output, async (parse, connection, ct) =>
        {
            var result = await Exec.RunAsync(connection, "schema.plan", [], new ExecOptions(), ct).ConfigureAwait(false);
            var path = (string?)result.Data?["approvalPath"] ?? "admin/schema/plans/" + Uri.EscapeDataString((string?)result.Data?["planHash"] ?? "");
            var url = Host.HostAddresses.Page(connection.BaseUrl, path) ?? throw Host.HostAddresses.Elsewhere(connection.BaseUrl, "an approval page");
            var opened = !parse.GetValue(noBrowser) && context.OpenBrowser(url);
            var data = new JsonObject { ["planHash"] = result.Data?["planHash"]?.DeepClone(), ["approved"] = result.Data?["approved"]?.DeepClone(), ["approvalUrl"] = url, ["opened"] = opened };
            return Exec.Print(output(), data, text: (opened ? $"Opened {url}" : $"Approve the plan in a browser: {url}") + $"\nThen apply it: {Invocation.Prefix} schema apply --plan {result.Data?["planHash"]}");
        });
        return new Command("schema", "The host's schema: status, plan, approve and apply.") { status, plan, approve, apply };
    }

    public static async Task<JsonObject> StatusAsync(Host.Connection connection, CancellationToken ct)
    {
        var schema = await Exec.RunAsync(connection, "schema.get", [], new ExecOptions(), ct).ConfigureAwait(false);
        var plan = await Exec.RunAsync(connection, "schema.plan", [], new ExecOptions(), ct).ConfigureAwait(false);
        var steps = plan.Data?["plan"]?["steps"]?.AsArray() ?? [];
        var retired = new JsonArray();
        foreach (var type in schema.Data?["manifest"]?["types"]?.AsArray() ?? [])
        {
            if ((bool?)type!["retired"] == true)
            {
                retired.Add((JsonNode)$"{type["key"]}");
            }
            foreach (var field in type["fields"]?.AsArray() ?? [])
            {
                if ((bool?)field!["retired"] == true)
                {
                    retired.Add((JsonNode)$"{type["key"]}.{field["key"]}");
                }
            }
        }
        return new JsonObject
        {
            ["hash"] = schema.Data?["hash"]?.DeepClone(),
            ["applied"] = schema.Data?["applied"]?.DeepClone(),
            ["appliedHash"] = schema.Data?["appliedHash"]?.DeepClone(),
            ["upToDate"] = plan.Data?["upToDate"]?.DeepClone(),
            ["pending"] = steps.Count,
            ["steps"] = steps.DeepClone(),
            ["retired"] = retired,
        };
    }

    private static string StatusText(JsonObject data)
    {
        var text = new StringBuilder((bool?)data["upToDate"] == true ? $"Up to date ({data["hash"]})." : $"{data["pending"]} pending step(s): run {Invocation.Prefix} schema apply.");
        if (data["retired"] is JsonArray { Count: > 0 } retired)
        {
            text.Append($"\nretired (served until pruned): {string.Join(", ", retired.Select(r => (string?)r))}");
        }
        return text.ToString();
    }

    private static string PlanText(JsonNode? plan, bool upToDate)
    {
        if (upToDate)
        {
            return "Up to date: nothing to apply.";
        }
        var text = new StringBuilder();
        foreach (var step in plan?["steps"]?.AsArray() ?? [])
        {
            text.Append($"- {step!["kind"] ?? step["action"]} {step["type"]}{(step["field"] is { } f ? "." + f : "")}{((bool?)step["destructive"] == true ? " (destructive)" : "")}{((bool?)step["breaking"] == true ? " (breaking)" : "")}\n");
        }
        return text.Length == 0 ? "(no steps)" : text.ToString().TrimEnd();
    }
}
