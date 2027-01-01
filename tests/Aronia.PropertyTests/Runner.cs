using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Content;
using Aronia.TestStorage;
using Aronia.AspNetCore;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.PropertyTests;

/// <summary>
/// Runs a generated program against a real host and checks it against <see cref="NoteModel"/> after every step: what
/// every operation is refused with, the published values per locale, every layer's view, every draft's conflict
/// markers, and the storage invariants in <see cref="Invariants"/>. Each run creates its own entries and changesets, so
/// runs share one host and database. Every write runs as the local developer (the writer); another editor
/// (<see cref="OtherEditor"/>) takes and releases edit leases, whose <c>leasedBy</c> warnings (or, on a host with
/// blocking leases, <c>draftLeased</c> refusals) the model predicts.
/// </summary>
public sealed class ProgramRunner(AroniaTestHost host, bool blockingLeases = false, bool limitedWriter = false, bool assistantWriter = false)
{
    /// <summary>
    /// The writer when <c>limitedWriter</c> is set: a user whose editor grant covers only the entries they created
    /// (docs/spec/09-security.md#grant-limits-m21), granted by <see cref="StartHostAsync"/>. The last note of each run is
    /// then created by the local developer, so the model predicts a refusal for every change to it.
    /// </summary>
    public const string OwnEntriesWriter = "nora@example.com";

    private HttpClient? _writer;

