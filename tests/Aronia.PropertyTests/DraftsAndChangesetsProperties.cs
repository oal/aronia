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
}
