using System.Text.Json.Nodes;
using CsCheck;
using Aronia.Content;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Operations.Tokens;
using Aronia.Problems;
using Aronia.Sync;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.TestStorage;
using OperationPublish = Aronia.Operations.Entries.PublishEntry;
using OperationSetPublishUntil = Aronia.Operations.Entries.SetPublishUntil;

namespace Aronia.PropertyTests;

/// <summary>
/// Short random programs of source operations (edits, publishes, single-language publishes, unpublishes, deletes,
/// restores, moves, visibility and end times) and reviewer work in an open sync changeset, with several syncs in both
/// directions. A dry run precedes every sync and must give the same result. Reviewer work must not disappear without
/// a conflict or --theirs, and an open changeset's sync never throws. Set <c>ARONIA_PROPERTY_ITERATIONS</c> for a
/// longer run and <c>ARONIA_PROPERTY_SEED</c> to replay a failure.
/// </summary>
public sealed class SyncProperties : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const int EntryCount = 3;

    private static readonly string[] Locales = ["en", "nb"];
    private static readonly string[] Texts = ["Alpha", "Beta", "Gamma", "Delta"];

    private sealed record SyncCase(bool Push, SyncCommand[] Commands)
    {
        public override string ToString() => $"{(Push ? "push" : "pull")}: {string.Join("; ", Commands.Select(c => c.ToString()))}";
    }

    private abstract record SyncCommand
    {
        public abstract override string ToString();
    }

    private sealed record SourceEdit(int Which, string Locale, string Text) : SyncCommand
    {
        public override string ToString() => $"edit {Which} {Locale} {Text}";
    }

    private sealed record SourceRevert(int Which) : SyncCommand
    {
        public override string ToString() => $"revert {Which}";
    }

    private sealed record SourcePublish(int Which) : SyncCommand
    {
        public override string ToString() => $"publish {Which}";
    }

    private sealed record SourcePublishLanguage(int Which, string Locale) : SyncCommand
    {
        public override string ToString() => $"publish {Which} {Locale}";
    }

    private sealed record SourceUnpublishAll(int Which) : SyncCommand
    {
        public override string ToString() => $"unpublish {Which}";
    }

    private sealed record SourceUnpublishLanguage(int Which, string Locale) : SyncCommand
    {
        public override string ToString() => $"unpublish {Which} {Locale}";
    }

    private sealed record SourceDelete(int Which) : SyncCommand
    {
        public override string ToString() => $"delete {Which}";
    }

    private sealed record SourceRestore(int Which) : SyncCommand
    {
        public override string ToString() => $"restore {Which}";
    }

    private sealed record SourceMove(int Which) : SyncCommand
    {
        public override string ToString() => $"move {Which}";
    }

    private sealed record SourceMoveUnderNew(int Which) : SyncCommand
    {
        public override string ToString() => $"move {Which} under a new page";
    }

    private sealed record SourceVisibility(int Which) : SyncCommand
    {
        public override string ToString() => $"visibility {Which}";
    }

    private sealed record SourceEndTime(int Which, string? Locale, bool Clear) : SyncCommand
    {
        public override string ToString() => $"end {Which} {Locale ?? "entry"} {(Clear ? "clear" : "set")}";
    }

    private sealed record SourceReferMissing(int Which) : SyncCommand
    {
        public override string ToString() => $"referMissing {Which}";
    }

    private sealed record ReviewerEdit(int Which, string Locale, string Text) : SyncCommand
    {
        public override string ToString() => $"reviewerEdit {Which} {Locale} {Text}";
    }

    private sealed record ReviewerPage(int Which) : SyncCommand
    {
        public override string ToString() => $"reviewerPage {Which}";
    }

    private sealed record SyncNow(bool Theirs) : SyncCommand
    {
        public override string ToString() => $"sync{(Theirs ? " --theirs" : "")}";
    }

    private sealed record SyncFinish : SyncCommand
    {
        public override string ToString() => "finish";
    }

    private sealed record ReviewerWork(Guid Entry, string? Locale, string? Field, string? Value);

    private static readonly Gen<int> Entry = Gen.Int[0, EntryCount - 1];
    private static readonly Gen<string> Locale = Gen.Int[0, Locales.Length - 1].Select(i => Locales[i]);
    private static readonly Gen<string> Text = Gen.Int[0, Texts.Length - 1].Select(i => Texts[i]);

    private static readonly Gen<SyncCommand> SourceOp = Gen.Frequency(
        (6, Gen.Select(Entry, Locale, Text, (e, l, t) => (SyncCommand)new SourceEdit(e, l, t))),
        (3, Entry.Select(e => (SyncCommand)new SourceRevert(e))),
        (2, Entry.Select(e => (SyncCommand)new SourcePublish(e))),
        (2, Gen.Select(Entry, Locale, (e, l) => (SyncCommand)new SourcePublishLanguage(e, l))),
        (2, Entry.Select(e => (SyncCommand)new SourceUnpublishAll(e))),
        (2, Gen.Select(Entry, Locale, (e, l) => (SyncCommand)new SourceUnpublishLanguage(e, l))),
        (2, Entry.Select(e => (SyncCommand)new SourceDelete(e))),
        (2, Entry.Select(e => (SyncCommand)new SourceRestore(e))),
        (2, Entry.Select(e => (SyncCommand)new SourceMove(e))),
        (2, Entry.Select(e => (SyncCommand)new SourceMoveUnderNew(e))),
        (2, Entry.Select(e => (SyncCommand)new SourceVisibility(e))),
        (3, Gen.Select(Entry, Gen.Int[-1, Locales.Length - 1], Gen.Bool,
            (e, l, clear) => (SyncCommand)new SourceEndTime(e, l < 0 ? null : Locales[l], clear))),
        (1, Entry.Select(e => (SyncCommand)new SourceReferMissing(e))));

    private static readonly Gen<SyncCommand> ReviewerOp = Gen.Frequency(
        (5, Gen.Select(Entry, Locale, Text, (e, l, t) => (SyncCommand)new ReviewerEdit(e, l, "Reviewed " + t))),
        (3, Gen.Int[-1, EntryCount - 1].Select(e => (SyncCommand)new ReviewerPage(e))));

    private static SyncCase Build(bool push, int scenario, bool theirs, string locale, string text, SyncCommand[] extra)
    {
        var commands = new List<SyncCommand>
        {
            new SourceEdit(1, "en", "Source A"),
            new SourceEdit(2, "en", "Source B"),
        };
        switch (scenario)
        {
            case 0:
                commands.Add(new SyncNow(false));
                commands.Add(new ReviewerEdit(0, locale, "Reviewed " + text));
                commands.Add(new SourceEdit(0, "en", "Temporary " + text));
                commands.Add(new SourceRevert(0));
                commands.Add(new SyncNow(theirs));
                break;
            case 1:
                commands.Add(new SourceEdit(0, "en", "Source E " + text));
                commands.Add(new SyncNow(false));
                commands.Add(new ReviewerEdit(0, locale, "Reviewed " + text));
                commands.Add(new SourceRevert(0));
                commands.Add(new SyncNow(theirs));
                break;
            case 2:
                commands.Add(new SyncNow(false));
                commands.Add(new SourceEdit(1, locale, "Source A changed " + text));
                commands.Add(new SourceUnpublishAll(2));
                commands.Add(new SyncNow(theirs));
                break;
            case 3:
                commands.Add(new SyncNow(false));
                commands.Add(new ReviewerPage(2));
                commands.Add(new SourceUnpublishAll(2));
                commands.Add(new SyncNow(theirs));
                break;
            case 4:
                commands.Add(new SourceEdit(0, "en", "Source E " + text));
                commands.Add(new SyncNow(false));
                commands.Add(new SourceReferMissing(0));
                commands.Add(new SyncNow(theirs));
                break;
            case 5:
                commands.Add(new SyncNow(false));
                commands.Add(new SyncFinish());
                commands.Add(new SourceDelete(2));
                commands.Add(new SyncNow(false));
                commands.Add(new SyncFinish());
                commands.Add(new SourceEdit(1, "en", "Source A changed " + text));
                commands.Add(new SyncNow(false));
                break;
            case 6:
                commands.Add(new SourceUnpublishLanguage(2, "en"));
                commands.Add(new SourceUnpublishLanguage(2, "nb"));
                commands.Add(new SyncNow(false));
                commands.Add(new SourcePublishLanguage(2, locale));
                commands.Add(new SyncNow(theirs));
                break;
            default:
                commands.AddRange(extra);
                commands.Add(new SyncNow(false));
                commands.AddRange(extra);
                commands.Add(new SyncNow(theirs));
                break;
        }
        return new SyncCase(push, [.. commands]);
    }

    private static readonly Gen<SyncCase> Case = Gen.Select(
        Gen.Select(Gen.Bool, Gen.Int[0, 7], Gen.Frequency((3, Gen.Const(false)), (2, Gen.Const(true))),
            (push, scenario, theirs) => (push, scenario, theirs)),
        Locale,
        Text,
        SourceOp.Array[0, 2],
        (choice, locale, text, extra) => Build(choice.push, choice.scenario, choice.theirs, locale, text, extra));

    private sealed class Pair : IAsyncDisposable
    {
        public required bool Push { get; init; }
        public required AroniaTestHost Source { get; init; }
        public required AroniaTestHost Target { get; init; }
        public required Guid Author { get; init; }
        public Guid Root { get; set; }
        public Guid Left { get; set; }
        public Guid Right { get; set; }
        public Guid Missing { get; set; }
        public int Runs { get; set; }
        public int ReviewerPages { get; set; }

        public async ValueTask DisposeAsync()
        {
            await Target.DisposeAsync();
            await Source.DisposeAsync();
        }
    }

    private Pair? _push;
    private Pair? _pull;

    private static async Task<Pair> StartPairAsync(bool push)
    {
        var source = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?> { ["Aronia:EnvironmentName"] = "prod" }, listen: !push);
        var configuration = new Dictionary<string, string?>
        {
            ["Aronia:Environment"] = "development",
        };
        if (push)
        {
            configuration["Aronia:Sync:PushFrom:0"] = "prod";
        }
        else
        {
            var token = (await source.ExecuteAsync(new CreateToken { Name = "Sync", Scopes = ["content:read"] })).Secret;
            configuration["Aronia:Sync:Sources:prod:Url"] = source.Address!.ToString();
            configuration["Aronia:Sync:Sources:prod:Token"] = token;
        }
        var target = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(), configuration: configuration);
        var author = await source.ExecuteAsync(new CreateEntry { Type = "author", Fields = new JsonObject { ["name"] = $"Property author {(push ? "push" : "pull")}" } });
        await source.ExecuteAsync(new OperationPublish { Entry = new EntryRef(author.Entry.Id) });
        var pair = new Pair
        {
            Push = push,
            Source = source,
            Target = target,
            Author = author.Entry.Id,
        };
        pair.Root = await CreateArticleAsync(pair, null, "home", "Home", nb: true);
        pair.Left = await CreateArticleAsync(pair, pair.Root, "left", "Left", nb: true);
        pair.Right = await CreateArticleAsync(pair, pair.Root, "right", "Right", nb: true);
        pair.Missing = await CreateArticleAsync(pair, pair.Root, "missing", "Missing", nb: false);
        await source.ExecuteAsync(new UnpublishEntry { Entry = new EntryRef(pair.Missing) });
        await SyncFinishAsync(pair);
        return pair;
    }

    private static async Task<Guid> CreateArticleAsync(Pair pair, Guid? parent, string slug, string heading, string? related = null, bool nb = true)
    {
        var fields = new JsonObject
        {
            ["slug"] = slug,
            ["heading"] = heading,
            ["summary"] = "Summary " + heading,
            ["publishedOn"] = "2027-03-01",
            ["author"] = pair.Author.ToString(),
        };
        if (related is not null)
        {
            fields["related"] = related;
        }
        var created = await pair.Source.ExecuteAsync(new CreateEntry
        {
            Type = "article",
            Site = "docs",
            Parent = parent is { } p ? new EntryRef(p) : null,
            Locale = "en",
            Fields = fields,
        });
        var id = created.Entry.Id;
        await pair.Source.ExecuteAsync(new OperationPublish { Entry = new EntryRef(id) });
        if (nb)
        {
            await pair.Source.ExecuteAsync(new AddLocale
            {
                Entry = new EntryRef(id),
                Locale = "nb",
                From = "en",
                Fields = new JsonObject
                {
                    ["slug"] = slug + "-nb",
                    ["heading"] = "Hei " + heading,
                    ["summary"] = "Norsk " + heading,
                },
            });
            await pair.Source.ExecuteAsync(new OperationPublish { Entry = new EntryRef(id) });
        }
        return id;
    }

    private static async Task<string?> CursorOfAsync(Pair pair) =>
        (await pair.Target.ExecuteAsync(new ListSyncSources { })).Items.FirstOrDefault()?.Cursor;

    private static async Task<SyncChanges> ChangesAsync(Pair pair)
    {
        await pair.Source.WaitForEventsAsync(Ct);
        var cursor = await CursorOfAsync(pair);
        return await pair.Source.ExecuteAsync(new GetSyncChanges { Since = cursor, Limit = 500 });
    }

    private static async Task SetCaughtUpAsync(Pair pair, bool caughtUp)
    {
        await using var db = await TestDb.OpenAsync(pair.Target.ConnectionString);
        await using var command = db.Command($"UPDATE aronia.sync_sources SET caught_up = {(caughtUp ? "true" : "false")}");
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static string SyncSummary(SyncResult result) =>
        $"{result.Step}|{result.More}|{result.Cursor}|" +
        string.Join(";", result.Applied.Select(a => $"{a.Index}:{a.Action}:{a.Entry}:{a.Outcome}")) + "|" +
        string.Join(";", result.Conflicts.Select(c => $"{c.Entry}:{c.Type}:{c.Reason}:{c.Detail}")) + "|" +
        string.Join(";", (result.MissingBlobs ?? []).Select(b => $"{b.Sha256}:{b.Asset}:{b.Name}"));

    private static async Task<string> SyncSourcesSnapshotAsync(Pair pair) =>
        string.Join(";", (await pair.Target.ExecuteAsync(new ListSyncSources { })).Items
            .Select(i => $"{i.Name}:{i.Direction}:{i.Cursor}:{i.PendingChangeset}:{i.CaughtUp}"));

    private static async Task<SyncResult> RunSyncAsync<T>(Pair pair, T operation) where T : IOperation<SyncResult>
    {
        var before = await SyncSourcesSnapshotAsync(pair);
        var dry = await pair.Target.ExecuteAsync(operation, dryRun: true);
        Assert.Equal(before, await SyncSourcesSnapshotAsync(pair));
        SyncResult real;
        try
        {
            real = await pair.Target.ExecuteAsync(operation);
        }
        catch (ProblemException ex) when (ex.Problem.Code == ProblemCode.NeedsConfirmation)
        {
            real = await pair.Target.ExecuteConfirmedAsync(operation);
        }
        Assert.Equal(SyncSummary(dry), SyncSummary(real));
        return real;
    }

    private static async Task<SyncResult> SyncStepAsync(Pair pair, bool theirs)
    {
        var changes = await ChangesAsync(pair);
        if (pair.Push)
        {
            return await RunSyncAsync(pair, new SyncPush { Changes = changes, Theirs = theirs });
        }
        await SetCaughtUpAsync(pair, false);
        return await RunSyncAsync(pair, new SyncPull { Source = "prod", Theirs = theirs });
    }

    private static async Task<List<SyncConflict>> SyncFinishAsync(Pair pair)
    {
        var conflicts = new List<SyncConflict>();
        var changes = await ChangesAsync(pair);
        if (pair.Push)
        {
            if (changes.Items.Count > 0)
            {
                var pushed = await RunSyncAsync(pair, new SyncPush { Changes = changes });
                conflicts.AddRange(pushed.Conflicts);
            }
            for (var attempt = 0; attempt < 5; attempt++)
            {
                var finished = await RunSyncAsync(pair, new SyncPush { Changes = changes with { Items = [], Since = changes.Next }, Finish = true });
                conflicts.AddRange(finished.Conflicts);
                if (finished.Conflicts.Count == 0)
                {
                    break;
                }
            }
            return conflicts;
        }
        if (changes.Items.Count > 0)
        {
            await SetCaughtUpAsync(pair, false);
            var pulled = await RunSyncAsync(pair, new SyncPull { Source = "prod" });
            conflicts.AddRange(pulled.Conflicts);
        }
        for (var attempt = 0; attempt < 5; attempt++)
        {
            await SetCaughtUpAsync(pair, true);
            var pulled = await RunSyncAsync(pair, new SyncPull { Source = "prod" });
            conflicts.AddRange(pulled.Conflicts);
            var pending = (await pair.Target.ExecuteAsync(new ListSyncSources { })).Items.FirstOrDefault()?.PendingChangeset;
            if (pending is null)
            {
                break;
            }
        }
        return conflicts;
    }

    private static async Task SourceOpAsync(Pair pair, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (ProblemException ex) when (ex.Problem.Code == ProblemCode.NeedsConfirmation)
        {
            // The source operation itself needs a confirm token; this suite checks sync, not its own source.
        }
        catch (ProblemException)
        {
            // A source operation the data model refuses leaves the source as it was.
        }
    }

    private static async Task<string> PendingViewAsync(Pair pair, Guid entry, Guid? pending)
    {
        try
        {
            var view = await pair.Target.ExecuteAsync(new GetEntry { Entry = new EntryRef(entry), Changeset = pending, Locale = "en" });
            return $"{view.Sys.Status}:{view.Sys.Revision}:{view.Fields.ToJsonString()}";
        }
        catch (ProblemException)
        {
            return "missing";
        }
    }

    private static async Task<bool> ReviewerWorkPresentAsync(Pair pair, ReviewerWork work)
    {
        var pending = (await pair.Target.ExecuteAsync(new ListSyncSources { })).Items.FirstOrDefault()?.PendingChangeset;
        try
        {
            var view = await pair.Target.ExecuteAsync(new GetEntry
            {
                Entry = new EntryRef(work.Entry),
                Changeset = pending,
                Locale = work.Locale ?? "en",
            });
            if (work.Field is null)
            {
                return true;
            }
            return view.Fields[work.Field] is JsonValue value && value.TryGetValue<string>(out var text) && text == work.Value;
        }
        catch (ProblemException)
        {
            return false;
        }
    }

    private static async Task RunCaseAsync(Pair pair, SyncCase program)
    {
        var run = ++pair.Runs;
        var ids = new Guid[EntryCount];
        var summaries = new string[EntryCount];
        var deleted = new bool[EntryCount];
        var underLeft = new bool[EntryCount];
        var hidden = new bool[EntryCount];
        var reviewerWork = new List<ReviewerWork>();
        var reviewedEntries = new HashSet<Guid>();
        var conflicted = new HashSet<Guid>();

        ids[0] = await CreateArticleAsync(pair, pair.Left, $"existing-{run}", $"Existing {run}");
        summaries[0] = $"Summary Existing {run}";
        await SyncFinishAsync(pair);
        ids[1] = await CreateArticleAsync(pair, ids[0], $"a-{run}", $"A {run}");
        summaries[1] = $"Summary A {run}";
        ids[2] = await CreateArticleAsync(pair, pair.Right, $"b-{run}", $"B {run}");
        summaries[2] = $"Summary B {run}";
        await pair.Source.ExecuteAsync(new UpdateEntry
        {
            Entry = new EntryRef(ids[1]),
            Locale = "en",
            Set = new JsonObject { ["related"] = ids[2].ToString() },
        });
        await pair.Source.ExecuteAsync(new OperationPublish { Entry = new EntryRef(ids[1]) });
        underLeft[0] = true;
        underLeft[1] = false;
        underLeft[2] = false;

        var step = 0;
        foreach (var command in program.Commands)
        {
            step++;
            var which = command switch
            {
                SourceEdit e => e.Which,
                SourceRevert r => r.Which,
                SourcePublish p => p.Which,
                SourcePublishLanguage p => p.Which,
                SourceUnpublishAll u => u.Which,
                SourceUnpublishLanguage u => u.Which,
                SourceDelete d => d.Which,
                SourceRestore r => r.Which,
                SourceMove m => m.Which,
                SourceMoveUnderNew m => m.Which,
                SourceVisibility v => v.Which,
                SourceEndTime e => e.Which,
                SourceReferMissing r => r.Which,
                ReviewerEdit e => e.Which,
                ReviewerPage p => p.Which,
                _ => -1,
            };
            switch (command)
            {
                case SourceEdit edit:
                    await SourceOpAsync(pair, async () =>
                    {
                        await pair.Source.ExecuteAsync(new UpdateEntry
                        {
                            Entry = new EntryRef(ids[edit.Which]),
                            Locale = edit.Locale,
                            Set = new JsonObject { ["summary"] = $"{edit.Text} {run}-{step}" },
                        });
                        await pair.Source.ExecuteAsync(new OperationPublish { Entry = new EntryRef(ids[edit.Which]) });
                    });
                    break;
                case SourceRevert revert:
                    await SourceOpAsync(pair, async () =>
                    {
                        await pair.Source.ExecuteAsync(new UpdateEntry
                        {
                            Entry = new EntryRef(ids[revert.Which]),
                            Locale = "en",
                            Set = new JsonObject { ["summary"] = summaries[revert.Which] },
                        });
                        await pair.Source.ExecuteAsync(new OperationPublish { Entry = new EntryRef(ids[revert.Which]) });
                    });
                    break;
                case SourcePublish publish:
                    await SourceOpAsync(pair, () => pair.Source.ExecuteAsync(new OperationPublish { Entry = new EntryRef(ids[publish.Which]) }));
                    break;
                case SourcePublishLanguage publish:
                    await SourceOpAsync(pair, () => pair.Source.ExecuteAsync(new OperationPublish { Entry = new EntryRef(ids[publish.Which]), Locales = [publish.Locale] }));
                    break;
                case SourceUnpublishAll unpublish:
                    await SourceOpAsync(pair, () => pair.Source.ExecuteAsync(new UnpublishEntry { Entry = new EntryRef(ids[unpublish.Which]) }));
                    break;
                case SourceUnpublishLanguage unpublish:
                    await SourceOpAsync(pair, () => pair.Source.ExecuteAsync(new UnpublishEntry { Entry = new EntryRef(ids[unpublish.Which]), Locales = [unpublish.Locale] }));
                    break;
                case SourceDelete delete:
                    await SourceOpAsync(pair, async () =>
                    {
                        await pair.Source.ExecuteAsync(new DeleteEntry { Entry = new EntryRef(ids[delete.Which]) });
                        deleted[delete.Which] = true;
                    });
                    break;
                case SourceRestore restore:
                    await SourceOpAsync(pair, async () =>
                    {
                        await pair.Source.ExecuteAsync(new RestoreEntry { Entry = new EntryRef(ids[restore.Which]) });
                        deleted[restore.Which] = false;
                    });
                    break;
                case SourceMove move:
                    await SourceOpAsync(pair, async () =>
                    {
                        underLeft[move.Which] = !underLeft[move.Which];
                        var parent = underLeft[move.Which] ? pair.Left : pair.Right;
                        await pair.Source.ExecuteConfirmedAsync(new MoveEntry { Entry = new EntryRef(ids[move.Which]), Parent = new EntryRef(parent) });
                    });
                    break;
                case SourceMoveUnderNew move:
                    await SourceOpAsync(pair, async () =>
                    {
                        var parent = await CreateArticleAsync(pair, pair.Root, $"new-{run}-{step}", $"New {run}-{step}");
                        underLeft[move.Which] = false;
                        await pair.Source.ExecuteConfirmedAsync(new MoveEntry { Entry = new EntryRef(ids[move.Which]), Parent = new EntryRef(parent) });
                    });
                    break;
                case SourceVisibility visibility:
                    await SourceOpAsync(pair, async () =>
                    {
                        hidden[visibility.Which] = !hidden[visibility.Which];
                        await pair.Source.ExecuteConfirmedAsync(new SetEntryVisibility
                        {
                            Entry = new EntryRef(ids[visibility.Which]),
                            Visibility = hidden[visibility.Which] ? ["members"] : ["public"],
                        });
                    });
                    break;
                case SourceEndTime end:
                    await SourceOpAsync(pair, () => pair.Source.ExecuteAsync(new OperationSetPublishUntil
                    {
                        Entry = new EntryRef(ids[end.Which]),
                        PublishUntil = end.Clear ? null : pair.Source.Clock.GetUtcNow().AddHours(2 + (run % 4)),
                        Locales = end.Locale is { } locale ? [locale] : null,
                    }));
                    break;
                case SourceReferMissing refer:
                    await SourceOpAsync(pair, async () =>
                    {
                        await pair.Source.ExecuteAsync(new UpdateEntry
                        {
                            Entry = new EntryRef(ids[refer.Which]),
                            Set = new JsonObject { ["related"] = pair.Missing.ToString() },
                        });
                        await pair.Source.ExecuteAsync(new OperationPublish { Entry = new EntryRef(ids[refer.Which]) });
                    });
                    break;
                case ReviewerEdit edit:
                {
                    var pending = (await pair.Target.ExecuteAsync(new ListSyncSources { })).Items.FirstOrDefault()?.PendingChangeset;
                    if (pending is null)
                    {
                        break;
                    }
                    var value = $"Reviewed {edit.Text} {run}-{step}";
                    try
                    {
                        await pair.Target.ExecuteAsync(new UpdateEntry
                        {
                            Entry = new EntryRef(ids[edit.Which]),
                            Changeset = pending.Value,
                            Locale = edit.Locale,
                            Set = new JsonObject { ["summary"] = value },
                        });
                        reviewerWork.RemoveAll(w => w.Entry == ids[edit.Which] && w.Locale == edit.Locale && w.Field == "summary");
                        reviewerWork.Add(new ReviewerWork(ids[edit.Which], edit.Locale, "summary", value));
                        reviewedEntries.Add(ids[edit.Which]);
                    }
                    catch (ProblemException)
                    {
                        // The entry isn't in this changeset yet; nothing was reviewed.
                    }
                    break;
                }
                case ReviewerPage page:
                {
                    var pending = (await pair.Target.ExecuteAsync(new ListSyncSources { })).Items.FirstOrDefault()?.PendingChangeset;
                    if (pending is null)
                    {
                        break;
                    }
                    var parent = page.Which < 0 ? pair.Root : ids[page.Which];
                    var parentNow = (await pair.Source.ExecuteAsync(new GetSyncChanges { Entries = parent.ToString() })).Items.Single();
                    if (!parentNow.Live || parentNow.Variants?.ContainsKey("en") != true)
                    {
                        parent = pair.Root;
                    }
                    try
                    {
                        var created = await pair.Target.ExecuteAsync(new CreateEntry
                        {
                            Type = "article",
                            Site = "docs",
                            Parent = new EntryRef(parent),
                            Changeset = pending.Value,
                            Locale = "en",
                            Fields = new JsonObject
                            {
                                ["slug"] = $"reviewed-{(pair.Push ? "push" : "pull")}-{run}-{++pair.ReviewerPages}",
                                ["heading"] = "Reviewed",
                                ["summary"] = "Reviewed summary",
                                ["publishedOn"] = "2027-03-01",
                                ["author"] = pair.Author.ToString(),
                            },
                        });
                        reviewerWork.Add(new ReviewerWork(created.Entry.Id, null, null, null));
                    }
                    catch (ProblemException)
                    {
                        // The parent isn't visible in the target's changeset; nothing was made.
                    }
                    break;
                }
                case SyncFinish:
                {
                    foreach (var conflict in await SyncFinishAsync(pair))
                    {
                        conflicted.Add(conflict.Entry);
                    }
                    break;
                }
                case SyncNow sync:
                {
                    var pendingBefore = (await pair.Target.ExecuteAsync(new ListSyncSources { })).Items.FirstOrDefault()?.PendingChangeset;
                    var beforeViews = new Dictionary<Guid, string>();
                    foreach (var entryId in ids)
                    {
                        beforeViews[entryId] = await PendingViewAsync(pair, entryId, pendingBefore);
                    }
                    var result = await SyncStepAsync(pair, sync.Theirs);
                    {
                        foreach (var conflict in result.Conflicts.Where(c => c.Reason != "invalid" && ids.Contains(c.Entry)))
                        {
                            Assert.True(await PendingViewAsync(pair, conflict.Entry, pendingBefore) == beforeViews[conflict.Entry],
                                $"conflict on {conflict.Entry} changed the changeset's entry ({program})");
                        }
                    }
                    foreach (var conflict in result.Conflicts)
                    {
                        conflicted.Add(conflict.Entry);
                    }
                    var kept = new List<ReviewerWork>();
                    foreach (var work in reviewerWork)
                    {
                        var present = await ReviewerWorkPresentAsync(pair, work);
                        if (!present && !sync.Theirs)
                        {
                            throw new PropertyFailure(
                                $"Reviewer work on {work.Entry} disappeared without --theirs ({program})");
                        }
                        if (present)
                        {
                            kept.Add(work);
                        }
                    }
                    reviewerWork = kept;
                    break;
                }
            }
        }

        // Resolve any changed-here conflict with --theirs so the pending changeset can publish cleanly.
        var theirsNeeded = conflicted.Where(id => true).ToList();
        if (theirsNeeded.Count > 0)
        {
            SyncResult cleanup;
            if (pair.Push)
            {
                var cursor = await CursorOfAsync(pair);
                var items = await pair.Source.ExecuteAsync(new GetSyncChanges { Entries = string.Join(',', theirsNeeded) });
                var current = await pair.Source.ExecuteAsync(new GetSyncChanges { Since = cursor, Limit = 1 });
                var cleanupChanges = current with { Since = cursor ?? "", Items = items.Items, Next = cursor ?? "" };
                cleanup = await RunSyncAsync(pair, new SyncPush { Changes = cleanupChanges, Theirs = true });
            }
            else
            {
                cleanup = await RunSyncAsync(pair, new SyncPull { Source = "prod", Theirs = true });
            }
            foreach (var conflict in cleanup.Conflicts)
            {
                conflicted.Add(conflict.Entry);
            }
            reviewerWork.Clear();
        }
        var finishConflicts = await SyncFinishAsync(pair);
        foreach (var conflict in finishConflicts)
        {
            conflicted.Add(conflict.Entry);
        }
        foreach (var work in reviewerWork)
        {
            if (!await ReviewerWorkPresentAsync(pair, work) && !finishConflicts.Any(c => c.Entry == work.Entry))
            {
                throw new PropertyFailure($"Reviewer work on {work.Entry} disappeared without --theirs or a finish conflict ({program})");
            }
        }

        for (var i = 0; i < EntryCount; i++)
        {
            if (conflicted.Contains(ids[i]) || reviewedEntries.Contains(ids[i]))
            {
                continue;
            }
            var sourceItem = (await pair.Source.ExecuteAsync(new GetSyncChanges { Entries = ids[i].ToString() })).Items.Single();
            var targetItem = (await pair.Target.ExecuteAsync(new GetSyncChanges { Entries = ids[i].ToString() })).Items.Single();
            var role = i == 0 ? "existing" : i == 1 ? "A" : "B";
            string Describe(SyncItem item) => $"{item} variants=[{string.Join("; ", (item.Variants ?? new Dictionary<string, JsonObject>()).Select(v => v.Key + ":" + v.Value.ToJsonString()))}]";
            Assert.True(sourceItem.Live == targetItem.Live,
                $"entry {role} {ids[i]} live differs: source {Describe(sourceItem)}, target {Describe(targetItem)} ({program})");
            if (sourceItem.Live)
            {
                Assert.True(SyncItems.Hash(sourceItem) == SyncItems.Hash(targetItem),
                    $"entry {role} {ids[i]} differs: source {Describe(sourceItem)}, target {Describe(targetItem)} ({program})");
            }
        }
    }

    [Fact]
    public async Task Sync_writes_open_changesets_and_keeps_reviewers_work()
    {
        _push = await StartPairAsync(push: true);
        _pull = await StartPairAsync(push: false);
        await Case.SampleAsync(
            async program => await RunCaseAsync(program.Push ? _push : _pull, program),
            seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
            iter: DraftsAndChangesetsProperties.Iterations,
            threads: 1,
            print: program => program.ToString());
    }

    public async ValueTask DisposeAsync()
    {
        if (_push is not null)
        {
            await _push.DisposeAsync();
        }
        if (_pull is not null)
        {
            await _pull.DisposeAsync();
        }
    }
}
