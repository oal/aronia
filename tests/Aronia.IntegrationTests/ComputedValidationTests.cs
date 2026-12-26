using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Content;
using Aronia.Json;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Sync;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// The test model with a computed value on its author (<c>card</c>), whose code can throw: when <see cref="Refuses"/> says so of an
/// author, with the author's email (personal data) in the exception's text, as a parser's would have.
/// </summary>
internal sealed class CardModel : IContentModel
{
    private static readonly AsyncLocal<Func<Author, bool>?> Current = new();

    private static readonly string Hash = "sha256:" + Convert.ToHexStringLower(SHA256.HashData("card"u8));

    /// <summary>What the code can't take, for the hosts the running test starts from now on.</summary>
    public static Func<Author, bool> Refuses { set => Current.Value = value; }

    public static ContentModel Model
    {
        get
        {
            var refuses = Current.Value ?? (_ => false);
            var manifest = JsonNode.Parse(TestModel.TestModel.ManifestJson)!.AsObject();
            SchemaPlanTests.Type(manifest, "author")["computed"] =
                new JsonArray(new JsonObject { ["key"] = "card", ["kind"] = "text", ["format"] = null, ["nullable"] = false });
            manifest["hash"] = Hash;
            var own = TestModel.TestModel.Model;
            var author = own.Find<Author>()!;
            var types = own.Types.Select(t => t.Key != author.Key ? t : new ContentTypeInfo<Author>(author.Key, author.ToFields, author.FromFields,
                a => refuses(a) ? throw new InvalidOperationException($"No card for {a.Name} <{a.Email}>") : new JsonObject { ["card"] = $"{a.Name}: {a.Bio}" }));
            return new ContentModel(manifest.ToJsonString(), Hash, [.. types], own.Sites);
        }
    }
}

/// <summary>
/// A <c>[Computed]</c> value that can't be computed refuses a publish, and everything that says whether a publish would go through says
/// the same (docs/spec/03-content-model.md#computed-values).
/// </summary>
public sealed class ComputedValidationTests
{
    private const string Mark = "nordmann.example";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Actor Withholding = Actor.LocalDeveloper("test") with { WithholdsPersonalData = true };

