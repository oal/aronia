using CsCheck;
using Aronia.Testing;

[assembly: AssemblyFixture(typeof(Aronia.PropertyTests.SharedPostgres))]

namespace Aronia.PropertyTests;

/// <summary>Stops the shared Postgres container when the test run ends.</summary>
public sealed class SharedPostgres : IAsyncDisposable
{
    public async ValueTask DisposeAsync() => await AroniaPostgres.DisposeSharedAsync();
}

/// <summary>
/// Random programs of shared-draft and changeset writes (in two locales, with component lists and nulls), publishes,
/// conflict resolutions, abandons, unpublishes, deletes, restores and scheduled changesets agree with the model, and
/// never break the storage invariants. Set <c>ARONIA_PROPERTY_ITERATIONS</c> for a
/// longer run, and <c>ARONIA_PROPERTY_SEED</c> to replay a failure (CsCheck prints the seed).
/// </summary>
public sealed class DraftsAndChangesetsProperties(ITestOutputHelper output)
{
    internal static long Iterations => long.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_ITERATIONS"), out var n) ? n : 25;

    [Fact]
    public async Task Drafts_changesets_and_publishes_follow_the_field_level_merge_rules()
    {
        await using var host = await ProgramRunner.StartHostAsync();
        var runner = new ProgramRunner(host);

        await Programs.Program.SampleAsync(
            async program => await runner.RunAsync(program),
            seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
            iter: Iterations,
            threads: 1,
            print: program => string.Join("\n", program.Select((c, i) => $"{i}: {c}")));
        output.WriteLine("PROPERTY_COUNTS " + string.Join(",", runner.Counts.OrderBy(c => c.Key).Select(c => $"{c.Key}={c.Value}")));
    }

    /// <summary>The program CsCheck found for seed fiKGymJIR_ub: an unchanged draft in a changeset beside an end time (#996).</summary>
    [Fact]
    public async Task Drafts_changesets_and_publishes_handles_seed_fiKGymJIR_ub()
    {
        await using var host = await ProgramRunner.StartHostAsync();
        var runner = new ProgramRunner(host);
        Command[] program =
        [
            new Set(null, 0, 2, "heading", "Norsk"),
            new PublishEntry(0),
            new DirectUntil(0, 1, 600),
            new DirectUntil(0, 2, 600),
            new Tick(),
            new Set(null, 1, 2, "summary", "Beta"),
            new Set(null, 1, 2, "heading", "Beta"),
            new Set(null, 1, 2, "heading", "Aasen"),
            new Set(1, 1, 0, "tagline", "\u200B"),
            new Set(1, 1, 2, "heading", ""),
            new SetPublishUntil(0, 0, 1, -60),
            new PublishChangeset(1),
            new CreateIn(1),
            new DeleteIn(1, 1),
            new BasedSet(new Set(1, 0, 2, "summary", ""), 12),
            new UnpublishIn(1, 0),
            new SectionOp(1, 0, "remove", "f1", null, true),
            new UnpublishIn(0, 0),
            new Set(0, 0, 1, "heading", "Alpha"),
            new Set(0, 0, 2, "heading", "Äpple"),
            new Schedule(0),
            new Checkpoint(null, 0, 1),
            new Tick(),
        ];
        await runner.RunAsync(program);
    }

    /// <summary>The program CsCheck found for seed 9vVuL65yI9xb: an unchanged fork holds an ending entry's end time (#996).</summary>
    [Fact]
    public async Task Drafts_changesets_and_publishes_handles_seed_9vVuL65yI9xb()
    {
        await using var host = await ProgramRunner.StartHostAsync();
        var runner = new ProgramRunner(host);
        Command[] program =
        [
            new Set(null, 1, 2, "heading", "Norsk"),
            new PublishEntry(1),
            new DirectUntil(0, 1, 600),
            new DirectUntil(1, 2, 600),
            new Tick(),
            new BasedSet(new Set(0, 1, 1, "summary", ""), 8),
            new Checkpoint(null, 1, 1),
            new PublishEntryUntil(1, 3000),
            new SetMany(0, 1, 2, "\u200B", "", ""),
            new MoveIn(1, 0),
            new Set(0, 1, 1, "summary", "Alpha"),
            new Schedule(1),
            new Tick(),
            new SetPublishUntil(1, 1, 1, 1800),
            new ResolveAll(0, 1, 0, true),
            new TakeLease(2, 1, 1, 1, false),
            new Discard(0, 1, 2),
            new SharedOnly(0, 1, 7),
            new TakeLease(2, 0, 1, 1, true),
        ];
        await runner.RunAsync(program);
    }