    private async Task<HttpClient> WriterAsync() =>
        limitedWriter
            ? _writer ??= host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(OwnEntriesWriter, "Nora", ["content:read", "content:write", "content:publish", "content:delete"],
                CancellationToken.None))
        : assistantWriter
            // The local developer as the admin assistant (the host started with assistant: true flags this client's actors;
            // not an agent here, so its writes go where the person's would: the model's targets are the same).
            ? _writer ??= host.CreateAuthoringClient(await TokenAsync(Operations.Actor.AssistantClient, agent: false))
        : host.Authoring;

    /// <summary>The writer's user through another client: an agent of theirs, a lease holder of its own (<see cref="NoteModel.WriterElsewhere"/>).</summary>
    private HttpClient? _writerElsewhere;

    /// <summary>A token of the writer's user (the local developer, or <see cref="OwnEntriesWriter"/>) through a client.</summary>
    private async Task<string> TokenAsync(string client, bool agent)
    {
        string[] scopes = ["content:read", "content:write", "content:publish", "content:delete"];
        var token = new Operations.Tokens.CreateToken { Name = client, Scopes = scopes, Client = client, Agent = agent };
        if (!limitedWriter)
        {
            return (await host.ExecuteAsync(token)).Secret!;
        }
        var actor = Operations.Actor.ForUser(OwnEntriesWriter, host.Services.GetRequiredService<Operations.Access.AccessOptions>(), scopes);
        return (await host.Executor.ExecuteAsync(token, new Operations.ExecutionOptions(actor))).Secret!;
    }

    /// <summary>The editor who holds leases beside the writer (granted the editor role by <see cref="StartHostAsync"/>).</summary>
    public const string OtherEditor = "kari@example.com";

    private int _scheduled;

    /// <summary>The host clock when the current model run started (model Now 0), to compare stored end times.</summary>
    private DateTimeOffset _clockStart;

    private HttpClient? _other;

    /// <summary>Each actor's id as lease answers name it, once seen holding one.</summary>
    private readonly Dictionary<int, string> _holders = [];

    /// <summary>How many new refusals and takedowns the model predicted over the runs of this runner.</summary>
    public Dictionary<string, long> Counts { get; } = [];

    private void MergeCounts(NoteModel model)
    {
        foreach (var (key, value) in model.Counts)
        {
            Counts[key] = Counts.GetValueOrDefault(key) + value;
        }
    }

    /// <summary>The throwaway entries CreateIn made (those an abandon removed among them): the draft search check covers them.</summary>
    private readonly List<Guid> _scratch = [];

    /// <summary>The never-published notes SharedOnly made in the shared draft (each run's own).</summary>
    private readonly List<Guid> _sharedOnly = [];

    /// <summary>The revisions each view has shown in this run (null in concurrent rounds, which send none).</summary>
    private RevisionModel? _revisions;

    /// <summary>The run's word in its shared-draft-only notes' titles, so a listing filtered by it holds only those.</summary>
    private string _tag = NewTag();

    private static string NewTag() => "run" + new string([.. Guid.NewGuid().ToString("N")[..10].Select(c => (char)('a' + Convert.ToInt32(c.ToString(), 16)))]);

    public async Task RunAsync(IReadOnlyList<Command> program)
    {
        _sharedOnly.Clear();
        _revisions = null;
        _scheduled = 0;
        _tag = NewTag();
        var writer = await WriterAsync();
        var entries = Enumerable.Range(0, Programs.Entries).Select(_ => Guid.CreateVersion7()).ToArray();
        var foreign = limitedWriter ? new HashSet<int> { Programs.Entries - 1 } : [];
        for (var e = 0; e < entries.Length; e++)
        {
            var client = foreign.Contains(e) ? host.Authoring : writer;
            await SendAsync(HttpMethod.Post, "entries", new JsonObject
            {
                ["type"] = "linkedNote", ["id"] = entries[e].ToString(), ["locale"] = "en", ["target"] = "shared",
                ["fields"] = new JsonObject { ["heading"] = "Start" },
            }, HttpStatusCode.Created, client);
        }
        for (var e = 0; e < entries.Length; e++)
        {
            var client = foreign.Contains(e) ? host.Authoring : writer;
            await SendAsync(HttpMethod.Patch, $"entries/{entries[e]}", new JsonObject
            {
                ["target"] = "shared", ["set"] = new JsonObject { ["target"] = entries[0].ToString() },
            }, HttpStatusCode.OK, client);
            await SendAsync(HttpMethod.Post, $"entries/{entries[e]}/publish", null, HttpStatusCode.OK, client);
        }
        var order = Enumerable.Range(0, entries.Length).OrderBy(i => entries[i].ToString(), StringComparer.Ordinal).ToList();
        _clockStart = host.Clock.GetUtcNow();
        var model = new NoteModel(Programs.Entries, Programs.Changesets, order) { Blocking = blockingLeases, Foreign = foreign, AssistantWriter = assistantWriter };
        foreach (var e in foreign)
        {
            // Their own shared draft, which the writer reads and may do nothing with.
            await SendAsync(HttpMethod.Patch, $"entries/{entries[e]}", new JsonObject
            {
                ["locale"] = "en", ["target"] = "shared", ["set"] = new JsonObject { ["summary"] = Programs.Texts[0] },
            }, HttpStatusCode.OK, host.Authoring);
            model.Set(null, e, 1, "summary", Programs.Texts[0]);
        }
        var changesets = new Guid[Programs.Changesets];
        for (var c = 0; c < changesets.Length; c++)
        {
            changesets[c] = await NewChangesetAsync();
        }

        var invariants = new Invariants(host.ConnectionString, entries);
        await invariants.CheckAsync();
        _revisions = new RevisionModel();
        await CompareAsync(model, entries, changesets);
        await SettleRevisionsAsync(entries, worker: false);
        try
        {
            for (var step = 0; step < program.Count; step++)
            {
                var command = program[step];
                try
                {
                    var before = model.Clone();
                    await ExecuteAsync(command, model, entries, changesets);
                    CheckNothingLost(command, before, model);
                    await CompareAsync(model, entries, changesets);
                    await SettleRevisionsAsync(entries, worker: command is Tick);
                    await invariants.CheckAsync();
                    await IndexAsync(entries);
                    await CheckSharedSummariesAsync(changesets);
                }
                catch (Exception ex) when (ex is not PropertyFailure)
                {
                    throw new PropertyFailure($"Step {step} ({command}) failed: {ex.Message}", ex);
                }
            }
        }
        finally
        {
            // Nothing scheduled outlives the run.
            host.Clock.Advance(TimeSpan.FromHours(2));
            await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync();
        }
        MergeCounts(model);
    }

    /// <summary>
    /// Runs rounds of commands, each round's commands at the same time. Aronia must behave as if they ran one after
    /// another in some order (linearizability): the model, run in one of the round's orders, predicts every command's
    /// outcome and the state afterwards. The storage invariants hold after every round.
    /// </summary>
    public async Task RunConcurrentAsync(IReadOnlyList<Command[]> rounds)
    {
        _revisions = null;
        _scheduled = 0;
        var entries = Enumerable.Range(0, Programs.Entries).Select(_ => Guid.CreateVersion7()).ToArray();
        for (var e = 0; e < entries.Length; e++)
        {
            await SendAsync(HttpMethod.Post, "entries", new JsonObject
            {
                ["type"] = "linkedNote", ["id"] = entries[e].ToString(), ["locale"] = "en", ["target"] = "shared",
                ["fields"] = new JsonObject { ["heading"] = "Start" },
            }, HttpStatusCode.Created);
        }
        for (var e = 0; e < entries.Length; e++)
        {
            await SendAsync(HttpMethod.Patch, $"entries/{entries[e]}", new JsonObject
            {
                ["target"] = "shared", ["set"] = new JsonObject { ["target"] = entries[0].ToString() },
            }, HttpStatusCode.OK);
            await SendAsync(HttpMethod.Post, $"entries/{entries[e]}/publish", null, HttpStatusCode.OK);
        }
        // Every model state that explains what happened so far. Two orders of a round can both match every outcome and
        // every observed value, yet differ in what isn't observed; the next rounds tell them apart.
        _clockStart = host.Clock.GetUtcNow();
        List<NoteModel> models = [new NoteModel(Programs.Entries, Programs.Changesets, [.. Enumerable.Range(0, entries.Length).OrderBy(i => entries[i].ToString(), StringComparer.Ordinal)])];
        var changesets = new Guid[Programs.Changesets];
        for (var c = 0; c < changesets.Length; c++)
        {
            changesets[c] = await NewChangesetAsync();
        }
        var invariants = new Invariants(host.ConnectionString, entries);
        try
        {
            for (var index = 0; index < rounds.Count; index++)
            {
                var round = rounds[index];
                try
                {
                    if (round is [var single] && single is not RunDue && models.Count == 1)
                    {
                        await ExecuteAsync(single, models[0], entries, changesets);
                        await CompareAsync(models[0], entries, changesets);
                    }
                    else if (round is [ResolveAll resolve] && Conflicted(models[0], resolve) is null)
                    {
                        // Nothing to resolve (every candidate has the same markers: they were all compared).
                    }
                    else
                    {
                        models = await RunRoundAsync(round, models, entries, changesets);
                    }
                    await invariants.CheckAsync();
                    await invariants.CheckScheduledAsync(host.Clock.GetUtcNow(), round.Any(c => c is RunDue or Tick));
                    await IndexAsync(entries);
                }
                catch (Exception ex) when (ex is not PropertyFailure)
                {
                    throw new PropertyFailure($"Round {index} ({string.Join("; ", round.Select(c => c.ToString()))}) failed: {ex.Message}", ex);
                }
            }
        }
        finally
        {
            host.Clock.Advance(TimeSpan.FromHours(2));
            await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync();
        }
        foreach (var model in models)
        {
            MergeCounts(model);
        }
    }

    private static JsonObject CheckpointBody(Checkpoint c) => new() { ["locale"] = NoteModel.PartLocales[c.Part] };

    private static JsonObject RenameBody() => new() { ["title"] = $"Property run {Guid.NewGuid():N}" };

    private static JsonObject SetManyBody(SetMany s) => new()
    {
        ["locale"] = NoteModel.PartLocales[s.Part],
        ["set"] = new JsonObject(s.Values.Select(v => KeyValuePair.Create(v.Field, (JsonNode?)v.Value))),
    };

    private static JsonObject SectionOpBody(SectionOp o)
    {
        var op = new JsonObject { ["op"] = o.Op, ["path"] = "sections" };
        if (o.Op == "insert")
        {
            op["value"] = SectionsJson(o.Key)[0]!.DeepClone();
        }
        else
        {
            op["key"] = o.Key;
        }
        if (o.At is not null)
        {
            op[o.Before ? "before" : "after"] = o.At;
        }
        return new JsonObject { ["ops"] = new JsonArray(op) };
    }

    /// <summary>A write that succeeded says <c>unchanged</c> exactly when the model saves nothing.</summary>
    private static void CheckUnchanged(Command command, NoteModel model, JsonObject? answer)
    {
        if (answer is not null && (bool)answer["unchanged"]! == model.Saved)
        {
            throw new PropertyFailure($"{command} answered unchanged: {answer["unchanged"]}; the model says it {(model.Saved ? "saves" : "doesn't save")} a draft.");
        }
    }

    /// <summary>
    /// What nobody chose to give up is still there: a value kept in conflict goes only by deciding it or throwing its draft or changeset
    /// away, and everything a changeset had of an entry moved out of it is a value of the shared draft, or kept in conflict there.
    /// </summary>
    private static void CheckNothingLost(Command command, NoteModel before, NoteModel after)
    {
        if (command is not (ResolveAll or Discard or AbandonChangeset) && before.KeptValues().Except(after.KeptValues()).ToList() is { Count: > 0 } gone)
        {
            throw new PropertyFailure($"{command} lost what was kept in conflict: {string.Join(", ", gone)}.");
        }
        if (command is MoveOut m && before.Written(m.Entry, m.Slot).Where(w => !after.Written(m.Entry, m.Slot).Contains(w) && !after.Written(m.Entry, null).Contains(w)
            && after.View(m.Entry, w.Part, null)[w.Field] != w.Value).ToList() is { Count: > 0 } lost)
        {
            throw new PropertyFailure($"{command} lost what the changeset had: {string.Join(", ", lost)}.");
        }
    }

    private static NoteModel.Draft? Conflicted(NoteModel model, ResolveAll r)
    {
        var part = model.Entries[r.Entry].Parts[r.Part];
        var draft = r.Slot is { } c ? part.Changesets.GetValueOrDefault(c) : part.Shared;
        return draft is { Conflicts.Count: > 0 } ? draft : null;
    }

    /// <summary>A step of a round as the model takes it: a command, or the worker publishing one due changeset.</summary>
    private readonly record struct RoundStep(int Command, int Tick);

    private async Task<List<NoteModel>> RunRoundAsync(Command[] round, List<NoteModel> models, Guid[] entries, Guid[] changesets)
    {
        if (round.Any(c => c is RunDue or Tick))
        {
            host.Clock.Advance(TimeSpan.FromHours(2));
        }
        var requests = round.Select(c => Request(c, models[0], entries, changesets)).ToList();
        var outcomes = await Task.WhenAll(requests.Select(async Task<(HttpStatusCode Status, string? Reason, string Text)> (r) =>
        {
            if (r is null)
            {
                await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync();
                return (HttpStatusCode.OK, null, "");
            }
            using var response = await SendRawAsync(r.Value.Method, r.Value.Path, r.Value.Body);
            var text = await response.Content.ReadAsStringAsync();
            var reason = response.IsSuccessStatusCode || text.Length == 0 ? null : (string?)JsonNode.Parse(text)?["reason"];
            return (response.StatusCode, reason, text);
        }));
        for (var i = 0; i < outcomes.Length; i++)
        {
            if ((int)outcomes[i].Status >= 500)
            {
                throw new PropertyFailure($"{round[i]} answered {(int)outcomes[i].Status}: {outcomes[i].Text}");
            }
        }

        // Published and abandoned changesets are done: their slots get fresh ones, as the model's do.
        for (var c = 0; c < changesets.Length; c++)
        {
            if (await QueryAsync("SELECT state FROM aronia.changesets WHERE id = $1", changesets[c]) is "published" or "abandoned")
            {
                changesets[c] = await NewChangesetAsync();
            }
        }

        // The worker processes every due moment and changeset at it; the round's other commands run beside it.
        var steps = new List<RoundStep>();
        for (var i = 0; i < round.Length; i++)
        {
            steps.Add(new RoundStep(i, round[i] is RunDue or Tick ? -2 : -1));
        }

        PropertyFailure? last = null;
        var survivors = new Dictionary<string, NoteModel>(StringComparer.Ordinal);
        foreach (var model in models)
        {
            foreach (var order in Permutations(steps.Count))
            {
                // The worker's steps run in due order: only orders that keep them in sequence.
                if (!InTickOrder(order, steps))
                {
                    continue;
                }
                var candidate = model.Clone();
                if (round.Any(c => c is RunDue or Tick))
                {
                    candidate.AdvanceClock(7200);
                }
                // A changeset published or abandoned in the round stays the round's changeset for that slot: later commands on
                // the slot find it no longer open (the model's slot is a fresh changeset only after the round).
                var closed = new HashSet<int>();
                bool Step(int s)
                {
                    var (i, tick) = steps[s];
                    if (tick == -2)
                    {
                        candidate.RunDue(candidate.Now);
                        return true;
                    }
                    var command = round[i];
                    if (SlotOf(command) is { } slot && closed.Contains(slot))
                    {
                        return Matches("changesetNotOpen", outcomes[i].Status, outcomes[i].Reason);
                    }
                    var expected = Apply(candidate, command);
                    if (expected is null && command is PublishChangeset or AbandonChangeset)
                    {
                        closed.Add(SlotOf(command)!.Value);
                    }
                    return Matches(expected, outcomes[i].Status, outcomes[i].Reason);
                }
                if (!order.All(Step) || survivors.ContainsKey(candidate.Fingerprint()))
                {
                    continue;
                }
                try
                {
                    await CompareAsync(candidate, entries, changesets);
                    survivors[candidate.Fingerprint()] = candidate;
                }
                catch (PropertyFailure failure)
                {
                    last = failure;
                }
            }
        }
        if (survivors.Count > 0)
        {
            return [.. survivors.Values];
        }
        throw new PropertyFailure(
            "No order of the round explains what happened: " + string.Join("; ", round.Select((c, i) => $"{c} → {(int)outcomes[i].Status} {outcomes[i].Reason}")) +
            (last is null ? "" : $" (the closest order: {last.Message})"));
    }

    private static bool InTickOrder(int[] order, List<RoundStep> steps)
    {
        var next = new Dictionary<int, int>();
        foreach (var s in order)
        {
            var (i, tick) = steps[s];
            if (tick == -1)
            {
                continue;
            }
            if (next.GetValueOrDefault(i, -2) != tick)
            {
                return false;
            }
            next[i] = tick == -2 ? 0 : tick + 1;
        }
        return true;
    }

    private JsonObject TogetherBody(PublishTogether p, Guid[] entries)
    {
        var body = new JsonObject { ["with"] = new JsonArray(entries[p.Second].ToString(), entries[p.Third].ToString()) };
        if (p.Offset is { } offset)
        {
            body["publishUntil"] = host.Clock.GetUtcNow().AddSeconds(offset).ToString("O");
        }
        return body;
    }

    private static int? SlotOf(Command command) => command switch
    {
        Set s => s.Slot,
        SetMany s => s.Slot,
        SectionOp o => o.Slot,
        PublishChangeset p => p.Slot,
        AbandonChangeset a => a.Slot,
        Schedule s => s.Slot,
        UpdateScheduled s => s.Slot,
        SetPublishUntil s => s.Slot,
        SetTarget s => s.Slot,
        Unschedule u => u.Slot,
        RequestReview r => r.Slot,
        DeleteIn d => d.Slot,
        UnpublishIn u => u.Slot,
        UnpublishPartIn u => u.Slot,
        RestoreIn r => r.Slot,
        Discard d => d.Slot,
        MoveIn m => m.Slot,
        MoveOut m => m.Slot,
        Checkpoint c => c.Slot,
        RenameChangeset r => r.Slot,
        CreateIn c => c.Slot,
        _ => null,
    };

    private static bool Matches(string? expected, HttpStatusCode status, string? reason) =>
        expected is null ? (int)status is >= 200 and < 300 : status == StatusOf(expected) && reason == expected;

    private static IEnumerable<int[]> Permutations(int n)
    {
        if (n == 1)
        {
            yield return [0];
            yield break;
        }
        foreach (var rest in Permutations(n - 1))
        {
            for (var at = 0; at <= rest.Length; at++)
            {
                yield return [.. rest[..at], n - 1, .. rest[at..]];
            }
        }
    }

    /// <summary>A concurrent command's request (null for the worker), built before the round runs.</summary>
    private (HttpMethod Method, string Path, JsonObject? Body)? Request(Command command, NoteModel model, Guid[] entries, Guid[] changesets)
    {
        JsonObject Target(int? slot, JsonObject body)
        {
            if (slot is { } c)
            {
                body["changeset"] = changesets[c].ToString();
            }
            else
            {
                body["target"] = "shared";
            }
            return body;
        }
        (HttpMethod, string, JsonObject?)? PublishUntilRequest(SetPublishUntil u)
        {
            var body = Target(u.Slot, new JsonObject
            {
                ["publishUntil"] = u.Offset is { } offset ? host.Clock.GetUtcNow().AddSeconds(offset).ToString("O") : null,
            });
            if (u.Part > 0)
            {
                body["locales"] = new JsonArray(NoteModel.PartLocales[u.Part]);
            }
            return (HttpMethod.Post, $"entries/{entries[u.Entry]}/publish-until", body);
        }
        return command switch
        {
            SectionOp o => (HttpMethod.Patch, $"entries/{entries[o.Entry]}", Target(o.Slot, SectionOpBody(o))),
            SetMany s => (HttpMethod.Patch, $"entries/{entries[s.Entry]}", Target(s.Slot, SetManyBody(s))),
            SetTarget t => (HttpMethod.Patch, $"entries/{entries[t.Entry]}", Target(t.Slot, new JsonObject { ["set"] = new JsonObject { ["target"] = entries[t.Target].ToString() } })),
            SetPublishUntil u => PublishUntilRequest(u),
            PublishEntryUntil u => (HttpMethod.Post, $"entries/{entries[u.Entry]}/publish", new JsonObject
            {
                ["publishUntil"] = host.Clock.GetUtcNow().AddSeconds(u.Offset).ToString("O"),
            }),
            Set s => (HttpMethod.Patch, $"entries/{entries[s.Entry]}", Target(s.Slot, s.Part > 0
                ? new JsonObject { ["set"] = new JsonObject { [s.Field] = s.Field == "sections" ? SectionsJson(s.Value!) : s.Value }, ["locale"] = NoteModel.PartLocales[s.Part] }
                : new JsonObject { ["set"] = new JsonObject { [s.Field] = s.Field == "sections" ? SectionsJson(s.Value!) : s.Value } })),
            PublishEntry p => (HttpMethod.Post, $"entries/{entries[p.Entry]}/publish", null),
            PublishTogether p => (HttpMethod.Post, $"entries/{entries[p.Entry]}/publish", TogetherBody(p, entries)),
            PublishChangeset p => (HttpMethod.Post, $"changesets/{changesets[p.Slot]}/publish", null),
            AbandonChangeset a => (HttpMethod.Post, $"changesets/{changesets[a.Slot]}/abandon", null),
            Unpublish u => (HttpMethod.Post, $"entries/{entries[u.Entry]}/unpublish", null),
            UnpublishIn u => (HttpMethod.Post, $"entries/{entries[u.Entry]}/unpublish", new JsonObject { ["changeset"] = changesets[u.Slot].ToString() }),
            UnpublishPart u => (HttpMethod.Post, $"entries/{entries[u.Entry]}/unpublish", new JsonObject
            {
                ["target"] = "shared", ["locales"] = new JsonArray(NoteModel.PartLocales[u.Part]),
            }),
            UnpublishPartIn u => (HttpMethod.Post, $"entries/{entries[u.Entry]}/unpublish", new JsonObject
            {
                ["changeset"] = changesets[u.Slot].ToString(), ["locales"] = new JsonArray(NoteModel.PartLocales[u.Part]),
            }),
            Delete d => (HttpMethod.Post, $"entries/{entries[d.Entry]}/delete", null),
            Restore r => (HttpMethod.Post, $"entries/{entries[r.Entry]}/restore", null),
            DeleteIn d => (HttpMethod.Post, $"entries/{entries[d.Entry]}/delete", new JsonObject { ["changeset"] = changesets[d.Slot].ToString() }),
            RestoreIn r => (HttpMethod.Post, $"entries/{entries[r.Entry]}/restore", new JsonObject { ["changeset"] = changesets[r.Slot].ToString() }),
            Schedule s => (HttpMethod.Post, $"changesets/{changesets[s.Slot]}/schedule",
                new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).AddSeconds(Interlocked.Increment(ref _scheduled)).ToString("O") }),
            UpdateScheduled u => (HttpMethod.Post, $"changesets/{changesets[u.Slot]}/update-scheduled", UpdateScheduledBody(entries, u)),
            Unschedule u => (HttpMethod.Post, $"changesets/{changesets[u.Slot]}/unschedule", null),
            RequestReview r => (HttpMethod.Post, $"changesets/{changesets[r.Slot]}/request-review", null),
            Discard d => (HttpMethod.Post, $"entries/{entries[d.Entry]}/drafts/discard", Target(d.Slot, DiscardBody(d))),
            MoveIn m => (HttpMethod.Post, $"changesets/{changesets[m.Slot]}/entries", new JsonObject { ["entry"] = entries[m.Entry].ToString(), ["move"] = true }),
            MoveOut m => (HttpMethod.Post, $"changesets/{changesets[m.Slot]}/entries/{entries[m.Entry]}/remove", new JsonObject { ["move"] = true }),
            Checkpoint c => (HttpMethod.Post, $"entries/{entries[c.Entry]}/checkpoints", Target(c.Slot, CheckpointBody(c))),
            RenameChangeset r => (HttpMethod.Patch, $"changesets/{changesets[r.Slot]}", RenameBody()),
            CreateIn c => (HttpMethod.Post, "entries", Scratch(changesets[c.Slot])),
            RunDue or Tick => null,
            ResolveAll r => (HttpMethod.Post, $"entries/{entries[r.Entry]}/conflicts", ResolveBody(r, Conflicted(model, r)!, changesets)),
            _ => throw new InvalidOperationException($"{command} doesn't run beside others."),
        };
    }

    /// <summary>What the model predicts for a concurrent command (and applies to it).</summary>
    private static string? Apply(NoteModel model, Command command)
    {
        switch (command)
        {
            case Set s:
                return model.Set(s.Slot, s.Entry, s.Part, s.Field, s.Value);
            case SectionOp o:
                return model.Edit(o);
            case SetMany s:
                return model.Patch(s.Slot, s.Entry, s.Values);
            case SetTarget t:
                return model.Patch(t.Slot, t.Entry, [(0, "target", t.Target.ToString())]);
            case SetPublishUntil u:
                return model.SetPublishUntil(u.Slot, u.Entry, u.Part, u.Offset);
            case PublishEntryUntil u:
                return model.PublishTogether(u.Entry, u.Offset);
            case PublishEntry p:
                return model.PublishEntry(p.Entry);
            case PublishTogether p:
                return model.PublishTogether(p.Entry, p.Offset, p.Second, p.Third);
            case PublishChangeset p:
                return model.PublishChangeset(p.Slot);
            case AbandonChangeset a:
                return model.Abandon(a.Slot);
            case RequestReview r:
                return model.RequestReview(r.Slot);
            case Unpublish u:
                return model.Unpublish(u.Entry);
            case UnpublishIn u:
                return model.UnpublishIn(u.Slot, u.Entry);
            case UnpublishPart u:
                return model.UnpublishPart(u.Entry, u.Part);
            case UnpublishPartIn u:
                return model.UnpublishPartIn(u.Slot, u.Entry, u.Part);
            case Delete d:
                return model.Delete(d.Entry);
            case Restore r:
                return model.Restore(r.Entry);
            case DeleteIn d:
                return model.DeleteIn(d.Slot, d.Entry);
            case RestoreIn r:
                return model.RestoreIn(r.Slot, r.Entry);
            case Schedule s:
                return model.Schedule(s.Slot);
            case UpdateScheduled u:
                return model.UpdateScheduled(u.Slot, u.Entry < 0 ? null : u.Entry, u.Locales).Reason;
            case Unschedule u:
                return model.Unschedule(u.Slot);
            case ResolveAll r:
                return model.Resolve(r.Slot, r.Entry, r.Part, r.Mine);
            case Discard d:
                return model.Discard(d.Slot, d.Entry, d.Part);
            case MoveIn m:
                return model.MoveIn(m.Slot, m.Entry);
            case MoveOut m:
                return model.MoveOut(m.Slot, m.Entry);
            case Checkpoint c:
                return model.Checkpoint(c.Slot, c.Entry, c.Part);
            case RenameChangeset r:
                return model.Rename(r.Slot);
            case CreateIn c:
                return model.CreateIn(c.Slot);
            default:
                throw new InvalidOperationException($"{command} doesn't run beside others.");
        }
    }

    private async Task ExecuteAsync(Command command, NoteModel model, Guid[] entries, Guid[] changesets)
    {
        string Target(int? slot, JsonObject body)
        {
            if (slot is { } c)
            {
                body["changeset"] = changesets[c].ToString();
            }
            else
            {
                body["target"] = "shared";
            }
            return "";
        }

        switch (command)
        {
            case SetTarget t:
            {
                var body = new JsonObject { ["set"] = new JsonObject { ["target"] = entries[t.Target].ToString() } };
                Target(t.Slot, body);
                var reason = model.Write(m => m.Patch(t.Slot, t.Entry, [(0, "target", t.Target.ToString())]), out var leased);
                CheckUnchanged(t, model, await ExpectAsync(HttpMethod.Patch, $"entries/{entries[t.Entry]}", body, reason, leased));
                break;
            }
            case Set s:
            {
                var body = new JsonObject { ["set"] = new JsonObject { [s.Field] = s.Field == "sections" ? SectionsJson(s.Value!) : s.Value } };
                if (s.Part > 0)
                {
                    body["locale"] = NoteModel.PartLocales[s.Part];
                }
                Target(s.Slot, body);
                var reason = model.Write(m => m.Set(s.Slot, s.Entry, s.Part, s.Field, s.Value), out var leased);
                CheckUnchanged(s, model, await ExpectAsync(HttpMethod.Patch, $"entries/{entries[s.Entry]}", body, reason, leased));
                break;
            }
            case BasedSet b:
                await ExecuteBasedAsync(b, model, entries, changesets);
                break;
            case SectionOp o:
            {
                var body = SectionOpBody(o);
                Target(o.Slot, body);
                var reason = model.Write(m => m.Edit(o), out var leased);
                CheckUnchanged(o, model, await ExpectAsync(HttpMethod.Patch, $"entries/{entries[o.Entry]}", body, reason, leased));
                break;
            }
            case SetMany s:
            {
                var body = SetManyBody(s);
                Target(s.Slot, body);
                var reason = model.Write(m => m.Patch(s.Slot, s.Entry, s.Values), out var leased);
                CheckUnchanged(s, model, await ExpectAsync(HttpMethod.Patch, $"entries/{entries[s.Entry]}", body, reason, leased));
                break;
            }
            case PublishEntry p:
                await ExpectAsync(HttpMethod.Post, $"entries/{entries[p.Entry]}/publish", null, model.PublishEntry(p.Entry));
                break;
            case PublishTogether p:
                await ExpectAsync(HttpMethod.Post, $"entries/{entries[p.Entry]}/publish", TogetherBody(p, entries), model.PublishTogether(p.Entry, p.Offset, p.Second, p.Third));
                break;
            case PublishChangeset p:
            {
                var expected = model.PublishChangeset(p.Slot);
                var validation = await SendAsync(HttpMethod.Post, $"changesets/{changesets[p.Slot]}/validate", null, HttpStatusCode.OK);
                var published = await ExpectAsync(HttpMethod.Post, $"changesets/{changesets[p.Slot]}/publish", null, expected);
                var valid = (bool)validation["valid"]!;
                if (expected is null or not ("changesetNotOpen" or "missingPermission") && valid != (published is not null))
                {
                    throw new PropertyFailure($"Validation of changeset {p.Slot} says valid={valid}, while publishing answered {(published is null ? $"'{expected}'" : "OK")}.");
                }
                if (published is not null)
                {
                    changesets[p.Slot] = await NewChangesetAsync();
                }
                break;
            }
            case ResolveAll r:
            {
                if (Conflicted(model, r) is not { } draft)
                {
                    break;
                }
                // Before the model resolves them: it clears the draft's markers, which the request names.
                var body = ResolveBody(r, draft, changesets);
                var reason = model.Write(m => m.Resolve(r.Slot, r.Entry, r.Part, r.Mine), out var leased);
                await ExpectAsync(HttpMethod.Post, $"entries/{entries[r.Entry]}/conflicts", body, reason, leased);
                break;
            }
            case AbandonChangeset a:
                if (await ExpectAsync(HttpMethod.Post, $"changesets/{changesets[a.Slot]}/abandon", null, model.Abandon(a.Slot)) is not null)
                {
                    changesets[a.Slot] = await NewChangesetAsync();
                }
                break;
            case Unpublish u:
                await ExpectAsync(HttpMethod.Post, $"entries/{entries[u.Entry]}/unpublish", null, model.Unpublish(u.Entry));
                break;
            case UnpublishIn u:
                await ExpectAsync(HttpMethod.Post, $"entries/{entries[u.Entry]}/unpublish", new JsonObject { ["changeset"] = changesets[u.Slot].ToString() },
                    model.UnpublishIn(u.Slot, u.Entry));
                break;
            case UnpublishPart u:
                await ExpectAsync(HttpMethod.Post, $"entries/{entries[u.Entry]}/unpublish", new JsonObject
                {
                    ["target"] = "shared", ["locales"] = new JsonArray(NoteModel.PartLocales[u.Part]),
                }, model.UnpublishPart(u.Entry, u.Part));
                break;
            case UnpublishPartIn u:
                await ExpectAsync(HttpMethod.Post, $"entries/{entries[u.Entry]}/unpublish", new JsonObject
                {
                    ["changeset"] = changesets[u.Slot].ToString(), ["locales"] = new JsonArray(NoteModel.PartLocales[u.Part]),
                }, model.UnpublishPartIn(u.Slot, u.Entry, u.Part));
                break;
            case Delete d:
                await ExpectAsync(HttpMethod.Post, $"entries/{entries[d.Entry]}/delete", null, model.Delete(d.Entry));
                break;
            case Restore r:
                await ExpectAsync(HttpMethod.Post, $"entries/{entries[r.Entry]}/restore", null, model.Restore(r.Entry));
                break;
            case DeleteIn d:
                await ExpectAsync(HttpMethod.Post, $"entries/{entries[d.Entry]}/delete", new JsonObject { ["changeset"] = changesets[d.Slot].ToString() }, model.DeleteIn(d.Slot, d.Entry));
                break;
            case RestoreIn r:
                await ExpectAsync(HttpMethod.Post, $"entries/{entries[r.Entry]}/restore", new JsonObject { ["changeset"] = changesets[r.Slot].ToString() }, model.RestoreIn(r.Slot, r.Entry));
                break;
            case Discard d:
            {
                var body = DiscardBody(d);
                Target(d.Slot, body);
                var reason = model.Write(m => m.Discard(d.Slot, d.Entry, d.Part), out var leased);
                await ExpectAsync(HttpMethod.Post, $"entries/{entries[d.Entry]}/drafts/discard", body, reason, leased);
                break;
            }
            case MoveIn m:
            {
                var reason = model.Write(x => x.MoveIn(m.Slot, m.Entry), out var leased);
                await ExpectAsync(HttpMethod.Post, $"changesets/{changesets[m.Slot]}/entries", new JsonObject { ["entry"] = entries[m.Entry].ToString(), ["move"] = true },
                    reason, leased);
                break;
            }
            case MoveOut m:
            {
                var reason = model.Write(x => x.MoveOut(m.Slot, m.Entry), out var leased);
                await ExpectAsync(HttpMethod.Post, $"changesets/{changesets[m.Slot]}/entries/{entries[m.Entry]}/remove", new JsonObject { ["move"] = true }, reason, leased);
                break;
            }
            case Checkpoint c:
            {
                var body = CheckpointBody(c);
                Target(c.Slot, body);
                await ExpectAsync(HttpMethod.Post, $"entries/{entries[c.Entry]}/checkpoints", body, model.Checkpoint(c.Slot, c.Entry, c.Part));
                break;
            }
            case RenameChangeset r:
                await ExpectAsync(HttpMethod.Patch, $"changesets/{changesets[r.Slot]}", RenameBody(), model.Rename(r.Slot));
                break;
            case CreateIn c:
                await ExpectAsync(HttpMethod.Post, "entries", Scratch(changesets[c.Slot]), model.CreateIn(c.Slot));
                break;
            case SharedOnly o:
            {
                var id = Guid.CreateVersion7();
                lock (_scratch)
                {
                    _scratch.Add(id);
                }
                _sharedOnly.Add(id);
                await SendAsync(HttpMethod.Post, "entries", new JsonObject
                {
                    ["type"] = "note", ["id"] = id.ToString(), ["locale"] = "en", ["target"] = "shared",
                    ["fields"] = new JsonObject { ["heading"] = $"{_tag} {Programs.Texts[o.Text]}" },
                }, HttpStatusCode.Created);
                // Writing into the changeset is refused only when it doesn't take edits (as for CreateIn).
                if (o.Kind == 1)
                {
                    var reason = model.CreateIn(o.Slot);
                    await ExpectAsync(HttpMethod.Post, $"entries/{id}/delete", new JsonObject { ["changeset"] = changesets[o.Slot].ToString() }, reason);
                    if (reason is null)
                    {
                        model.SharedOnlyDeletedIn(o.Slot, 1);
                    }
                }
                else if (o.Kind == 2)
                {
                    await ExpectAsync(HttpMethod.Post, $"changesets/{changesets[o.Slot]}/entries", new JsonObject { ["entry"] = id.ToString() }, model.CreateIn(o.Slot));
                }
                break;
            }
            case TakeLease l:
            {
                var body = LeaseBody(l.Slot, l.Part, changesets);
                if (l.TakeOver)
                {
                    body["takeOver"] = true;
                }
                var reason = model.TakeLease(l.Actor, l.Slot, l.Entry, l.Part, l.TakeOver, out var expected);
                var answer = await ExpectAsync(HttpMethod.Post, $"entries/{entries[l.Entry]}/leases", body, reason, client: await ClientAsync(l.Actor));
                if (answer is not null)
                {
                    CheckLease(l, answer, expected);
                }
                break;
            }
            case ReleaseLease l:
            {
                var reason = model.ReleaseLease(l.Actor, l.Slot, l.Entry, l.Part, out var released);
                var answer = await ExpectAsync(HttpMethod.Post, $"entries/{entries[l.Entry]}/leases/release", LeaseBody(l.Slot, l.Part, changesets), reason,
                    client: await ClientAsync(l.Actor));
                if (answer is not null && (bool)answer["released"]! != released)
                {
                    throw new PropertyFailure($"{l} answered released: {answer["released"]}; the model says {released}.");
                }
                break;
            }
            case LapseLeases:
                host.Clock.Advance(host.Services.GetRequiredService<LeaseOptions>().Lifetime + TimeSpan.FromSeconds(1));
                model.LapseLeases();
                break;

            case RestoreVersion v:
            {
                var part = model.Entries[v.Entry].Parts[v.Part];
                var locale = v.Part == 0 ? "invariant" : NoteModel.PartLocales[v.Part];
                var listed = (await SendAsync(HttpMethod.Get, $"entries/{entries[v.Entry]}/versions?locale={locale}&kind=published&limit=100", null, HttpStatusCode.OK))["items"]!.AsArray();
                if (listed.Count != part.History.Count)
                {
                    throw new PropertyFailure($"Part {v.Part} of entry {v.Entry} has {listed.Count} published versions; the model says {part.History.Count}.");
                }
                if (listed.Count == 0)
                {
                    break;
                }
                // Newest first: the oldest is the last.
                var picked = listed[listed.Count - 1 - v.Index % listed.Count]!;
                var read = await SendAsync(HttpMethod.Get, $"entries/{entries[v.Entry]}/versions/{picked["id"]}", null, HttpStatusCode.OK);
                var values = NoteModel.FieldsOf(v.Part).ToDictionary(f => f,
                    f => f == "sections" ? SectionKeys(read["fields"]![f])
                        : f == "target" ? TargetIndex(entries, read["fields"]![f])
                        : (string?)read["fields"]![f], StringComparer.Ordinal);
                AssertFields($"version {picked["number"]} of entry {v.Entry} part {v.Part}", part.History[v.Index % listed.Count], read["fields"]!.AsObject(), entries);
                var body = new JsonObject();
                Target(v.Slot, body);
                var reason = model.Write(m => m.RestoreVersion(v.Slot, v.Entry, v.Part, values), out var leased);
                CheckUnchanged(v, model, await ExpectAsync(HttpMethod.Post, $"entries/{entries[v.Entry]}/versions/{picked["id"]}/restore", body, reason, leased));
                break;
            }
            case SetPublishUntil s:
            {
                var body = new JsonObject
                {
                    ["publishUntil"] = s.Offset is { } offset ? host.Clock.GetUtcNow().AddSeconds(offset).ToString("O") : null,
                };
                if (s.Slot is { } slot)
                {
                    body["changeset"] = changesets[slot].ToString();
                }
                else
                {
                    body["target"] = "shared";
                }
                if (s.Part > 0)
                {
                    body["locales"] = new JsonArray(NoteModel.PartLocales[s.Part]);
                }
                await ExpectAsync(HttpMethod.Post, $"entries/{entries[s.Entry]}/publish-until", body, model.SetPublishUntil(s.Slot, s.Entry, s.Part, s.Offset));
                break;
            }
            case PublishEntryUntil p:
            {
                var body = new JsonObject { ["publishUntil"] = host.Clock.GetUtcNow().AddSeconds(p.Offset).ToString("O") };
                await ExpectAsync(HttpMethod.Post, $"entries/{entries[p.Entry]}/publish", body, model.PublishTogether(p.Entry, p.Offset));
                break;
            }
            case DirectUntil d:
            {
                var at = host.Clock.GetUtcNow().AddSeconds(d.Offset);
                await using var connection = await TestDb.OpenAsync(host.ConnectionString);
                await using var update = connection.Command(
                    "UPDATE aronia.parts SET publish_until = $1, publish_until_failure = NULL, publish_until_attempts = 0, publish_until_retry_at = NULL WHERE entry_id = $2 AND locale = $3");
                update.Bind(at);
                update.Bind(entries[d.Entry]);
                update.Bind(NoteModel.PartLocales[d.Part]);
                await update.ExecuteNonQueryAsync();
                model.DirectUntil(d.Entry, d.Part, d.Offset);
                break;
            }
            case Schedule s:
            {
                // Strictly later than every changeset scheduled before, so the due order is the scheduling order.
                var at = host.Clock.GetUtcNow().AddHours(1).AddSeconds(++_scheduled);
                await ExpectAsync(HttpMethod.Post, $"changesets/{changesets[s.Slot]}/schedule", new JsonObject { ["publishAt"] = at.ToString("O") }, model.Schedule(s.Slot));
                break;
            }
            case UpdateScheduled u:
            {
                var body = UpdateScheduledBody(entries, u);
                NoteModel.UpdateScheduledOutcome? outcome = null;
                var reason = model.Write(m =>
                {
                    outcome = m.UpdateScheduled(u.Slot, u.Entry < 0 ? null : u.Entry, u.Locales);
                    return outcome.Reason;
                }, out var leased);
                var answer = await ExpectAsync(HttpMethod.Post, $"changesets/{changesets[u.Slot]}/update-scheduled", body, reason, leased);
                if (answer is not null && outcome is not null)
                {
                    CheckUpdateScheduled(answer, outcome, entries);
                }
                break;
            }
            case ScheduleMoment s:
            {
                var at = host.Clock.GetUtcNow().AddSeconds(s.Offset);
                await ExpectAsync(HttpMethod.Post, $"changesets/{changesets[s.Slot]}/schedule", new JsonObject { ["publishAt"] = at.ToString("O") }, model.ScheduleMoment(s.Slot, s.Offset));
                break;
            }
            case Unschedule u:
                await ExpectAsync(HttpMethod.Post, $"changesets/{changesets[u.Slot]}/unschedule", null, model.Unschedule(u.Slot));
                break;
            case RequestReview r:
                await ExpectAsync(HttpMethod.Post, $"changesets/{changesets[r.Slot]}/request-review", null, model.RequestReview(r.Slot));
                break;
            case Tick:
            {
                var scheduled = Enumerable.Range(0, changesets.Length).Where(c => model.Slots[c].State == NoteModel.SlotState.Scheduled).ToList();
                host.Clock.Advance(TimeSpan.FromHours(2) + TimeSpan.FromSeconds(NoteModel.LeaseLapseSeconds));
                await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync();
                model.Tick();
                model.LapseLeases();
                foreach (var c in scheduled.Where(c => model.Slots[c].State == NoteModel.SlotState.Open))
                {
                    changesets[c] = await NewChangesetAsync();
                }
                break;
            }
        }
    }

    /// <summary>
    /// A write with a base revision. What it is refused with is what a write without one is (a dry run says), else what the
    /// base says of the fields changed since (the rule as it was before revisions had a layer, from the stored field revisions),
    /// else <c>revisionMismatch</c> when the base was written in another layer. A base this view has shown is never refused for that.
    /// </summary>
    private async Task ExecuteBasedAsync(BasedSet b, NoteModel model, Guid[] entries, Guid[] changesets)
    {
        var s = b.Write;
        var view = s.Slot is { } slot ? changesets[slot] : (Guid?)null;
        var locale = s.Part > 0 ? NoteModel.PartLocales[s.Part] : "en";
        var (readIn, revision) = _revisions!.Pick(s.Entry, b.Read);
        var path = $"entries/{entries[s.Entry]}";
        JsonObject Body()
        {
            var body = new JsonObject { ["set"] = new JsonObject { [s.Field] = s.Field == "sections" ? SectionsJson(s.Value!) : s.Value }, ["locale"] = locale };
            body[view is null ? "target" : "changeset"] = view?.ToString() ?? "shared";
            return body;
        }
        var based = Body();
        based["baseRevision"] = revision;

        using var dry = await SendRawAsync(HttpMethod.Patch, path + "?dryRun=true", Body());
        var answer = JsonNode.Parse(await dry.Content.ReadAsStringAsync())!.AsObject();
        if (!dry.IsSuccessStatusCode)
        {
            var refused = model.Write(m => m.Set(s.Slot, s.Entry, s.Part, s.Field, s.Value), out _);
            using var response = await SendRawAsync(HttpMethod.Patch, path, based);
            var reason = (string?)JsonNode.Parse(await response.Content.ReadAsStringAsync())!["reason"];
            if (refused != (string?)answer["reason"] || (reason != refused && reason is not ("revisionMismatch" or "fieldConflict")))
            {
                throw new PropertyFailure($"{b} was refused with {reason}, and without a base revision with {answer["reason"]}; the model says {refused}.");
            }
            return;
        }

        var changes = !(bool)answer["unchanged"]!;
        var current = (long)(await SendAsync(HttpMethod.Get, $"{path}?locale={locale}{(view is null ? "" : $"&changeset={view}")}", null, HttpStatusCode.OK))["sys"]!["revision"]!;
        var changed = await QueryAsync(
            """
            SELECT CASE WHEN $3::uuid IS NULL THEN p.field_revisions ->> $4 ELSE coalesce(d.field_revisions, p.published_field_revisions) ->> $4 END
            FROM aronia.parts p LEFT JOIN aronia.drafts d ON d.entry_id = p.entry_id AND d.locale = p.locale AND d.changeset_id = $3
            WHERE p.entry_id = $1 AND p.locale = $2
            """, entries[s.Entry], NoteModel.PartLocales[s.Part], view, s.Field) is { } at ? long.Parse(at, System.Globalization.CultureInfo.InvariantCulture) : 0;
        var expected = revision > current ? "revisionMismatch" : changes && changed > revision ? "fieldConflict" : null;
        if (expected is null && changes && _revisions.Elsewhere(s.Entry, view, revision))
        {
            if (_revisions.ShownIn(s.Entry, view, revision))
            {
                throw new PropertyFailure($"{b}: revision {revision} was shown in the view written, yet belongs to another layer.");
            }
            expected = "revisionMismatch";
        }
        try
        {
            if (expected is not null)
            {
                await ExpectAsync(HttpMethod.Patch, path, based, expected);
                return;
            }
            var reason = model.Write(m => m.Set(s.Slot, s.Entry, s.Part, s.Field, s.Value), out var leased);
            CheckUnchanged(b, model, await ExpectAsync(HttpMethod.Patch, path, based, reason, leased));
        }
        catch (PropertyFailure ex)
        {
            throw new PropertyFailure($"With revision {revision}, read in {readIn?.ToString() ?? "the shared draft"} (written to {view?.ToString() ?? "the shared draft"}, at {current}): {ex.Message}", ex);
        }
    }

    /// <summary>Tells the revision model which of the numbers read are publishes'.</summary>
    private async Task SettleRevisionsAsync(Guid[] entries, bool worker)
    {
        var published = new HashSet<(int, long)>();
        for (var e = 0; e < entries.Length; e++)
        {
            foreach (var locale in NoteModel.PartLocales)
            {
                if (await QueryAsync("SELECT published_revision FROM aronia.parts WHERE entry_id = $1 AND locale = $2", entries[e], locale) is { } revision)
                {
                    published.Add((e, long.Parse(revision, System.Globalization.CultureInfo.InvariantCulture)));
                }
            }
        }
        _revisions!.Settle(published, worker);
    }

    /// <summary>
    /// Runs the search indexer after a step (as the worker would, between requests) and checks the draft search documents
    /// match the draft documents: every later removal of an entry, a draft or a changeset meets the rows it wrote.
    /// </summary>
    private async Task IndexAsync(Guid[] entries)
    {
        List<Guid> scratch;
        lock (_scratch)
        {
            scratch = [.. _scratch];
        }
        // The consumer horizon is cluster-wide: another test's open transaction can hold the step's events back a moment.
        for (var attempt = 1; ; attempt++)
        {
            await host.Services.GetRequiredService<Aronia.Search.SearchIndexer>().RunAsync();
            try
            {
                await Invariants.CheckDraftSearchAsync(host.ConnectionString, [.. entries, .. scratch]);
                return;
            }
            catch (PropertyFailure) when (attempt < 50)
            {
                await Task.Delay(100);
            }
        }
    }

    /// <summary>
    /// In every changeset's view, the shared-draft-only notes' summaries (entries.find by title, filtered by the run's
    /// tag): an entry reads from its shared draft (<c>layer: "shared"</c>, its shared draft's title) exactly when it was
    /// never published, the changeset holds no draft of it and records neither its deletion nor its unpublishing; every
    /// such entry is listed; and the rows come in the order of the titles they show (untitled last, then by id), so the
    /// title sort reads the same titles as the summaries.
    /// </summary>
    private async Task CheckSharedSummariesAsync(Guid[] changesets)
    {
        if (_sharedOnly.Count == 0)
        {
            return;
        }
        foreach (var changeset in changesets)
        {
            using var response = await SendRawAsync(HttpMethod.Get, $"entries?type=note&changeset={changeset}&sort=title&limit=100&q={_tag}", null);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                continue;
            }
            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw new PropertyFailure($"entries.find in changeset {changeset}'s view returned {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            }
            var items = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["items"]!.AsArray().Select(i => i!.AsObject()).ToList();
            var facts = await SharedOnlyFactsAsync(changeset);
            for (var i = 1; i < items.Count; i++)
            {
                if (TitleOrder(items[i - 1], items[i]) > 0)
                {
                    throw new PropertyFailure($"In changeset {changeset}'s view, entries.find by title lists '{items[i - 1]["title"]}' ({items[i - 1]["id"]}) before '{items[i]["title"]}' ({items[i]["id"]}).");
                }
            }
            foreach (var item in items)
            {
                var id = Guid.Parse((string)item["id"]!);
                if (item["deleted"] is not null)
                {
                    throw new PropertyFailure($"In changeset {changeset}'s view, entries.find lists {id} as deleted without asking for deleted entries.");
                }
                if (!facts.TryGetValue(id, out var fact))
                {
                    continue;
                }
                var shared = (string?)item["layer"] == "shared";
                if (shared != fact.ReadsShared)
                {
                    throw new PropertyFailure($"In changeset {changeset}'s view, {id} has layer {(string?)item["layer"] ?? "null"}; expected {(fact.ReadsShared ? "shared" : "null")} ({fact}).");
                }
                if (shared && (string?)item["title"] != fact.SharedHeading)
                {
                    throw new PropertyFailure($"In changeset {changeset}'s view, {id} read from its shared draft shows '{item["title"]}', not its shared draft's '{fact.SharedHeading}'.");
                }
            }
            var listed = items.Select(i => Guid.Parse((string)i["id"]!)).ToHashSet();
            if (facts.FirstOrDefault(f => f.Value.ReadsShared && !listed.Contains(f.Key)) is { Key: var missing } && missing != Guid.Empty)
            {
                throw new PropertyFailure($"In changeset {changeset}'s view, entries.find doesn't list {missing}, which reads from its shared draft.");
            }
        }
    }

    private static int TitleOrder(JsonObject a, JsonObject b)
    {
        static string? KeyOf(JsonObject item)
        {
            var key = SortKeys.Of((string?)item["title"], (string?)item["locale"]);
            return key == "!!" ? null : key;
        }
        var (x, y) = (KeyOf(a), KeyOf(b));
        if ((x is null) != (y is null))
        {
            return x is null ? 1 : -1;
        }
        var byKey = x is null && y is null ? 0 : string.CompareOrdinal(x, y);
        return byKey != 0 ? byKey : string.CompareOrdinal((string?)a["id"], (string?)b["id"]);
    }

    private sealed record SharedOnlyFact(bool Active, bool NeverPublished, bool Drafted, bool TakenDown, string? SharedHeading)
    {
        public bool ReadsShared => Active && NeverPublished && !Drafted && !TakenDown && SharedHeading is not null;
    }

    /// <summary>What storage says about each shared-draft-only note, in a changeset's view.</summary>
    private async Task<Dictionary<Guid, SharedOnlyFact>> SharedOnlyFactsAsync(Guid changeset)
    {
        await using var connection = await TestDb.OpenAsync(host.ConnectionString);
        await using var command = connection.Command(
            """
            SELECT e.id, e.lifecycle = 'active' AND (e.created_in IS NULL OR e.created_in = $2),
                   coalesce((SELECT pi.first_published_at IS NULL FROM aronia.parts pi WHERE pi.entry_id = e.id AND pi.locale = ''), false),
                   EXISTS (SELECT 1 FROM aronia.drafts d WHERE d.entry_id = e.id AND d.changeset_id = $2),
                   EXISTS (SELECT 1 FROM aronia.changes c WHERE c.entry_id = e.id AND c.changeset_id = $2 AND c.kind IN ('delete', 'unpublish')),
                   (SELECT d.data ->> 'heading' FROM aronia.drafts d WHERE d.entry_id = e.id AND d.changeset_id IS NULL AND d.locale = 'en')
            FROM aronia.entries e WHERE e.id = ANY($1)
            """);
        command.Bind(_sharedOnly.ToArray());
        command.Bind(changeset);
        await using var reader = await command.ExecuteReaderAsync();
        var facts = new Dictionary<Guid, SharedOnlyFact>();
        while (await reader.ReadAsync())
        {
            facts[reader.GetGuid(0)] = new SharedOnlyFact(reader.GetBoolean(1), reader.GetBoolean(2), reader.GetBoolean(3), reader.GetBoolean(4),
                reader.IsDBNull(5) ? null : reader.GetString(5));
        }
        return facts;
    }

    /// <summary>A throwaway note made in a changeset, with a fresh id (recorded, so the draft search check covers it).</summary>
    private JsonObject Scratch(Guid changeset)
    {
        var id = Guid.CreateVersion7();
        lock (_scratch)
        {
            _scratch.Add(id);
        }
        return new JsonObject
        {
            ["type"] = "note", ["id"] = id.ToString(), ["locale"] = "en", ["changeset"] = changeset.ToString(),
            ["fields"] = new JsonObject { ["heading"] = "Scratch" },
        };
    }

    private static JsonObject LeaseBody(int? slot, int part, Guid[] changesets)
    {
        var body = new JsonObject { ["locale"] = NoteModel.PartLocales[part] };
        if (slot is { } c)
        {
            body["changeset"] = changesets[c].ToString();
        }
        else
        {
            // The shared draft by name: an agent's untargeted lease (the writer's, through an agent) is on its per-client changeset.
            body["target"] = "shared";
        }
        return body;
    }

    /// <summary>A lease answer agrees with the model: held or not, by whom, and whether it was taken from the caller.</summary>
    private void CheckLease(TakeLease l, JsonObject answer, (bool Held, int Holder, bool TakenOver) expected)
    {
        var held = (bool)answer["held"]!;
        var takenOver = (bool)answer["takenOver"]!;
        var holder = (string)answer["lease"]!["actor"]!["id"]!;
        if (held != expected.Held || takenOver != expected.TakenOver)
        {
            throw new PropertyFailure($"{l} answered held: {held}, takenOver: {takenOver}; the model says held: {expected.Held}, takenOver: {expected.TakenOver}.");
        }
        // The writer and the writer's agent are one user: lease answers name them by the same id.
        static int User(int actor) => actor == NoteModel.WriterElsewhere ? NoteModel.Writer : actor;
        if (held)
        {
            if (_holders.TryGetValue(User(l.Actor), out var known) && known != holder)
            {
                throw new PropertyFailure($"{l} names {holder} as the holder; actor {l.Actor} held leases as {known} before.");
            }
            _holders[User(l.Actor)] = holder;
        }
        else if (_holders.TryGetValue(User(expected.Holder), out var other) ? other != holder : _holders.ContainsValue(holder))
        {
            throw new PropertyFailure($"{l} names {holder} as the holder; the model says actor {expected.Holder}.");
        }
    }

    private async Task<HttpClient> ClientAsync(int actor)
    {
        if (actor == NoteModel.Writer)
        {
            return await WriterAsync();
        }
        if (actor == NoteModel.WriterElsewhere)
        {
            return _writerElsewhere ??= host.CreateAuthoringClient(await TokenAsync("claude-code", agent: true));
        }
        return _other ??= host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(OtherEditor, "Kari Nordmann", ["content:read", "content:write"], CancellationToken.None));
    }

    private static JsonObject DiscardBody(Discard d) =>
        d.Part is { } part ? new JsonObject { ["locale"] = part == 0 ? "invariant" : NoteModel.PartLocales[part] } : [];

    private static JsonObject ResolveBody(ResolveAll r, NoteModel.Draft draft, Guid[] changesets)
    {
        var body = new JsonObject
        {
            ["resolutions"] = new JsonArray([.. draft.Conflicts.Order(StringComparer.Ordinal)
                .Select(f => (JsonNode)new JsonObject { ["field"] = f, ["take"] = r.Mine ? "mine" : "theirs" })]),
        };
        if (r.Part > 0)
        {
            body["locale"] = NoteModel.PartLocales[r.Part];
        }
        if (r.Slot is { } slot)
        {
            body["changeset"] = changesets[slot].ToString();
        }
        return body;
    }

    private static JsonArray SectionsJson(string keys) =>
        [.. keys.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(k => (JsonNode)new JsonObject { ["key"] = k, ["type"] = "faq", ["fields"] = new JsonObject { ["items"] = new JsonArray() } })];

    /// <summary>A component list as the model holds it: its keys.</summary>
    private static string SectionKeys(JsonNode? list) => string.Join(",", list!.AsArray().Select(i => (string?)i!["key"]));

    /// <summary>Aronia agrees with the model: published values, every layer's view, and every draft's conflict markers.</summary>
    private async Task CompareAsync(NoteModel model, Guid[] entries, Guid[] changesets)
    {
        for (var e = 0; e < entries.Length; e++)
        {
            var deleted = model.Entries[e].Deleted;
            foreach (var part in new[] { 1, 2 })
            {
                var locale = NoteModel.PartLocales[part];
                var published = await QueryAsync("SELECT doc->'fields' FROM aronia.published_documents WHERE entry_id = $1 AND locale = $2", entries[e], locale);
                var expected = model.PublishedIn(e, part);
                if (expected is null != published is null)
                {
                    throw new PropertyFailure($"Entry {e} is {(published is null ? "not " : "")}live in {locale}; the model says it {(expected is null ? "isn't" : "is")}.");
                }
                if (expected is not null)
                {
                    AssertFields($"published values of entry {e} in {locale}", expected, JsonNode.Parse(published!)!.AsObject(), entries);
                }

                for (var slot = -1; slot < changesets.Length; slot++)
                {
                    int? layer = slot < 0 ? null : slot;
                    var path = $"entries/{entries[e]}?locale={locale}" + (layer is { } c ? $"&changeset={changesets[c]}" : "");
                    if (deleted && !model.VisibleIn(e, layer))
                    {
                        await SendAsync(HttpMethod.Get, path, null, HttpStatusCode.NotFound);
                        continue;
                    }
                    var view = model.View(e, 0, layer);
                    foreach (var (k, v) in model.View(e, part, layer))
                    {
                        view[k] = v;
                    }
                    var read = await SendAsync(HttpMethod.Get, path, null, HttpStatusCode.OK);
                    _revisions?.Read(e, layer is { } shown ? changesets[shown] : null, (long)read["sys"]!["revision"]!);
                    AssertFields($"view of entry {e} in {locale} ({(layer is null ? "shared" : $"changeset {layer}")})", view, read["fields"]!.AsObject(), entries);
                }
            }

            for (var part = 0; part < 3; part++)
            {
                var p = model.Entries[e].Parts[part];
                var until = await QueryAsync("SELECT publish_until::text FROM aronia.parts WHERE entry_id = $1 AND locale = $2", entries[e], NoteModel.PartLocales[part]);
                var actualUntil = until is null ? (DateTimeOffset?)null : DateTimeOffset.Parse(until, System.Globalization.CultureInfo.InvariantCulture);
                var wantedUntil = p.PublishUntil is { } modelUntil ? _clockStart.AddSeconds(modelUntil) : (DateTimeOffset?)null;
                if (actualUntil != wantedUntil)
                {
                    throw new PropertyFailure($"Entry {e} part {part} has end time {actualUntil?.ToString("O") ?? "none"}; the model says {wantedUntil?.ToString("O") ?? "none"}.");
                }
                var failure = await QueryAsync("SELECT publish_until_failure IS NOT NULL FROM aronia.parts WHERE entry_id = $1 AND locale = $2", entries[e], NoteModel.PartLocales[part]);
                var failed = failure is "1" or "True" or "t";
                if (failed != (p.PublishUntilFailure is not null))
                {
                    throw new PropertyFailure($"Entry {e} part {part} {(failed ? "has" : "has no")} end-time failure; the model says {(p.PublishUntilFailure is not null ? "it has" : "it has none")}.");
                }
                var attempts = await QueryAsync("SELECT publish_until_attempts FROM aronia.parts WHERE entry_id = $1 AND locale = $2", entries[e], NoteModel.PartLocales[part]);
                if (int.Parse(attempts ?? "0", System.Globalization.CultureInfo.InvariantCulture) != p.PublishUntilAttempts)
                {
                    throw new PropertyFailure($"Entry {e} part {part} has {attempts} end-time attempts; the model says {p.PublishUntilAttempts}.");
                }
                await AssertConflictsAsync($"shared draft of entry {e} part {part}", p.Shared, entries[e], NoteModel.PartLocales[part], null);
                for (var c = 0; c < changesets.Length; c++)
                {
                    await AssertConflictsAsync($"draft of entry {e} part {part} in changeset {c}", p.Changesets.GetValueOrDefault(c), entries[e], NoteModel.PartLocales[part], changesets[c]);
                }
            }
        }
    }

    private static string TargetIndex(Guid[] entries, JsonNode? reference)
    {
        var id = (string?)reference?["id"];
        var index = Array.FindIndex(entries, e => e.ToString() == id);
        return index >= 0 ? index.ToString() : "0";
    }

    private static void AssertFields(string what, IReadOnlyDictionary<string, string?> expected, JsonObject actual, Guid[] entries)
    {
        foreach (var (field, value) in expected)
        {
            var got = field == "sections" ? SectionKeys(actual[field])
                : field == "target" ? TargetIndex(entries, actual[field])
                : (string?)actual[field];
            var wanted = field == "target" && value is not null && int.TryParse(value, out var target) ? target.ToString() : value;
            if (wanted != got)
            {
                throw new PropertyFailure($"The {what} has {field} = {got ?? "null"}; the model says {wanted ?? "null"}.");
            }
        }
    }

    private async Task AssertConflictsAsync(string what, NoteModel.Draft? expected, Guid entry, string locale, Guid? changeset)
    {
        var row = await QueryAsync(
            "SELECT conflicts FROM aronia.drafts WHERE entry_id = $1 AND locale = $2 AND changeset_id IS NOT DISTINCT FROM $3", entry, locale, changeset);
        var actual = row is null ? [] : JsonNode.Parse(row)!.AsArray().Select(m => (string)m!["field"]! is var field && m["changeset"] is not null
            ? $"{field}: {(field == "sections" ? SectionKeys(m["theirs"]) : (string?)m["theirs"]) ?? "null"}" : field).Order(StringComparer.Ordinal).ToList();
        var wanted = expected is null ? [] : expected.FromPublish.Concat(expected.Theirs.Select(t => $"{t.Key}: {t.Value ?? "null"}")).Order(StringComparer.Ordinal).ToList();
        if (!actual.SequenceEqual(wanted))
        {
            throw new PropertyFailure($"The {what} has conflicts [{string.Join(", ", actual)}]; the model says [{string.Join(", ", wanted)}].");
        }
        if (changeset is null && (row is null) != (expected is null))
        {
            throw new PropertyFailure($"The {what} {(row is null ? "doesn't exist" : "exists")}; the model says it {(expected is null ? "doesn't" : "does")}.");
        }
    }

    private static HttpStatusCode StatusOf(string reason) => reason switch
    {
        "entry" or "draft" or "component" => HttpStatusCode.NotFound,
        "changesetNotOpen" or "fieldConflict" or "revisionMismatch" => HttpStatusCode.Conflict,
        "badInput" => HttpStatusCode.BadRequest,
        "draftLeased" or "missingPermission" => HttpStatusCode.Forbidden,
        _ => HttpStatusCode.UnprocessableEntity,
    };

    /// <summary>
    /// Sends a request (as the writer, unless another client is given) and checks it succeeded, with a <c>leasedBy</c>
    /// warning when the model says so, or failed with the reason the model predicts. Returns the answer when it succeeded.
    /// </summary>
    private async Task<JsonObject?> ExpectAsync(HttpMethod method, string path, JsonObject? body, string? reason, bool? leasedBy = null, HttpClient? client = null)
    {
        using var response = await SendRawAsync(method, path, body, client);
        var text = await response.Content.ReadAsStringAsync();
        if (reason is null)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new PropertyFailure($"{method} {path} failed with {(int)response.StatusCode}; the model says it succeeds: {text}");
            }
            var answer = text.Length == 0 ? [] : JsonNode.Parse(text)!.AsObject();
            if (leasedBy is { } expected)
            {
                var warned = answer["warnings"] is JsonArray warnings && warnings.Any(w => (string?)w?["code"] == "leasedBy");
                if (warned != expected)
                {
                    throw new PropertyFailure($"{method} {path} answered {(warned ? "with" : "without")} a leasedBy warning; the model says {(expected ? "with" : "without")}: {text}");
                }
            }
            return answer;
        }
        var problem = text.Length == 0 ? null : JsonNode.Parse(text) as JsonObject;
        if (response.StatusCode != StatusOf(reason) || (string?)problem?["reason"] != reason)
        {
            throw new PropertyFailure($"{method} {path} returned {(int)response.StatusCode} {problem?["reason"]}; the model says {reason}: {text}");
        }
        return null;
    }

    private static JsonObject? UpdateScheduledBody(Guid[] entries, UpdateScheduled u)
    {
        if (u.Entry < 0 && u.Locales is null)
        {
            return null;
        }
        var body = new JsonObject();
        if (u.Entry >= 0)
        {
            body["entries"] = new JsonArray(entries[u.Entry].ToString());
        }
        if (u.Locales is not null)
        {
            body["locales"] = new JsonArray([.. u.Locales.Select(l => (JsonNode)l)]);
        }
        return body;
    }

    private static void CheckUpdateScheduled(JsonObject answer, NoteModel.UpdateScheduledOutcome outcome, Guid[] entries)
    {
        var actual = answer["taken"] as JsonArray ?? [];
        if (actual.Count != outcome.Taken.Count)
        {
            throw new PropertyFailure($"updateScheduled answered taken {actual.ToJsonString()}; the model says {outcome.Taken.Count} entries.");
        }
        foreach (var expected in outcome.Taken)
        {
            var entry = entries[expected.Entry].ToString();
            var locale = expected.Part == 0 ? null : NoteModel.PartLocales[expected.Part];
            var item = actual.OfType<JsonObject>().FirstOrDefault(o => (string?)o["entry"] == entry && (string?)o["locale"] == locale);
            if (item is null)
            {
                throw new PropertyFailure($"updateScheduled answered taken {actual.ToJsonString()}; the model says entry {expected.Entry} {locale ?? "invariant"}.");
            }
            var fields = item["fields"]!.AsArray().Select(f => (string?)f).ToList();
            if (!fields.SequenceEqual(expected.Fields))
            {
                throw new PropertyFailure($"updateScheduled answered fields {string.Join(",", fields)} for entry {expected.Entry} {locale ?? "invariant"}; the model says {string.Join(",", expected.Fields)}.");
            }
            var replaced = item["replaced"]!.AsArray().Select(f => (string?)f).ToList();
            if (!replaced.SequenceEqual(expected.Replaced))
            {
                throw new PropertyFailure($"updateScheduled answered replaced {string.Join(",", replaced)} for entry {expected.Entry} {locale ?? "invariant"}; the model says {string.Join(",", expected.Replaced)}.");
            }
        }
    }

    private async Task<Guid> NewChangesetAsync()
    {
        var created = await SendAsync(HttpMethod.Post, "changesets", new JsonObject { ["title"] = "Property run" }, HttpStatusCode.Created);
        return Guid.Parse((string)created["id"]!);
    }

    private async Task<HttpResponseMessage> SendRawAsync(HttpMethod method, string path, JsonObject? body, HttpClient? client = null)
    {
        if (method == HttpMethod.Post && path.EndsWith("/abandon", StringComparison.Ordinal))
        {
            return await ConfirmedAsync(path, body, client);
        }
        return await SendOnceAsync(method, path, body, null, client);
    }

    /// <summary>
    /// changesets.abandon, which everyone confirms: its dry run, then the call with the dry run's token. A token gone stale
    /// (a concurrent write into the changeset since the dry run) changed nothing, so the pair runs again; a refusal of the
    /// dry run is the answer, as the call's would be at that moment.
    /// </summary>
    private async Task<HttpResponseMessage> ConfirmedAsync(string path, JsonObject? body, HttpClient? client)
    {
        for (var attempt = 0; ; attempt++)
        {
            var dry = await SendOnceAsync(HttpMethod.Post, path + "?dryRun=true", (JsonObject?)body?.DeepClone(), null, client);
            if (!dry.IsSuccessStatusCode)
            {
                return dry;
            }
            var token = dry.Headers.TryGetValues("Aronia-Confirm-Token", out var values) ? values.Single() : null;
            dry.Dispose();
            var response = await SendOnceAsync(HttpMethod.Post, path, (JsonObject?)body?.DeepClone(), token, client);
            if (response.StatusCode != HttpStatusCode.Conflict || attempt >= 20 ||
                (string?)JsonNode.Parse(await response.Content.ReadAsStringAsync())?["reason"] != "approvalStale")
            {
                return response;
            }
            response.Dispose();
        }
    }

    private async Task<HttpResponseMessage> SendOnceAsync(HttpMethod method, string path, JsonObject? body, string? token, HttpClient? client)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
        }
        if (token is not null)
        {
            request.Headers.Add("Aronia-Confirm-Token", token);
        }
        return await (client ?? _writer ?? host.Authoring).SendAsync(request);
    }

    private async Task<JsonObject> SendAsync(HttpMethod method, string path, JsonObject? body, HttpStatusCode expected, HttpClient? client = null)
    {
        using var response = await SendRawAsync(method, path, body, client);
        var text = await response.Content.ReadAsStringAsync();
        if (response.StatusCode != expected)
        {
            throw new PropertyFailure($"{method} {path} returned {(int)response.StatusCode}, expected {(int)expected}: {text}");
        }
        return text.Length == 0 ? [] : JsonNode.Parse(text)!.AsObject();
    }

    private async Task<string?> QueryAsync(string sql, params object?[] args)
    {
        await using var connection = await TestDb.OpenAsync(host.ConnectionString);
        await using var command = connection.Command(sql);
        foreach (var arg in args)
        {
            command.Bind(arg);
        }
        var result = await command.ExecuteScalarAsync();
        return result is null or DBNull ? null : result.ToString();
    }

    /// <summary>A starting point for <see cref="AroniaTestHost"/> with the test model's sites, the other editor granted, and leases blocking or not.</summary>
    /// <param name="assistant">
    /// Requests through a token whose client is <see cref="Operations.Actor.AssistantClient"/> sign in as the admin assistant
    /// (<see cref="Operations.Actor.Assistant"/>), which no token gives outside tests.
    /// </param>
    public static Task<AroniaTestHost> StartHostAsync(bool blockingLeases = false, bool assistant = false) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>();
            if (assistant)
            {
                cms.Services.TransformActors(a => a.Kind == Operations.ActorKind.User && a.Client == Operations.Actor.AssistantClient ? a with { Assistant = true } : a);
            }
        }, configuration: new Dictionary<string, string?>
        {
            [$"Aronia:Access:Grants:{OtherEditor}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{OwnEntriesWriter}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{OwnEntriesWriter}:OwnOnly"] = "true",
            ["Aronia:Leases:Blocking"] = blockingLeases ? "true" : "false",
        });
}

