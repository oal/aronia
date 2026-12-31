using System.CommandLine;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Cli.Output;

namespace Aronia.Cli.Commands;

/// <summary>
/// <c>jobs</c>, <c>handlers</c>, <c>webhooks</c>, <c>events</c> and <c>env</c>: the platform's declared jobs, event handlers, webhooks and event log
/// (docs/spec/10-platform.md) and the database's environment identity (docs/spec/11-dx-testing.md#environment-sync), thin verbs over their operations.
/// </summary>
internal static class PlatformCommands
{
    public static IEnumerable<Command> Create(CliContext context, Func<CliOutput> output)
    {
        yield return Jobs(context, output);
        yield return Handlers(context, output);
        yield return Webhooks(context, output);
        yield return Events(context, output);
        yield return Environment(context, output);
    }

    private static Command Events(CliContext context, Func<CliOutput> output)
    {
        var type = new Option<string?>("--type") { Description = "An event type, prefix.* or * (for example entry.published, entry.* or *).", HelpName = "type" };
        var actor = new Option<string?>("--actor") { Description = "An actor's id, or me for the signed-in actor.", HelpName = "id" };
        var client = new Option<string?>("--client") { Description = "The client the event came through, such as aronia-assistant.", HelpName = "name" };
        var entry = new Option<string?>("--entry") { Description = "Only events naming this entry.", HelpName = "id" };
        var changeset = new Option<string?>("--changeset", "-c") { Description = "Only events naming this changeset.", HelpName = "id" };
        var since = new Option<string?>("--since") { Description = "Only events at this time or later (ISO 8601, such as 2026-01-01T00:00:00Z).", HelpName = "time" };
        var limit = new Option<int?>("--limit") { Description = "How many per page (1 to 100, default 20).", HelpName = "n" };
        var cursor = new Option<string?>("--cursor") { Description = "The next page: the next of the page before.", HelpName = "cursor" };
        var command = new Command("events", "The event log, newest first, a page at a time (events.list): what happened on the host, who did it, when and its payload. Filter by type, actor, client, entry, changeset or since a time.")
        {
            type, actor, client, entry, changeset, since, limit, cursor,
        };
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject();
            ContentCommands.Put(input, "type", parse.GetValue(type));
            ContentCommands.Put(input, "actor", parse.GetValue(actor));
            ContentCommands.Put(input, "client", parse.GetValue(client));
            ContentCommands.Put(input, "entry", parse.GetValue(entry));
            ContentCommands.Put(input, "changeset", parse.GetValue(changeset));
            ContentCommands.Put(input, "since", parse.GetValue(since));
            if (parse.GetValue(limit) is { } n)
            {
                input["limit"] = n;
            }
            ContentCommands.Put(input, "cursor", parse.GetValue(cursor));
            var data = (await Exec.RunAsync(connection, "events.list", input, new ExecOptions(), ct).ConfigureAwait(false)).Data;
            var text = new StringBuilder();
            foreach (var item in data?["items"]?.AsArray() ?? [])
            {
                text.Append($"{item!["at"]}  {item["type"]}  {ActorLabel(item["actor"])}  entry={item["entry"] ?? "-"}  changeset={item["changeset"] ?? "-"}\n");
            }
            if (data?["next"] is JsonValue next)
            {
                text.Append($"(more: --cursor {next})\n");
            }
            return Exec.Print(output(), data, text: text.Length == 0 ? "No events." : text.ToString().TrimEnd());
        });
        return command;
    }

    /// <summary>An event's actor for text output: its display name (or id), and the client in brackets when there is one.</summary>
    private static string ActorLabel(JsonNode? actor)
    {
        var name = (string?)actor?["name"] ?? (string?)actor?["id"] ?? "";
        return (string?)actor?["client"] is { Length: > 0 } client ? $"{name} ({client})" : name;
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
        var list = new Command("ls", "List the event handlers: events, cursor and lag, parked events, the event one waits on, and handlers no longer declared (handlers.list).");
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
                    (handler["waitingOn"] is JsonObject waiting ? $", waiting on {waiting["eventType"]} {waiting["event"]} ({Attempted(waiting)}: {waiting["error"]})" : "") + "\n");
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
                text.Append($"{f!["handler"]} {f["event"]} {f["eventType"]} {f["state"]}, {Attempted(f.AsObject())}: {f["error"]}\n");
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
        var skip = new Command("skip", "Move a handler past the event it waits on, one it keeps failing on (a blocking handler's above all) or waits for another operation on; the event is parked, so it can still be replayed. Confirmed with the token from a dry run (handlers.skip).") { skipHandler };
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

    /// <summary>How often a handler failed on an event, and whether its last attempt only waited for another operation.</summary>
    private static string Attempted(JsonObject failure)
    {
        var attempts = (int?)failure["attempts"] ?? 0;
        return (string?)failure["reason"] is null ? $"failed {attempts} time(s)"
            : attempts == 0 ? "waited for another operation"
            : $"waited for another operation, failed {attempts} time(s)";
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
        var (create, update) = WebhookWrites(context, output);

        var events = new Command("events", $"The event types a webhook can get: each one's label, retention and the document its deliveries carry with --include document (events.types). The event log is `{Invocation.Prefix} events`.");
        Verb.Connected(events, context, output, async (parse, connection, ct) =>
        {
            var data = (await Exec.RunAsync(connection, "events.types", [], new ExecOptions(), ct).ConfigureAwait(false)).Data;
            var text = new StringBuilder();
            foreach (var type in data?["items"]?.AsArray() ?? [])
            {
                text.Append($"{type!["name"],-30} {type["document"],-10} {type["label"]?["en"]}\n");
            }
            return Exec.Print(output(), data, text: text.ToString().TrimEnd());
        });
        return new Command("webhooks", "Webhooks: list, create and change them, the event types they can get, send a test message, show deliveries. Redeliver with aronia op webhooks.redeliver.")
        {
            list, create, update, events, test, deliveries,
        };
    }

    /// <summary>
    /// <c>webhooks create</c> and <c>webhooks update</c>: the options become the operation's input, which the catalog
    /// binds and checks (documents in deliveries: <c>--include document</c>, <c>--where</c>, <c>--select</c>).
    /// </summary>
    private static (Command Create, Command Update) WebhookWrites(CliContext context, Func<CliOutput> output)
    {
        static Option<string[]> Many(string name, string description, string help) =>
            new(name) { Description = description + " (repeat it for several).", HelpName = help, AllowMultipleArgumentsPerToken = true };

        Command Make(string verb, bool creating)
        {
            var target = new Argument<string>(creating ? "name" : "id") { Description = creating ? "The webhook's name." : "The webhook's id (aronia webhooks ls)." };
            var url = new Option<string>("--url") { Description = "Where deliveries are posted (https outside development).", HelpName = "url", Required = creating };
            var kind = new Option<string>("--kind") { Description = "events (the default) or revalidate (the cache tags of each publish).", HelpName = "kind" };
            var eventTypes = Many("--event", $"An event type it gets: entry.published, entry.* or *; `{Invocation.Prefix} webhooks events` lists them", "type");
            var sites = Many("--site", "Only events about this site", "site");
            var types = Many("--type", "Only events about entries of this content type", "type");
            var locales = Many("--locale", "Only events in this locale", "locale");
            var include = new Option<string>("--include")
            {
                Description = creating
                    ? "document: each delivery carries the document its event is about, read with your rights when it is sent (entry events only)."
                    : "document to carry documents (read with your rights from now on), none to stop.",
                HelpName = "what",
            };
            var headers = Many("--header", "An extra request header as \"Name: value\"; the headers given replace the ones the webhook has. A value on a command line ends up in the shell's history", "header");
            var where = new Option<string>("--where") { Description = "The Query API's where as JSON: only events whose document matches are sent (needs --include document)" + (creating ? "." : "; {} removes it."), HelpName = "json" };
            var select = new Option<string>("--select") { Description = "The Query API's select for the document's body (needs --include document)" + (creating ? "." : "; an empty value removes it."), HelpName = "fields" };
            var command = new Command(verb, creating
                ? "Register a webhook (webhooks.create): its URL, the events it gets and its filters, optionally with documents. Prints the signing secret once."
                : "Change a webhook (webhooks.update): only the options given change.")
            {
                target, url, kind, eventTypes, sites, types, locales, include, headers, where, select,
            };
            var enabled = creating ? null : new Option<bool?>("--enabled") { Description = "true enables it again (resetting its failure count); false disables it.", HelpName = "bool" };
            if (enabled is not null)
            {
                command.Options.Add(enabled);
            }
            var noHeaders = creating ? null : new Option<bool>("--no-headers") { Description = "Remove all extra headers (send an empty set)." };
            if (noHeaders is not null)
            {
                command.Options.Add(noHeaders);
            }
            var write = Common.WriteOptions.Add(command);
            Verb.Connected(command, context, output, async (parse, connection, ct) =>
            {
                var input = new JsonObject { [creating ? "name" : "webhook"] = parse.GetValue(target) };
                void Set(string key, JsonNode? value)
                {
                    if (value is not null)
                    {
                        input[key] = value;
                    }
                }
                static JsonArray? List(string[]? values) => values is { Length: > 0 } ? new JsonArray([.. values.Select(v => (JsonNode)v)]) : null;
                Set("url", parse.GetValue(url));
                Set("kind", creating ? parse.GetValue(kind) : null);
                Set("events", List(parse.GetValue(eventTypes)));
                Set("sites", List(parse.GetValue(sites)));
                Set("types", List(parse.GetValue(types)));
                Set("locales", List(parse.GetValue(locales)));
                Set("include", parse.GetValue(include));
                var headerValues = parse.GetValue(headers);
                var noHeadersValue = noHeaders is not null && parse.GetValue(noHeaders) == true;
                if (noHeadersValue && headerValues is { Length: > 0 })
                {
                    throw new CliProblemException(new CliProblem("usage", "badInput", "Use either --header or --no-headers, not both.",
                        Hint: "--no-headers sends an empty set of headers; --header sets the headers given."));
                }
                if (noHeadersValue)
                {
                    input["headers"] = new JsonObject();
                }
                else if (headerValues is { Length: > 0 })
                {
                    input["headers"] = ParseHeaders(headerValues);
                }
                if (parse.GetValue(where) is { } json)
                {
                    try
                    {
                        input["where"] = JsonNode.Parse(json) as JsonObject ?? throw new System.Text.Json.JsonException("not an object");
                    }
                    catch (System.Text.Json.JsonException e)
                    {
                        throw new CliProblemException(new CliProblem("usage", "badInput", $"--where isn't a JSON object: {e.Message}", Hint: "Write it like '{\"category\":{\"eq\":\"news\"}}'."));
                    }
                }
                Set("select", parse.GetValue(select));
                if (enabled is not null && parse.GetValue(enabled) is { } on)
                {
                    input["enabled"] = on;
                }
                var data = (await Exec.RunAsync(connection, creating ? "webhooks.create" : "webhooks.update", input, write.From(parse), ct).ConfigureAwait(false)).Data;
                var hook = creating ? data?["webhook"] : data;
                var text = $"{hook?["id"]} {hook?["name"]} ({hook?["kind"]}) {hook?["url"]}" + (hook?["include"] is not null ? $", with documents read as {hook?["reader"]?["name"] ?? hook?["reader"]?["id"]}" : "")
                    + (!creating ? "" : Exec.Secret(data) is { } secret ? $"\nSecret (shown once): {secret}" : "\n" + Exec.SecretShown);
                return Exec.Print(output(), data, text: text);
            });
            return command;
        }

        return (Make("create", creating: true), Make("update", creating: false));
    }

    /// <summary>Each <c>--header "Name: value"</c> as an entry of the operation's headers map, split at the first colon and trimmed.</summary>
    private static JsonObject ParseHeaders(string[] values)
    {
        var headers = new JsonObject();
        foreach (var raw in values)
        {
            var colon = raw.IndexOf(':');
            if (colon <= 0)
            {
                throw new CliProblemException(new CliProblem("usage", "badInput", "--header must be 'Name: value'.",
                    Hint: "Pass the header name, a colon and the value, like 'Authorization: Bearer …'."));
            }
            var name = raw[..colon].Trim();
            var value = raw[(colon + 1)..].Trim();
            if (name.Length == 0)
            {
                throw new CliProblemException(new CliProblem("usage", "badInput", "--header needs a header name before the colon.",
                    Hint: "Pass the header name, a colon and the value, like 'Authorization: Bearer …'."));
            }
            // Header names aren't case-sensitive: a repeated --header with another case replaces the earlier value.
            foreach (var existing in headers.Select(item => item.Key).Where(existing => string.Equals(existing, name, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                headers.Remove(existing);
            }
            headers[name] = value;
        }
        return headers;
    }
}