    /// <summary>
    /// The program CsCheck found for seed 6fBUzxKDT4z8: a changeset setting an end time on an entry whose other
    /// language's end time has passed, while a live entry still requires it: publishUntilPassed comes before
    /// referenced (#1125).
    /// </summary>
    [Fact]
    public async Task Drafts_changesets_and_publishes_handles_seed_6fBUzxKDT4z8()
    {
        await using var host = await ProgramRunner.StartHostAsync();
        var runner = new ProgramRunner(host);
        Command[] program =
        [
            new Set(null, 0, 2, "heading", "Norsk"),
            new PublishEntry(0),
            new DirectUntil(0, 1, 600),
            new DirectUntil(0, 2, 600),
            new Tick(),
            new Unpublish(0),
            new Set(null, 0, 0, "sections", "f1"),
            new SectionOp(0, 0, "move", "f1", null, true),
            new SectionOp(0, 0, "move", "f1", "f1", true),
            new Checkpoint(null, 0, 1),
            new SetPublishUntil(0, 1, 1, 3000),
            new ResolveAll(null, 0, 0, false),
            new UpdateScheduled(0, 1, ["en", "nb"]),
            new RestoreVersion(1, 0, 1, 6),
            new SetPublishUntil(null, 1, 0, null),
            new BasedSet(new Set(null, 1, 0, "tagline", "Ålesund"), 6),
            new CreateIn(0),
            new SetTarget(1, 0, 0),
            new SetPublishUntil(1, 0, 2, 600),
            new RestoreVersion(1, 1, 2, 7),
            new Set(null, 1, 1, "summary", ""),
            new PublishChangeset(1),
        ];
        await runner.RunAsync(program);
    }

    /// <summary>
    /// Unpublishing a required entry's fallback language while it stays live is refused when the referrer outlives
    /// it, directly or through a changeset (#1114).
    /// </summary>
    [Fact]
    public async Task Drafts_changesets_and_publishes_refuse_unpublishing_a_fallback_language_that_leaves_a_referrer_without_an_end()
    {
        await using var host = await ProgramRunner.StartHostAsync();
        var runner = new ProgramRunner(host);
        Command[] program =
        [
            new Set(null, 0, 2, "heading", "Norsk"),
            new Set(null, 1, 2, "heading", "Norsk"),
            new PublishEntry(0),
            new PublishEntry(1),
            new SetPublishUntil(null, 1, 1, 600),
            new SetPublishUntil(null, 0, 1, 600),
            new UnpublishPart(0, 2),
            new UnpublishPartIn(1, 0, 2),
            new PublishChangeset(1),
        ];
        await runner.RunAsync(program);
    }

    /// <summary>An entry ending while a changeset that only holds it unchanged comes due: it still comes down (#996).</summary>
    [Fact]
    public async Task Drafts_changesets_and_publishes_take_down_an_entry_ending_beside_an_unchanged_changeset()
    {
        await using var host = await ProgramRunner.StartHostAsync();
        var runner = new ProgramRunner(host);
        Command[] program =
        [
            new DirectUntil(0, 1, 600),
            new MoveIn(1, 0),
            new Schedule(1),
            new Tick(),
        ];
        await runner.RunAsync(program);
    }

    /// <summary>An unreferenced entry ending at a changeset's moment: its unchanged fork does not keep it up (#996).</summary>
    [Fact]
    public async Task Drafts_changesets_and_publishes_take_down_an_unreferenced_entry_ending_at_a_changesets_moment()
    {
        await using var host = await ProgramRunner.StartHostAsync();
        var runner = new ProgramRunner(host);
        Command[] program =
        [
            new DirectUntil(1, 1, 600),
            new MoveIn(1, 1),
            new ScheduleMoment(1, 600),
            new Tick(),
        ];
        await runner.RunAsync(program);
    }

