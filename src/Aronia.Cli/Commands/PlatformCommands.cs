using System.CommandLine;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Cli.Output;

namespace Aronia.Cli.Commands;

/// <summary>
/// <c>jobs</c>, <c>webhooks</c> and <c>env</c>: the platform's declared jobs and webhooks (docs/spec/10-platform.md) and the
/// database's environment identity (docs/spec/11-dx-testing.md#environment-sync), thin verbs over their operations.
/// </summary>
internal static class PlatformCommands
{
    public static IEnumerable<Command> Create(CliContext context, Func<CliOutput> output)
    {
        yield return Jobs(context, output);
        yield return Webhooks(context, output);
        yield return Environment(context, output);
    }

    private static Command Environment(CliContext context, Func<CliOutput> output)
    {
        var status = new Command("status", "The database's environment identity beside the host's, and whether it runs in restored mode (system.status).");
        Verb.Connected(status, context, output, async (parse, connection, ct) =>
        {
            var data = (await Exec.RunAsync(connection, "system.status", [], new ExecOptions(), ct).ConfigureAwait(false)).Data;
            var identity = data?["identity"];
            var text = identity is null
                ? $"Not checked ({data?["restored"]})."
                : $"database {identity["id"]}: {identity["name"]} ({identity["kind"]}); this host is {identity["configuredName"]} ({identity["configuredKind"]})"
                  + ((bool?)identity["restored"] == true
                      ? (bool?)identity["outboundOn"] == true ? "\nrestored from another environment; outbound work stays on (production policy)" : $"\nrestored mode: jobs, webhooks, email and embeddings are off until {Invocation.Prefix} env adopt"
                      : "");
            return Exec.Print(output(), identity ?? data, text: text);
        });

        var keepCredentials = new Option<bool>("--keep-credentials")
        {
            Description = "Keep the tokens, connections, sessions, service client secrets and unused invitation and recovery links that came with the copy (outside production they are revoked, all but the token making this call, and the links expire).",
        };
        var adopt = new Command("adopt", "Make a database restored from another environment this one's (environment.adopt): a new identity and outbound work on; outside production the restored API webhooks are disabled, unsent deliveries dropped, queued job runs failed, recovery requests cleared and the copy's credentials revoked (but the token making the call), confirmed with the token from a dry run.")
        {
            keepCredentials,
        };
        var write = Common.WriteOptions.Add(adopt);
        Verb.Connected(adopt, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject();
            if (parse.GetValue(keepCredentials))
            {
                input["keepCredentials"] = true;
            }
            var data = (await Exec.RunAsync(connection, "environment.adopt", input, write.From(parse), ct).ConfigureAwait(false)).Data;
            var quieted = data?["quieted"];
            return Exec.Print(output(), data, text: quieted is null
                ? $"The database is {data?["name"]} ({data?["kind"]})'s already: nothing to adopt."
                : (string?)data?["kind"] == "production"
                    ? $"Adopted as {data?["name"]} ({data?["kind"]}), id {data?["id"]}: a production host turns nothing off."
                    : $"Adopted as {data?["name"]} ({data?["kind"]}), id {data?["id"]}: {quieted["webhooks"]} webhook(s) disabled, {quieted["deliveries"]} delivery(ies) dropped, {quieted["jobRuns"]} job run(s) failed, {quieted["recoveryRequests"]} recovery request(s) cleared; " +
                      $"{quieted["tokens"]} token(s), {quieted["connections"]} connection(s) and {quieted["sessions"]} session(s) revoked, {quieted["clientSecrets"]} service client secret(s) cleared, {quieted["links"]} unused invitation or recovery link(s) expired" +
                      (quieted["keptToken"] is JsonValue kept ? $" (the token making this call, {kept}, stays: revoke it once signed in another way if it came with the copy)." : "."));
        });
        return new Command("env", "The database's environment: its identity, and adopting a restored copy (restored mode keeps jobs, webhooks and outbound integrations off until then).") { status, adopt };
    }

    private static Command Jobs(CliContext context, Func<CliOutput> output)
    {
        var list = new Command("ls", "List the declared jobs: schedule, whether destructive, the next run and the latest (jobs.list).");
        Verb.Connected(list, context, output, async (parse, connection, ct) =>
        {
            var data = (await Exec.RunAsync(connection, "jobs.list", [], new ExecOptions(), ct).ConfigureAwait(false)).Data;
            var text = new StringBuilder($"scheduler {((bool?)data?["schedulerOn"] == true ? "on" : "off")} in this process\n");
            foreach (var job in data?["items"]?.AsArray() ?? [])
            {
                text.Append($"{job!["name"],-22} {job["schedule"] ?? "by hand",-14} {((bool?)job["destructive"] == true ? "destructive " : "")}next {job["nextRunAt"] ?? "-"}, last {job["lastRun"]?["state"] ?? "never"}\n");
            }
            return Exec.Print(output(), data, text: text.ToString().TrimEnd());
        });

        var name = new Argument<string>("name") { Description = "The job (aronia jobs ls)." };
        var show = new Command("show", "A job and its recent runs (jobs.get).") { name };
        Verb.Connected(show, context, output, async (parse, connection, ct) =>
        {
            var data = (await Exec.RunAsync(connection, "jobs.get", new JsonObject { ["job"] = parse.GetValue(name) }, new ExecOptions(), ct).ConfigureAwait(false)).Data;
            return Exec.Print(output(), data);
        });

        var runName = new Argument<string>("name") { Description = "The job (aronia jobs ls)." };
        var allowDestructive = new Option<bool>("--allow-destructive") { Description = "Run a destructive job (one that removes data). Nothing else implies it." };
        var noWait = Common.NoWait();
        var run = new Command("run", "Queue a run of a job now and follow it to its end (jobs.run, then jobs.getRun); a worker runs it.") { runName, allowDestructive, noWait };
        Verb.Connected(run, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject { ["job"] = parse.GetValue(runName) };
            if (parse.GetValue(allowDestructive))
            {
                input["allowDestructive"] = true;
            }
            var queued = (await Exec.RunAsync(connection, "jobs.run", input, new ExecOptions(), ct).ConfigureAwait(false)).Data!;
            var current = queued;
            var delay = TimeSpan.FromMilliseconds(250);
            var waited = TimeSpan.Zero;
            while (!parse.GetValue(noWait) && (string?)current["state"] is "queued" or "running" && waited < TimeSpan.FromMinutes(10))
            {
                await context.Delay(delay, ct).ConfigureAwait(false);
                waited += delay;
                delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 2000));
                current = (await Exec.RunAsync(connection, "jobs.getRun", new JsonObject { ["run"] = (string?)queued["id"] }, new ExecOptions(), ct).ConfigureAwait(false)).Data!;
            }
            return Exec.Print(output(), current, text: $"{current["job"]} run {current["id"]}: {current["state"]}{(current["error"] is JsonValue e ? $" ({e})" : "")}");
        });
        return new Command("jobs", "Declared jobs: list them, show one, run one by hand.") { list, show, run };
    }

    private static Command Webhooks(CliContext context, Func<CliOutput> output)
    {
        var list = new Command("ls", "List the webhooks: kind, URL, events, whether enabled (webhooks.list).");
        Verb.Connected(list, context, output, async (parse, connection, ct) =>
        {
            var data = (await Exec.RunAsync(connection, "webhooks.list", [], new ExecOptions(), ct).ConfigureAwait(false)).Data;
            var text = new StringBuilder();
            foreach (var hook in data?["items"]?.AsArray() ?? [])
            {
                text.Append($"{hook!["id"]} {hook["name"]} ({hook["kind"]}, {hook["source"]}) {hook["url"]} {((bool?)hook["enabled"] == true ? "enabled" : $"disabled: {hook["disabledReason"]}")}\n");
            }
            return Exec.Print(output(), data, text: text.Length == 0 ? "No webhooks." : text.ToString().TrimEnd());
        });

        var testId = new Argument<string>("id") { Description = "The webhook's id (aronia webhooks ls)." };
        var test = new Command("test", "Send a signed webhook.test message to a webhook now and show the receiver's response (webhooks.test).") { testId };
        var write = Common.WriteOptions.Add(test);
        Verb.Connected(test, context, output, async (parse, connection, ct) =>
        {
            var data = (await Exec.RunAsync(connection, "webhooks.test", new JsonObject { ["webhook"] = parse.GetValue(testId) }, write.From(parse), ct).ConfigureAwait(false)).Data;
            return Exec.Print(output(), data, text: $"{data?["state"]}: HTTP {data?["lastStatus"]?.ToString() ?? "-"} {data?["lastError"]}".TrimEnd());
        });

        var deliveriesId = new Argument<string>("id") { Description = "The webhook's id." };
        var deliveries = new Command("deliveries", "A webhook's recent deliveries: state, attempts, the last response (webhooks.deliveries).") { deliveriesId };
        Verb.Connected(deliveries, context, output, async (parse, connection, ct) =>
        {
            var data = (await Exec.RunAsync(connection, "webhooks.deliveries", new JsonObject { ["webhook"] = parse.GetValue(deliveriesId) }, new ExecOptions(), ct).ConfigureAwait(false)).Data;
            return Exec.Print(output(), data);
        });
        return new Command("webhooks", "Webhooks: list them, send a test message, show deliveries. Create, change and redeliver with aronia op webhooks.*.") { list, test, deliveries };
    }
}
