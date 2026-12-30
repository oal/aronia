using System.Text.Json.Nodes;
using CsCheck;
using Aronia.Content;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Sync;
using Aronia.TestModel;
using Aronia.Testing;
using OperationPublish = Aronia.Operations.Entries.PublishEntry;
using OperationSetPublishUntil = Aronia.Operations.Entries.SetPublishUntil;

namespace Aronia.PropertyTests;

/// <summary>
/// Short random programs of source operations (edits, publishes, unpublishes, deletes, restores, moves, visibility and
/// end times) with a sync into an open changeset between two batches, then the changeset's publish: the target's item
/// must equal the source's for pages both sides have and for pages new to the target. Set <c>ARONIA_PROPERTY_ITERATIONS</c>
/// for a longer run and <c>ARONIA_PROPERTY_SEED</c> to replay a failure.
/// </summary>
public sealed class SyncProperties : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private abstract record SyncCommand
    {
        public abstract override string ToString();
    }

    private sealed record Edit(int Which, string Locale, string Text) : SyncCommand
    {
        public override string ToString() => $"edit {Which} {Locale} {Text}";
    }

    private sealed record Publish(int Which) : SyncCommand
    {
        public override string ToString() => $"publish {Which}";
    }

    private sealed record UnpublishAll(int Which) : SyncCommand
    {
        public override string ToString() => $"unpublishAll {Which}";
    }

    private sealed record UnpublishLanguage(int Which, string Locale) : SyncCommand
    {
        public override string ToString() => $"unpublishLanguage {Which} {Locale}";
    }

    private sealed record Delete(int Which) : SyncCommand
    {
        public override string ToString() => $"delete {Which}";
    }

    private sealed record Restore(int Which) : SyncCommand
    {
        public override string ToString() => $"restore {Which}";
    }

    private sealed record Move(int Which) : SyncCommand
    {
        public override string ToString() => $"move {Which}";
    }

    private sealed record Visibility(int Which) : SyncCommand
    {
        public override string ToString() => $"visibility {Which}";
    }

    private sealed record EndTime(int Which, string? Locale, bool Clear) : SyncCommand
    {
        public override string ToString() => $"endTime {Which} {Locale ?? "entry"} {(Clear ? "clear" : "set")}";
    }

    private sealed record SyncNow : SyncCommand
    {
        public override string ToString() => "sync";
    }

    private static readonly string[] Locales = ["en", "nb"];
    private static readonly string[] Texts = ["Alpha", "Beta", "Gamma", "Delta"];

    private static readonly Gen<SyncCommand> Operation = Gen.Frequency(
        (4, Gen.Select(Gen.Int[0, 1], Gen.Int[0, Locales.Length - 1], Gen.Int[0, Texts.Length - 1],
            (which, locale, text) => (SyncCommand)new Edit(which, Locales[locale], Texts[text]))),
        (2, Gen.Int[0, 1].Select(which => (SyncCommand)new Publish(which))),
        (2, Gen.Int[0, 1].Select(which => (SyncCommand)new UnpublishAll(which))),
        (2, Gen.Select(Gen.Int[0, 1], Gen.Int[0, Locales.Length - 1], (which, locale) => (SyncCommand)new UnpublishLanguage(which, Locales[locale]))),
        (2, Gen.Int[0, 1].Select(which => (SyncCommand)new Delete(which))),
        (2, Gen.Int[0, 1].Select(which => (SyncCommand)new Restore(which))),
        (2, Gen.Int[0, 1].Select(which => (SyncCommand)new Move(which))),
        (2, Gen.Int[0, 1].Select(which => (SyncCommand)new Visibility(which))),
        (3, Gen.Select(Gen.Int[0, 1], Gen.Int[-1, Locales.Length - 1], Gen.Bool,
            (which, locale, clear) => (SyncCommand)new EndTime(which, locale < 0 ? null : Locales[locale], clear))));

    private static readonly Gen<SyncCommand[]> Program =
        Gen.Select(Operation.Array[1, 3], Operation.Array[1, 3],
            (first, second) => first.Concat([new SyncNow()]).Concat(second).ToArray());

    private AroniaTestHost _source = null!;
    private AroniaTestHost _target = null!;
    private Guid _author;
    private Guid _root;
    private Guid _left;
    private Guid _right;
    private int _run;
    private int _edits;

    private async Task StartAsync()
    {
        _source = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?> { ["Aronia:EnvironmentName"] = "prod" });
        _target = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?>
            {
                ["Aronia:Environment"] = "development",
                ["Aronia:Sync:PushFrom:0"] = "prod",
            });
        var author = await _source.ExecuteAsync(new CreateEntry { Type = "author", Fields = new JsonObject { ["name"] = "Property author" } });
        await _source.ExecuteAsync(new OperationPublish { Entry = new EntryRef(author.Entry.Id) });
        _author = author.Entry.Id;
        _root = await CreateArticleAsync(null, "root", "Root");
        _left = await CreateArticleAsync(_root, "left", "Left");
        _right = await CreateArticleAsync(_root, "right", "Right");
        await SyncFinishAsync();
    }

    private static JsonObject ArticleFields(string slug, string heading) => new()
    {
        ["slug"] = slug,
        ["heading"] = heading,
        ["summary"] = "Summary " + heading,
        ["publishedOn"] = "2027-03-01",
    };

    private async Task<Guid> CreateArticleAsync(Guid? parent, string slug, string heading)
    {
        var fields = ArticleFields(slug, heading);
        fields["author"] = _author.ToString();
        var created = await _source.ExecuteAsync(new CreateEntry
        {
            Type = "article",
            Site = "docs",
            Parent = parent is { } p ? new EntryRef(p) : null,
            Locale = "en",
            Fields = fields,
        });
        var id = created.Entry.Id;
        await _source.ExecuteAsync(new OperationPublish { Entry = new EntryRef(id) });
        await _source.ExecuteAsync(new AddLocale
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
        await _source.ExecuteAsync(new OperationPublish { Entry = new EntryRef(id) });
        return id;
    }

    private async Task<SyncChanges> ChangesSinceCursorAsync()
    {
        await _source.WaitForEventsAsync(Ct);
        var cursor = (await _target.ExecuteAsync(new ListSyncSources())).Items.FirstOrDefault()?.Cursor;
        return await _source.ExecuteAsync(new GetSyncChanges { Since = cursor, Limit = 500 });
    }

    private async Task SyncStepAsync()
    {
        var changes = await ChangesSinceCursorAsync();
        var result = await RunAsync(_target, new SyncPush { Changes = changes });
        Assert.Empty(result.Conflicts);
    }

    private async Task SyncFinishAsync()
    {
        var changes = await ChangesSinceCursorAsync();
        if (changes.Items.Count > 0)
        {
            var result = await RunAsync(_target, new SyncPush { Changes = changes });
            Assert.Empty(result.Conflicts);
        }
        await RunAsync(_target, new SyncPush { Changes = changes with { Items = [], Since = changes.Next }, Finish = true });
    }

    private async Task RunCommandAsync(SyncCommand command, Guid[] ids, bool[] deleted, bool[] underLeft, bool[] hidden)
    {
        var which = command switch
        {
            Edit e => e.Which,
            Publish p => p.Which,
            UnpublishAll u => u.Which,
            UnpublishLanguage u => u.Which,
            Delete d => d.Which,
            Restore r => r.Which,
            Move m => m.Which,
            Visibility v => v.Which,
            EndTime e => e.Which,
            _ => -1,
        };
        if (which >= 0 && deleted[which] && command is not (Restore or Delete))
        {
            return;
        }
        var id = which >= 0 ? ids[which] : Guid.Empty;
        try
        {
            switch (command)
            {
                case Edit edit:
                    await _source.ExecuteAsync(new UpdateEntry
                    {
                        Entry = new EntryRef(id),
                        Locale = edit.Locale,
                        Set = new JsonObject { ["summary"] = $"{edit.Text} {++_edits}" },
                    });
                    await _source.ExecuteAsync(new OperationPublish { Entry = new EntryRef(id) });
                    break;
                case Publish:
                    await _source.ExecuteAsync(new OperationPublish { Entry = new EntryRef(id) });
                    break;
                case UnpublishAll:
                    await _source.ExecuteAsync(new UnpublishEntry { Entry = new EntryRef(id) });
                    break;
                case UnpublishLanguage unpublish:
                    var current = (await _source.ExecuteAsync(new GetSyncChanges { Entries = id.ToString() })).Items.Single();
                    if (current.Live && current.Variants?.ContainsKey(unpublish.Locale) == true && current.Variants.Count > 1)
                    {
                        await _source.ExecuteAsync(new UnpublishEntry { Entry = new EntryRef(id), Locales = [unpublish.Locale] });
                    }
                    break;
                case Delete:
                    if (!deleted[which])
                    {
                        await _source.ExecuteAsync(new DeleteEntry { Entry = new EntryRef(id) });
                        deleted[which] = true;
                    }
                    break;
                case Restore:
                    if (deleted[which])
                    {
                        await _source.ExecuteAsync(new RestoreEntry { Entry = new EntryRef(id) });
                        deleted[which] = false;
                    }
                    break;
                case Move:
                    underLeft[which] = !underLeft[which];
                    await RunAsync(_source, new MoveEntry { Entry = new EntryRef(id), Parent = new EntryRef(underLeft[which] ? _left : _right) });
                    break;
                case Visibility:
                    hidden[which] = !hidden[which];
                    await RunAsync(_source, new SetEntryVisibility { Entry = new EntryRef(id), Visibility = hidden[which] ? ["members"] : ["public"] });
                    break;
                case EndTime end:
                    if (end.Locale is { } locale)
                    {
                        var sourceNow = (await _source.ExecuteAsync(new GetSyncChanges { Entries = id.ToString() })).Items.Single();
                        if (end.Clear ? sourceNow.VariantPublishUntil?.ContainsKey(locale) != true : sourceNow.Variants?.ContainsKey(locale) != true)
                        {
                            break;
                        }
                    }
                    await _source.ExecuteAsync(new OperationSetPublishUntil
                    {
                        Entry = new EntryRef(id),
                        PublishUntil = end.Clear ? null : _source.Clock.GetUtcNow().AddHours(2 + (_run % 5)),
                        Locales = end.Locale is { } localeName ? [localeName] : null,
                    });
                    break;
                case SyncNow:
                    await SyncStepAsync();
                    break;
            }
        }
        catch (ProblemException)
        {
            // An operation the source refuses (a move that would break a rule, a time on a page with no
            // published part) leaves the source as it was; sync is what this suite checks.
        }
    }

    private static async Task<T> RunAsync<T>(AroniaTestHost host, IOperation<T> operation)
    {
        try
        {
            return await host.ExecuteAsync(operation);
        }
        catch (ProblemException ex) when (ex.Problem.Code == ProblemCode.NeedsConfirmation)
        {
            return await host.ExecuteConfirmedAsync(operation);
        }
    }

    private async Task RunAsync(IReadOnlyList<SyncCommand> program)
    {
        var run = ++_run;
        var existing = await CreateArticleAsync(_left, $"existing-{run}", $"Existing {run}");
        await SyncFinishAsync();
        var added = await CreateArticleAsync(_right, $"new-{run}", $"New {run}");
        var ids = new[] { existing, added };
        var deleted = new bool[2];
        var underLeft = new[] { true, false };
        var hidden = new bool[2];
        foreach (var command in program)
        {
            await RunCommandAsync(command, ids, deleted, underLeft, hidden);
        }
        await SyncStepAsync();
        await SyncFinishAsync();
        foreach (var id in ids)
        {
            var sourceItem = (await _source.ExecuteAsync(new GetSyncChanges { Entries = id.ToString() })).Items.Single();
            var targetItem = (await _target.ExecuteAsync(new GetSyncChanges { Entries = id.ToString() })).Items.Single();
            Assert.True(sourceItem.Live == targetItem.Live,
                $"entry {id} live differs: source {sourceItem.Live}, target {targetItem.Live} (program: {string.Join("; ", program)}; source {sourceItem}; target {targetItem})");
            if (sourceItem.Live)
            {
                string Desc(SyncItem item) => $"{item} variants=[{string.Join("; ", (item.Variants ?? new Dictionary<string, JsonObject>()).Select(v => v.Key + ":" + v.Value.ToJsonString()))}]";
                Assert.True(SyncItems.Hash(sourceItem) == SyncItems.Hash(targetItem),
                    $"entry {id} differs: source {SyncItems.Hash(sourceItem)}, target {SyncItems.Hash(targetItem)} (program: {string.Join("; ", program)}; source {Desc(sourceItem)}; target {Desc(targetItem)})");
            }
        }
    }

    [Fact]
    public async Task Sync_writes_an_open_changeset_from_the_source_state_again()
    {
        await StartAsync();
        await Program.SampleAsync(
            async program => await RunAsync(program),
            seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
            iter: DraftsAndChangesetsProperties.Iterations,
            threads: 1,
            print: program => string.Join("\n", program));
    }


    public async ValueTask DisposeAsync()
    {
        if (_target is not null)
        {
            await _target.DisposeAsync();
        }
        if (_source is not null)
        {
            await _source.DisposeAsync();
        }
    }
}