    /// <summary>A real change in a changeset beside an unchanged part: the unchanged part is not republished (#996).</summary>
    [Fact]
    public async Task Drafts_changesets_and_publishes_publish_a_real_change_without_republishing_an_unchanged_part()
    {
        await using var host = await ProgramRunner.StartHostAsync();
        var runner = new ProgramRunner(host);
        Command[] program =
        [
            new DirectUntil(0, 1, 600),
            new MoveIn(1, 0),
            new Set(1, 0, 0, "tagline", "Beta"),
            new Schedule(1),
            new Tick(),
        ];
        await runner.RunAsync(program);
    }
}

/// <summary>
/// The same programs on a host whose edit leases block (<c>Aronia:Leases:Blocking</c>): every write to a part the
/// other editor holds is refused with <c>draftLeased</c> and changes nothing (the advisory run above checks the
/// <c>leasedBy</c> warnings instead).
/// </summary>
public sealed class BlockingLeaseProperties
{
    [Fact]
    public async Task Blocking_edit_leases_refuse_the_writes_they_would_warn()
    {
        await using var host = await ProgramRunner.StartHostAsync(blockingLeases: true);
        var runner = new ProgramRunner(host, blockingLeases: true);

        await Programs.Program.SampleAsync(
            async program => await runner.RunAsync(program),
            seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
            iter: DraftsAndChangesetsProperties.Iterations,
            threads: 1,
            print: program => string.Join("\n", program.Select((c, i) => $"{i}: {c}")));
    }

    /// <summary>
    /// The program CsCheck found for seed 8mhiTtPnC9Bk, shortened: a changeset unpublishes a language that was never published, of an entry
    /// whose required target has ended. There is nothing to take down, so publishUntilPassed of the target is the answer
    /// whichever entry comes first.
    /// </summary>
    [Fact]
    public async Task Blocking_edit_leases_handles_seed_8mhiTtPnC9Bk()
    {
        await using var host = await ProgramRunner.StartHostAsync(blockingLeases: true);
        var runner = new ProgramRunner(host, blockingLeases: true);
        Command[] program =
        [
            new Set(null, 0, 2, "heading", "Norsk"),
            new PublishEntry(0),
            new DirectUntil(0, 1, 600),
            new DirectUntil(0, 2, 600),
            new Tick(),
            new PublishEntryUntil(1, 600),
            new PublishEntryUntil(1, 3000),
            new Tick(),
            new SetMany(0, 0, 2, "Ålesund", "Beta", "Aasen"),
            new UnpublishPartIn(0, 1, 2),
            new PublishChangeset(0),
        ];
        await runner.RunAsync(program);
    }

    /// <summary>
    /// The program CsCheck found for seed 7jHpwdxYc7_l: updateScheduled names locales on a changeset that deletes a
    /// shared-only throwaway entry, so the taken-down entry's asked-for part refuses it (#1158).
    /// </summary>
    [Fact]
    public async Task Blocking_edit_leases_handles_seed_7jHpwdxYc7_l()
    {
        await using var host = await ProgramRunner.StartHostAsync(blockingLeases: true);
        var runner = new ProgramRunner(host, blockingLeases: true);
        Command[] program =
        [
            new DirectUntil(0, 0, 600),
            new SetTarget(0, 1, 1),
            new ScheduleMoment(0, 600),
            new Tick(),
            new SharedOnly(0, 1, 7),
            new PublishChangeset(1),
            new MoveOut(0, 1),
            new LapseLeases(),
            new BasedSet(new Set(null, 1, 1, "heading", "\u200B"), 3),
            new Schedule(0),
            new DeleteIn(1, 1),
            new Checkpoint(null, 1, 2),
            new RestoreVersion(null, 0, 2, 1),
            new SharedOnly(1, 1, 6),
            new Set(1, 1, 2, "summary", ""),
            new RenameChangeset(1),
            new SetTarget(0, 0, 0),
            new UpdateScheduled(0, -1, ["en", "nb"]),
            new TakeLease(2, 0, 1, 2, false),
            new Set(0, 0, 2, "summary", "Aasen"),
        ];
        await runner.RunAsync(program);
    }