    private static Task<AroniaTestHost> StartAsync() => AroniaTestHost.StartAsync<CardModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());

    private static bool Unlucky(Author author) => author.Name.Contains("Unlucky", StringComparison.Ordinal);

    private static JsonObject Author(string name, string? bio = null) =>
        new() { ["name"] = name, ["bio"] = bio, ["email"] = $"kari@{Mark}" };

    private static async Task<Guid> PublishedAsync(AroniaTestHost host, string name, string? bio = null)
    {
        var id = (await host.ExecuteAsync(new CreateEntry { Type = "author", Target = "shared", Fields = Author(name, bio) })).Entry.Id;
        await host.PublishAsync(id);
        return id;
    }

    private static async Task<Guid> ChangesetAsync(AroniaTestHost host, string title, params (Guid Entry, string? Locale, JsonObject Set)[] edits)
    {
        var changeset = (await host.ExecuteAsync(new CreateChangeset { Title = title })).Id;
        foreach (var (entry, locale, set) in edits)
        {
            await host.ExecuteAsync(new UpdateEntry { Entry = entry, Locale = locale, Set = set, Changeset = changeset });
        }
        return changeset;
    }

    private static async Task<Problem> RefusedAsync<T>(AroniaTestHost host, IOperation<T> operation, bool dryRun = false, Actor? actor = null) =>
        (await Assert.ThrowsAsync<ProblemException>(() =>
            host.Executor.ExecuteAsync(operation, new ExecutionOptions(actor ?? Actor.LocalDeveloper("test"), dryRun), Ct))).Problem;

    private static string Json(Problem problem) => JsonSerializer.Serialize(problem, AroniaJsonContext.Default.Problem);

    private static void IsUncomputed(Problem problem, Guid entry, string? locale = null)
    {
        Assert.Equal((ProblemCode.Validation, "fieldInvalid", "A computed field couldn't be computed"), (problem.Code, problem.Reason, problem.Title));
        Assert.Contains(entry.ToString(), problem.Detail, StringComparison.Ordinal);
        Assert.Contains("No card for", problem.Detail, StringComparison.Ordinal);
        var error = Assert.Single(problem.Errors);
        Assert.Equal(("/fields/card", "fieldInvalid", entry, locale), (error.Pointer, error.Code, error.Entry, error.Locale));
    }

    private static ScheduleChangeset Schedule(AroniaTestHost host, Guid changeset, int hours) =>
        new() { Changeset = changeset, PublishAt = host.Clock.GetUtcNow().AddHours(hours) };

    [Fact]
    public async Task Everything_that_checks_a_changeset_says_what_publishing_it_would()
    {
        CardModel.Refuses = Unlucky;
        await using var host = await StartAsync();
        var kari = await PublishedAsync(host, "Kari");
        var ola = await PublishedAsync(host, "Ola");
        var per = await PublishedAsync(host, "Per");
        var changeset = await ChangesetAsync(host, "Names",
            (kari, null, new() { ["name"] = "Unlucky Kari" }), (ola, null, new() { ["name"] = "Unlucky Ola" }), (per, null, new() { ["name"] = "Lucky Per" }));

        var validation = await host.ExecuteAsync(new ValidateChangeset { Changeset = changeset });
        Assert.False(validation.Valid);
        Assert.Equal(2, validation.ProblemCount);
        Assert.Equal(new[] { kari, ola }.Order(), validation.Problems.Select(p => p.Entry!.Value).Order());
        Assert.All(validation.Problems, p => IsUncomputed(p.Problem, p.Entry!.Value, "en"));

        var first = validation.Problems[0].Entry!.Value;
        IsUncomputed(await RefusedAsync(host, new RequestChangesetReview { Changeset = changeset }, dryRun: true), first, "en");
        IsUncomputed(await RefusedAsync(host, new RequestChangesetReview { Changeset = changeset }), first, "en");
        IsUncomputed(await RefusedAsync(host, Schedule(host, changeset, 1)), first, "en");
        var dryRun = await RefusedAsync(host, new PublishChangeset { Changeset = changeset }, dryRun: true);
        IsUncomputed(dryRun, first, "en");
        Assert.Contains("changesets.validate lists every problem", dryRun.Hint, StringComparison.Ordinal);
        Assert.Equal(Json(dryRun), Json(await RefusedAsync(host, new PublishChangeset { Changeset = changeset })));

        // Without them the rest publishes, with its value.
        foreach (var id in new[] { kari, ola })
        {
            await host.ExecuteAsync(new RemoveChangesetEntry { Changeset = changeset, Entry = id });
        }
        Assert.True((await host.ExecuteAsync(new ValidateChangeset { Changeset = changeset })).Valid);
        await host.ExecuteAsync(new PublishChangeset { Changeset = changeset });
        Assert.Equal("Lucky Per: ", await CardAsync(host, per));

        // An entry's own publish names it too.
        await host.ExecuteAsync(new UpdateEntry { Entry = kari, Target = "shared", Set = new JsonObject { ["name"] = "Unlucky Kari" } });
        IsUncomputed(await RefusedAsync(host, new PublishEntry { Entry = kari }, dryRun: true), kari, "en");
        IsUncomputed(await RefusedAsync(host, new PublishEntry { Entry = kari }), kari, "en");
    }

    private static async Task<string?> CardAsync(AroniaTestHost host, Guid entry, string locale = "en") =>
        (string?)(await host.Query.GetJson($"entries/{entry}?site=docs&locale={locale}")).Expect(HttpStatusCode.OK).Json["fields"]!["card"];

    /// <summary>Publishing takes the values validation computed: the code runs once for each document, as it did when only writing ran it.</summary>
    [Fact]
    public async Task A_publish_computes_each_documents_values_once()
    {
        var computed = 0;
        CardModel.Refuses = _ => Interlocked.Increment(ref computed) < 0;
        await using var host = await StartAsync();
        var entries = new List<Guid>();
        foreach (var name in new[] { "Kari", "Ola", "Per" })
        {
            entries.Add(await PublishedAsync(host, name));
        }
        var changeset = await ChangesetAsync(host, "Bios", [.. entries.Select(e => (e, (string?)"en", new JsonObject { ["bio"] = "New" }))]);
        computed = 0;
        await host.ExecuteAsync(new PublishChangeset { Changeset = changeset });
        Assert.Equal(entries.Count, computed);
    }

    /// <summary>A rule that a field breaks comes first: it says more than the code that then fails on the field.</summary>
    [Fact]
    public async Task A_broken_rule_is_reported_before_the_code_that_fails_on_it()
    {
        CardModel.Refuses = Unlucky;
        await using var host = await StartAsync();
        await PublishedAsync(host, "Taken by Kari");
        var ola = await PublishedAsync(host, "Ola");
        CardModel.Refuses = _ => true;
        await using var later = await host.RestartAsync();
        var changeset = await ChangesetAsync(later, "Names", (ola, null, new() { ["name"] = "Taken by Kari" }));
        Assert.Equal("notUnique", Assert.Single((await later.ExecuteAsync(new ValidateChangeset { Changeset = changeset })).Problems).Problem.Reason);
    }

    /// <summary>Approving checks again: code that stopped taking the values since the review was asked for refuses it, whatever it throws.</summary>
    [Fact]
    public async Task An_approval_says_what_publishing_would()
    {
        CardModel.Refuses = _ => false;
        await using var host = await StartAsync();
        var kari = await PublishedAsync(host, "Kari");
        var changeset = await ChangesetAsync(host, "Names", (kari, null, new() { ["name"] = "Unlucky Kari" }));
        await host.ExecuteAsync(new RequestChangesetReview { Changeset = changeset });

        CardModel.Refuses = Unlucky;
        await using var later = await host.RestartAsync();
        var hash = (await later.ExecuteAsync(new GetChangeset { Changeset = changeset })).ContentHash!;
        IsUncomputed(await RefusedAsync(later, new ApproveChangeset { Changeset = changeset, ContentHash = hash }, actor: await SchemaPlanTests.SteppedUpPersonAsync(later)), kari, "en");

        CardModel.Refuses = author => Unlucky(author) ? throw new OperationCanceledException("No card for you") : false;
        await using var last = await later.RestartAsync();
        IsUncomputed(await RefusedAsync(last, new PublishChangeset { Changeset = changeset }), kari, "en");
    }

    /// <summary>What isn't published doesn't count; what is, does in every locale, since publishing writes all of an entry's documents again.</summary>
    [Fact]
    public async Task Only_the_locales_that_will_be_live_count()
    {
        static bool Grumpy(Author author) => author.Bio?.Contains("Grumpy", StringComparison.Ordinal) == true;
        CardModel.Refuses = Grumpy;
        await using var host = await StartAsync();
        var kari = await PublishedAsync(host, "Kari", "Kind");
        await host.ExecuteAsync(new UpdateEntry { Entry = kari, Locale = "nb", Target = "shared", Set = new JsonObject { ["bio"] = "Snill" } });
        await host.PublishAsync(kari);

        // A draft outside the changeset, in a locale it doesn't publish, is nobody's problem.
        await host.ExecuteAsync(new UpdateEntry { Entry = kari, Locale = "nb", Target = "shared", Set = new JsonObject { ["bio"] = "Grumpy" } });
        var english = await ChangesetAsync(host, "English", (kari, "en", new() { ["bio"] = "Kinder" }));
        Assert.True((await host.ExecuteAsync(new ValidateChangeset { Changeset = english })).Valid);
        IsUncomputed(await RefusedAsync(host, new PublishEntry { Entry = kari, Locales = ["nb"] }), kari, "nb");
        await host.ExecuteAsync(new PublishChangeset { Changeset = english });
        Assert.Equal(("Kari: Kinder", "Kari: Snill"), (await CardAsync(host, kari), await CardAsync(host, kari, "nb")));

        // Code that no longer takes what is live in Norwegian refuses an English change, as it is written again with it.
        CardModel.Refuses = author => author.Bio == "Snill";
        await using var later = await host.RestartAsync();
        var again = await ChangesetAsync(later, "English again", (kari, "en", new() { ["bio"] = "Kindest" }));
        IsUncomputed((await later.ExecuteAsync(new ValidateChangeset { Changeset = again })).Problem!, kari, "nb");
        IsUncomputed(await RefusedAsync(later, new PublishChangeset { Changeset = again }), kari, "nb");
        // Taking the locale down with it leaves nothing the code can't take.
        await later.ExecuteAsync(new UnpublishEntry { Entry = kari, Locales = ["nb"], Changeset = again });
        Assert.True((await later.ExecuteAsync(new ValidateChangeset { Changeset = again })).Valid);
        await later.ExecuteAsync(new PublishChangeset { Changeset = again });
        Assert.Equal("Kari: Kindest", await CardAsync(later, kari));
    }

    /// <summary>A scheduled changeset is computed over what the changesets due before it leave published.</summary>
    [Fact]
    public async Task Scheduled_changesets_are_computed_over_what_is_published_before_them()
    {
        // Neither half is a problem alone.
        CardModel.Refuses = author => author.Name == "Olsen" && author.Bio == "Married";
        await using var host = await StartAsync();
        var kari = await PublishedAsync(host, "Kari", "Single");
        var name = await ChangesetAsync(host, "New name", (kari, null, new() { ["name"] = "Olsen" }));
        var bio = await ChangesetAsync(host, "New bio", (kari, "en", new() { ["bio"] = "Married" }));
        await host.ExecuteAsync(Schedule(host, name, 2));

        // Fine now, and due before it; not after it, nor once it is due after the other.
        Assert.False((await host.ExecuteAsync(new ValidateChangeset { Changeset = bio })).Valid);
        IsUncomputed(await RefusedAsync(host, Schedule(host, bio, 3)), kari, "en");
        foreach (var refused in new[]
        {
            await RefusedAsync(host, Schedule(host, bio, 1)),
            await RefusedAsync(host, new PublishChangeset { Changeset = bio }),
            (await host.ExecuteAsync(new ValidateChangeset { Changeset = bio })).Problem!,
        })
        {
            Assert.Equal("breaksScheduled", refused.Reason);
            Assert.Equal(name.ToString(), (string?)refused.Extensions!["changeset"]!["id"]);
            Assert.Equal("fieldInvalid", (string?)refused.Extensions["cause"]!["reason"]);
            Assert.Contains(refused.Errors, e => e.Pointer == "/fields/card" && e.Entry == kari);
            Assert.Contains($"kari@{Mark}", Json(refused), StringComparison.Ordinal);
        }

        // Once the first has published, what the other would make is refused as its own problem.
        await host.ExecuteAsync(new UnscheduleChangeset { Changeset = name });
        await host.ExecuteAsync(Schedule(host, bio, 1));
        IsUncomputed(await RefusedAsync(host, Schedule(host, name, 2)), kari, "en");
    }

    /// <summary>A changeset that new code can't compute fails when due whatever else is published, so it holds up nobody.</summary>
    [Fact]
    public async Task A_scheduled_changeset_broken_by_new_code_blocks_nothing_and_fails_when_due()
    {
        await using var host = await StartAsync();
        var kari = await PublishedAsync(host, "Kari");
        var ola = await PublishedAsync(host, "Ola");
        var changeset = await ChangesetAsync(host, "Names", (kari, null, new() { ["name"] = "Unlucky Kari" }));
        await host.ExecuteAsync(Schedule(host, changeset, 1));

        CardModel.Refuses = Unlucky;
        await using var later = await host.RestartAsync();
        await later.ExecuteAsync(new UpdateEntry { Entry = ola, Target = "shared", Set = new JsonObject { ["name"] = "Ola Olsen" } });
        await later.PublishAsync(ola);

        later.Clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(1, await later.Services.GetRequiredService<ScheduledPublisher>().RunDueAsync(Ct));
        var failed = await later.ExecuteAsync(new GetChangeset { Changeset = changeset });
        Assert.Equal("failed", failed.State);
        Assert.Contains($"kari@{Mark}", failed.Failure!.ToJsonString(), StringComparison.Ordinal);
        var shown = await later.Executor.ExecuteAsync(new GetChangeset { Changeset = changeset }, new ExecutionOptions(Withholding), Ct);
        Assert.Equal(EntryLoader.WithheldText, (string?)shown.Failure!["detail"]);
        Assert.DoesNotContain(Mark, shown.Failure.ToJsonString(), StringComparison.Ordinal);
    }

    /// <summary>The exception's text may name any field's value, so an actor that withholds personal data gets it nowhere.</summary>
    [Fact]
    public async Task What_the_exception_says_is_withheld_wherever_the_problem_shows()
    {
        CardModel.Refuses = author => Unlucky(author) || (author.Name == "Olsen" && author.Bio == "Married");
        await using var host = await StartAsync();
        var kari = await PublishedAsync(host, "Kari", "Single");
        var ola = await PublishedAsync(host, "Ola");
        var name = await ChangesetAsync(host, "New name", (kari, null, new() { ["name"] = "Olsen" }));
        await host.ExecuteAsync(Schedule(host, name, 2));
        var bio = await ChangesetAsync(host, "New bio", (kari, "en", new() { ["bio"] = "Married" }));
        var unlucky = await ChangesetAsync(host, "Unlucky", (kari, null, new() { ["name"] = "Unlucky Kari" }), (ola, null, new() { ["name"] = "Unlucky Ola" }));

        var problems = new List<Problem>
        {
            await RefusedAsync(host, new RequestChangesetReview { Changeset = unlucky }, dryRun: true, Withholding),
            await RefusedAsync(host, new PublishChangeset { Changeset = unlucky }, dryRun: true, Withholding),
            await RefusedAsync(host, Schedule(host, unlucky, 1), dryRun: true, Withholding),
            await RefusedAsync(host, new RequestChangesetReview { Changeset = bio }, dryRun: true, Withholding),
            await RefusedAsync(host, new PublishChangeset { Changeset = bio }, dryRun: true, Withholding),
            await RefusedAsync(host, Schedule(host, bio, 1), dryRun: true, Withholding),
            await RefusedAsync(host, Schedule(host, bio, 3), dryRun: true, Withholding),
        };
        foreach (var changeset in new[] { unlucky, bio })
        {
            var validation = await host.Executor.ExecuteAsync(new ValidateChangeset { Changeset = changeset }, new ExecutionOptions(Withholding), Ct);
            problems.Add(validation.Problem!);
            problems.AddRange(validation.Problems.Select(p => p.Problem));
        }
        Assert.Equal(12, problems.Count);
        Assert.Equal(5, problems.Count(p => p.Reason == "breaksScheduled"));
        foreach (var problem in problems)
        {
            Assert.DoesNotContain(Mark, Json(problem), StringComparison.Ordinal);
            Assert.Equal(EntryLoader.WithheldText, problem.Detail);
            // What failed, and where, is still said.
            Assert.Contains(problem.Errors, e => e.Pointer == "/fields/card" && e.Entry is not null);
        }
    }

    /// <summary>Sync validates its changeset as publishing would: the entry that can't be computed here is set aside, and the rest goes on.</summary>
    [Fact]
    public async Task A_sync_sets_aside_an_entry_that_cant_be_computed_here()
    {
        await using var source = await StartAsync();
        var kari = await PublishedAsync(source, "Unlucky Kari");
        var ola = await PublishedAsync(source, "Ola");
        var deadline = DateTime.UtcNow.AddSeconds(30);
        await source.WaitForEventsAsync(Ct);
        SyncChanges changes;
        while ((changes = await source.ExecuteAsync(new GetSyncChanges())).Items.Count < 2)
        {
            Assert.True(DateTime.UtcNow < deadline, "the source's change feed shows both");
            await Task.Delay(50, Ct);
        }

        CardModel.Refuses = Unlucky;
        await using var target = await StartAsync();
        var steps = new List<SyncResult> { await target.Executor.ExecuteAsync(new SyncPush { Changes = changes }, new ExecutionOptions(Withholding), Ct) };
        while (steps[^1].Step != "published")
        {
            Assert.True(steps.Count < 10, string.Join(", ", steps.Select(s => s.Step)));
            steps.Add(await target.Executor.ExecuteAsync(new SyncPush { Changes = changes with { Items = [], Since = changes.Next }, Finish = true }, new ExecutionOptions(Withholding), Ct));
        }
        var aside = Assert.Single(steps.SelectMany(s => s.Conflicts));
        Assert.Equal((kari, "invalid"), (aside.Entry, aside.Reason));
        Assert.DoesNotContain(Mark, aside.Detail, StringComparison.Ordinal);
        Assert.Equal("Ola: ", await CardAsync(target, ola));
    }
}
