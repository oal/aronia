using System.CommandLine;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Cli.Output;

namespace Aronia.Cli.Commands;

/// <summary>
/// <c>jobs</c>, <c>handlers</c>, <c>webhooks</c> and <c>env</c>: the platform's declared jobs, event handlers and webhooks (docs/spec/10-platform.md) and the
/// database's environment identity (docs/spec/11-dx-testing.md#environment-sync), thin verbs over their operations.
/// </summary>
internal static class PlatformCommands
{
    public static IEnumerable<Command> Create(CliContext context, Func<CliOutput> output)
    {
        yield return Jobs(context, output);
        yield return Handlers(context, output);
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
        var jobInput = new Option<string?>("--input")
        {
            Description = "The run's input, for a job with input: JSON inline, @file.json or - for stdin, checked against the schema aronia jobs show prints.",
        };
        var noWait = Common.NoWait();
        var run = new Command("run", "Queue a run of a job now and follow it to its end (jobs.run, then jobs.getRun); a worker runs it.") { runName, allowDestructive, jobInput, noWait };
        Verb.Connected(run, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject { ["job"] = parse.GetValue(runName) };
            if (parse.GetValue(allowDestructive))
            {
                input["allowDestructive"] = true;
            }
            if (parse.GetValue(jobInput) is { } raw)
            {
                input["input"] = ParseJson(Exec.ReadValue(context, raw), "--input");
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

    /// <summary>Any JSON value (a job's input may be an object, or something else its schema allows).</summary>
    private static JsonNode? ParseJson(string text, string what)
    {
        try
        {
            return JsonNode.Parse(text);
        }
        catch (System.Text.Json.JsonException e)
        {
            throw new CliProblemException(new CliProblem("usage", "badInput", $"{what} must be JSON: {e.Message}",
                Hint: "Pass JSON inline ('{\"entry\": \"…\"}'), from a file (@input.json) or from stdin (-)."));
        }
    }

    private static Command Handlers(CliContext context, Func<CliOutput> output)
    {
        var list = new Command("ls", "List the event handlers: events, cursor and lag, parked events, the failing event one waits on, and handlers no longer declared (handlers.list).");
        Verb.Connected(list, context, output, async (parse, connection, ct) =>
        {
            var data = (await Exec.RunAsync(connection, "handlers.list", [], new ExecOptions(), ct).ConfigureAwait(false)).Data;
            var text = new StringBuilder($"event handlers {((bool?)data?["runnerOn"] == true ? "run" : "don't run")} in this process" +
                ((bool?)data?["restored"] == true ? $"; restored mode holds them back until {Invocation.Prefix} env adopt" : "") + "\n");
            foreach (var handler in data?["items"]?.AsArray() ?? [])
            {
                var events = string.Join(",", (handler!["events"]?.AsArray() ?? []).Select(e => (string?)e));
                text.Append($"{handler["name"],-24} {((bool?)handler["declared"] == true ? events : "no longer declared"),-22} " +
                    $"behind {handler["pending"]}, parked {handler["parked"]}" +
                    (handler["waitingOn"] is JsonObject waiting ? $", waiting on {waiting["eventType"]} {waiting["event"]} (attempt {waiting["attempts"]}: {waiting["error"]})" : "") + "\n");
            }
            return Exec.Print(output(), data, text: data?["items"]?.AsArray().Count is 0 or null ? "No event handlers." : text.ToString().TrimEnd());
        });

        var failuresHandler = new Argument<string?>("handler") { Description = "Only this handler's (aronia handlers ls).", Arity = ArgumentArity.ZeroOrOne };
        var state = new Option<string?>("--state") { Description = "Only failures in this state: parked, retrying or replay." };
        state.AcceptOnlyFromAmong("parked", "retrying", "replay");
        var failures = new Command("failures", "The events handlers failed on: parked (the handler moved on), retrying (it waits) or waiting to be replayed, with the error (handlers.failures).")
        {
            failuresHandler, state,
        };
        Verb.Connected(failures, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject();
            if (parse.GetValue(failuresHandler) is { } name)
            {
                input["handler"] = name;
            }
            if (parse.GetValue(state) is { } wanted)
            {
                input["state"] = wanted;
            }
            var data = (await Exec.RunAsync(connection, "handlers.failures", input, new ExecOptions(), ct).ConfigureAwait(false)).Data;
            var text = new StringBuilder();
            foreach (var f in data?["items"]?.AsArray() ?? [])
            {
                text.Append($"{f!["handler"]} {f["event"]} {f["eventType"]} {f["state"]} after {f["attempts"]} attempt(s): {f["error"]}\n");
            }
            return Exec.Print(output(), data, text: text.Length == 0 ? "No failures." : text.ToString().TrimEnd());
        });

        var replayHandler = new Argument<string>("handler") { Description = "The handler (aronia handlers ls)." };
        var replayEvent = new Option<string?>("--event") { Description = "The parked event to replay (its id); every parked event of the handler when left out." };
        var replay = new Command("replay", "Replay a handler's parked events (one, or all): the worker handles them again before the events at its cursor (handlers.replay).") { replayHandler, replayEvent };
        var replayWrite = Common.WriteOptions.Add(replay);
        Verb.Connected(replay, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject { ["handler"] = parse.GetValue(replayHandler) };
            if (parse.GetValue(replayEvent) is { } id)
            {
                input["event"] = id;
            }
            var data = (await Exec.RunAsync(connection, "handlers.replay", input, replayWrite.From(parse), ct).ConfigureAwait(false)).Data;
            return Exec.Print(output(), data, text: $"{data?["replaying"]} parked event(s) of {data?["handler"]} will be handled again.");
        });

        var skipHandler = new Argument<string>("handler") { Description = "The handler (aronia handlers ls)." };
        var skip = new Command("skip", "Move a handler past the failing event it waits on (a blocking handler's above all); the event is parked, so it can still be replayed. Confirmed with the token from a dry run (handlers.skip).") { skipHandler };
        var skipWrite = Common.WriteOptions.Add(skip);
        Verb.Connected(skip, context, output, async (parse, connection, ct) =>
        {
            var data = (await Exec.RunAsync(connection, "handlers.skip", new JsonObject { ["handler"] = parse.GetValue(skipHandler) }, skipWrite.From(parse), ct).ConfigureAwait(false)).Data;
            return Exec.Print(output(), data, text: $"{data?["handler"]} moved past {data?["skipped"]?["eventType"]} event {data?["skipped"]?["event"]} (parked).");
        });

        var forgetHandler = new Argument<string>("handler") { Description = "A handler no longer declared (aronia handlers ls)." };
        var forget = new Command("forget", "Remove the cursor and parked events of an event handler that is no longer declared (handlers.forget).") { forgetHandler };
        var forgetWrite = Common.WriteOptions.Add(forget);
        Verb.Connected(forget, context, output, async (parse, connection, ct) =>
        {
            var data = (await Exec.RunAsync(connection, "handlers.forget", new JsonObject { ["handler"] = parse.GetValue(forgetHandler) }, forgetWrite.From(parse), ct).ConfigureAwait(false)).Data;
            return Exec.Print(output(), data, text: $"Forgot {data?["handler"]}: its cursor{((bool?)data?["cursor"] == true ? "" : " (none)")} and {data?["failures"]} parked or failing event(s).");
        });
        return new Command("handlers", "Event handlers, the site's own code reacting to events: list them, their failures, replay parked events, skip a blocking one, forget a removed one.")
        {
            list, failures, replay, skip, forget,
        };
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