    /// <summary>
    /// The reduced program for seed dinHbVgMotc8: updateScheduled takes a shared invariant draft into a scheduled
    /// changeset's invariant part and discards the shared one, which is a write to the invariant part and meets every
    /// whole-part lease on that entry in the layer (docs/spec/13-admin.md#edit-leases); a lease on the shared nb variant
    /// therefore refuses it under blocking leases.
    /// </summary>
    [Fact]
    public async Task Blocking_edit_leases_handle_seed_dinHbVgMotc8()
    {
        await using var host = await ProgramRunner.StartHostAsync(blockingLeases: true);
        var runner = new ProgramRunner(host, blockingLeases: true);
        Command[] program =
        [
            new Set(1, 0, 0, "tagline", "Later"),
            new Schedule(1),
            new Set(null, 0, 0, "tagline", "Shared"),
            new TakeLease(1, null, 0, 2, false),
            new UpdateScheduled(1, 0),
        ];
        await runner.RunAsync(program);
    }
}

/// <summary>
/// The same programs written by the admin assistant for its person (M22-B, docs/spec/08-agents.md#where-its-writes-go)
/// on a host whose leases block: a lease of the same user through another client (an agent of theirs) neither warns
/// nor refuses its writes, while the other editor's leases refuse them as before. (The runs above check that lease
/// against a writer who isn't the assistant: there it is another holder's.)
/// </summary>
public sealed class AssistantWriterProperties
{
    [Fact]
    public async Task The_assistant_is_not_held_back_by_its_persons_own_leases()
    {
        await using var host = await ProgramRunner.StartHostAsync(blockingLeases: true, assistant: true);
        var runner = new ProgramRunner(host, blockingLeases: true, assistantWriter: true);

        await Programs.Program.SampleAsync(
            async program => await runner.RunAsync(program),
            seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
            iter: DraftsAndChangesetsProperties.Iterations,
            threads: 1,
            print: program => string.Join("\n", program.Select((c, i) => $"{i}: {c}")));
    }

    /// <summary>
    /// The program CsCheck found for seed 7251EEDNq6es: a changeset publishes a referrer draft and sets an end time on
    /// the target's unpublished part; the end time takes nothing down at its time, so requiredRefNotLive wins over
    /// referenced (#1158).
    /// </summary>
    [Fact]
    public async Task The_assistant_is_not_held_back_by_its_persons_own_leases_handles_seed_7251EEDNq6es()
    {
        await using var host = await ProgramRunner.StartHostAsync(blockingLeases: true, assistant: true);
        var runner = new ProgramRunner(host, blockingLeases: true, assistantWriter: true);
        Command[] program =
        [
            new DirectUntil(0, 1, 600),
            new UnpublishIn(0, 1),
            new ScheduleMoment(0, 600),
            new Tick(),
            new Set(null, 0, 2, "heading", ""),
            new Set(null, 0, 2, "summary", "Alpha"),
            new Set(0, 0, 0, "tagline", "Äpple"),
            new Set(0, 0, 2, "heading", ""),
            new RestoreVersion(0, 1, 1, 3),
            new SectionOp(1, 1, "insert", "f2", "f2", true),
            new SharedOnly(1, 0, 3),
            new BasedSet(new Set(0, 0, 2, "heading", "Ålesund"), 15),
            new BasedSet(new Set(1, 1, 1, "heading", "Beta"), 2),
            new MoveOut(1, 1),
            new ReleaseLease(1, null, 1, 2),
            new MoveOut(1, 0),
            new PublishEntryUntil(0, 3000),
            new ResolveAll(null, 1, 0, false),
            new BasedSet(new Set(0, 0, 1, "heading", "Alpha"), 1),
            new SetPublishUntil(1, 0, 1, 600),
            new BasedSet(new Set(1, 0, 0, "tagline", "Ålesund"), 2),
            new MoveIn(0, 0),
            new CreateIn(0),
            new MoveIn(1, 1),
            new PublishChangeset(1),
            new TakeLease(0, 0, 0, 2, false),
        ];
        await runner.RunAsync(program);
    }

    /// <summary>
    /// A reduced version of the program CsCheck found for seed 2FDNCPcvDrHb: an end time set on a language that isn't live is still kept
    /// for the entry's next publish of it, so publishing the changeset validates the entry's other live language too.
    /// </summary>
    [Fact]
    public async Task The_assistant_is_not_held_back_by_its_persons_own_leases_handles_seed_2FDNCPcvDrHb()
    {
        await using var host = await ProgramRunner.StartHostAsync(blockingLeases: true, assistant: true);
        var runner = new ProgramRunner(host, blockingLeases: true, assistantWriter: true);
        Command[] program =
        [
            new Set(null, 1, 2, "heading", "Norsk"),
            new DirectUntil(0, 1, 600),
            new SetPublishUntil(1, 1, 2, 600),
            new PublishChangeset(1),
        ];
        await runner.RunAsync(program);
    }
}

/// <summary>
/// The same programs written by a person whose grant covers only the entries they created (grant limits, M21-A):
/// one of the notes is someone else's, and every change to it (a draft write, a publish, a take-down, a recorded
/// delete or restore, and a changeset's publish, schedule or abandon while it holds that note) is refused with
/// <c>missingPermission</c> and changes nothing.
/// </summary>
public sealed class LimitedWriterProperties
{
    [Fact]
    public async Task A_writer_limited_to_their_own_entries_changes_only_those()
    {
        await using var host = await ProgramRunner.StartHostAsync();
        var runner = new ProgramRunner(host, limitedWriter: true);

        await Programs.Program.SampleAsync(
            async program => await runner.RunAsync(program),
            seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
            iter: DraftsAndChangesetsProperties.Iterations,
            threads: 1,
            print: program => string.Join("\n", program.Select((c, i) => $"{i}: {c}")));
    }

    /// <summary>The program CsCheck found for seed fwuqDH7-_rDl: an end time refused beside a changeset that would take the entry down (issue #977).</summary>
    [Fact]
    public async Task A_writer_limited_to_their_own_entries_handles_seed_fwuqDH7_rDl()
    {
        await using var host = await ProgramRunner.StartHostAsync();
        var runner = new ProgramRunner(host, limitedWriter: true);
        Command[] program =
        [
            new Set(null, 0, 2, "heading", "Norsk"),
            new PublishEntry(0),
            new DirectUntil(0, 1, 600),
            new DirectUntil(0, 2, 600),
            new Tick(),
            new DeleteIn(1, 0),
            new Schedule(1),
            new Restore(0),
            new RestoreVersion(null, 0, 1, 1),
            new Schedule(0),
            new SetMany(1, 0, 1, "Welcome", "Alpha", "Ålesund"),
            new ResolveAll(1, 1, 1, false),
            new RequestReview(1),
            new ResolveAll(1, 1, 2, true),
            new Tick(),
            new Checkpoint(1, 0, 2),
            new MoveIn(0, 0),
            new SetTarget(null, 0, 0),
            new Set(0, 1, 0, "tagline", "Aasen"),
            new UnpublishIn(0, 0),
            new Set(null, 1, 1, "heading", ""),
        ];
        await runner.RunAsync(program);
    }

    /// <summary>The program CsCheck found for seed bqxobUjLoBt5: a due changeset that would take down a still-referenced entry.</summary>
    [Fact]
    public async Task A_writer_limited_to_their_own_entries_handles_seed_bqxobUjLoBt5()
    {
        await using var host = await ProgramRunner.StartHostAsync();
        var runner = new ProgramRunner(host, limitedWriter: true);
        Command[] program =
        [
            new DirectUntil(0, 1, 600),
            new UnpublishIn(0, 1),
            new ScheduleMoment(0, 600),
            new Tick(),
            new UnpublishIn(1, 0),
            new RestoreIn(0, 0),
            new SharedOnly(0, 1, 6),
            new PublishChangeset(0),
            new SetTarget(null, 0, 0),
            new Unschedule(1),
            new MoveIn(1, 1),
            new RestoreIn(1, 0),
            new Set(null, 1, 2, "heading", "Ålesund"),
            new RequestReview(1),
            new Schedule(1),
            new BasedSet(new Set(0, 0, 1, "heading", "Äpple"), 13),
            new Tick(),
        ];
        await runner.RunAsync(program);
    }
}
