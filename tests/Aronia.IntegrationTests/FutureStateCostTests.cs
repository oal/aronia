using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Storage;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// What a publish asks of the entries it changes itself, for each of them (<see cref="FutureState"/>): worked out once for the state (#346, #370), and
/// the same as going through every one of them each time, whatever is laid over a state or a copy of it later.
/// </summary>
public sealed class FutureStateCostTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task InContextAsync(AroniaTestHost host, Func<OperationContext, Task> work)
    {
        var input = new PublishChangeset { Changeset = Guid.NewGuid() };
        return host.Services.GetRequiredService<OperationExecutor>().RunInTransactionAsync(
            host.Services.GetRequiredService<OperationCatalog>().Get(input.GetType()), host.Actor, input, async (ctx, _) => await work(ctx), Ct);
    }

    /// <summary>Counts how often an entry's variants are looked at: every walk of its published values does.</summary>
    private sealed class CountedVariants(IReadOnlyDictionary<string, PartState> inner, Action read) : IReadOnlyDictionary<string, PartState>
    {
        private IReadOnlyDictionary<string, PartState> Read()
        {
            read();
            return inner;
        }

        public PartState this[string key] => Read()[key];

        public IEnumerable<string> Keys => Read().Keys;

        public IEnumerable<PartState> Values => Read().Values;

        public int Count => inner.Count;

        public bool ContainsKey(string key) => Read().ContainsKey(key);

        public bool TryGetValue(string key, [MaybeNullWhen(false)] out PartState value) => Read().TryGetValue(key, out value);

        public IEnumerator<KeyValuePair<string, PartState>> GetEnumerator() => Read().GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>
    /// Validating a publish looks at each entry it changes as often, however many it changes (an author's name is <c>[Unique]</c>). The deletes
    /// are of every other one: nothing asks for a deleted entry's values.
    /// </summary>
    [Theory]
    [InlineData("narrow")]
    [InlineData("unpublish")]
    [InlineData("delete")]
    public async Task Validating_a_publish_goes_through_each_entry_as_often_however_many_it_changes(string change)
    {
        await using var host = await Hosts.StartAsync();
        var authors = new List<Guid>();
        for (var i = 0; i < 40; i++)
        {
            authors.Add(Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.Author($"Author {i}", "Bio"))));
        }
        await InContextAsync(host, async ctx =>
        {
            var inputs = await ctx.Content.GetEntryInputsAsync(authors, Ct);
            async Task<int> ReadsAsync(int size)
            {
                var plans = authors.Take(size).Select(id => EntryLoader.Load(ctx, inputs[id], null)).Select((before, i) => change switch
                {
                    "narrow" => new EntryPlan(before) { Visibility = "members" },
                    "delete" when i % 2 == 0 => new EntryPlan(before),
                    _ => new EntryPlan(before)
                    {
                        Unpublish = [.. before.AllParts.Where(p => p.Published is not null)],
                        Lifecycle = change == "delete" ? "deleted" : null,
                    },
                }).ToList();
                var outcomes = Publisher.Prepare(ctx, plans, null);
                var reads = 0;
                foreach (var outcome in outcomes)
                {
                    outcome.After = outcome.After with { Variants = new CountedVariants(outcome.After.Variants, () => reads++) };
                }
                await Publisher.ValidateAsync(ctx, new FutureState(ctx), outcomes, null, Ct);
                return reads;
            }

            var few = await ReadsAsync(10);
            Assert.True(few > 0);
            Assert.Equal(few * 4, await ReadsAsync(40));
        });
    }

    /// <summary>
    /// Random after-states (other references, taken down, deleted, only in a changeset) laid over states and copies of them, with questions in
    /// between: what requires an entry is what a walk of every overlaid entry finds, in its order.
    /// </summary>
    [Fact]
    public async Task What_requires_an_entry_follows_every_change_laid_over_a_state()
    {
        EditedModel.Use(m =>
        {
            var by = EditedModel.Field(m, "article", "related").DeepClone().AsObject();
            by["key"] = "by";
            by["targets"] = new JsonArray("note");
            by["required"] = true;
            by["nullable"] = false;
            SchemaPlanTests.Type(m, "hero")["fields"]!.AsArray().Add(by);
        });
        await using var host = await EditedModel.StartAsync();
        var notes = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            // Each requires the ones before it, in both of its parts, so there are stored references as well.
            notes.Add(Guid.Parse(await Entries.CreateAndPublishAsync(host, new JsonObject
            {
                ["type"] = "note", ["locale"] = "en",
                ["fields"] = new JsonObject { ["heading"] = $"Note {i}", ["sections"] = Heroes(notes), ["blocks"] = Heroes(notes.Take(2)) },
            })));
        }
        await InContextAsync(host, async ctx =>
        {
            var inputs = await ctx.Content.GetEntryInputsAsync(notes, Ct);
            var loaded = notes.Select(id => EntryLoader.Load(ctx, inputs[id], null)).ToList();
            var found = 0;
            for (var seed = 0; seed < 60; seed++)
            {
                var random = new Random(seed);
                var states = new List<FutureState> { new(ctx) };
                for (var step = 0; step < 12; step++)
                {
                    var state = states[random.Next(states.Count)];
                    if (random.Next(3) == 0)
                    {
                        states.Add(state = state.Clone());
                    }
                    for (var i = random.Next(4); i > 0; i--)
                    {
                        state.Apply(Changed(loaded[random.Next(loaded.Count)], random));
                    }
                    var asked = states[random.Next(states.Count)];
                    Guid[] ids = random.Next(3) == 0 ? [.. notes.Where(_ => random.Next(2) == 0)] : [notes[random.Next(notes.Count)]];
                    var rows = await asked.RequiredReferrersAsync(ids, Ct);
                    Assert.Equal(await WalkedAsync(ctx, asked, ids), rows);
                    found += rows.Count(r => asked.Contains(r.FromEntryId));
                }
            }
            Assert.True(found > 100, $"Only {found} references from changed entries were asked about.");
        });

        LoadedEntry Changed(LoadedEntry entry, Random random)
        {
            IEnumerable<Guid> Some() => Enumerable.Range(0, random.Next(4)).Select(_ => notes[random.Next(notes.Count)]);
            PartState With(PartState part, string field)
            {
                var data = (JsonObject)part.Published!.Data.DeepClone();
                data[field] = Heroes(Some());
                return part with { Published = part.Published with { Id = Guid.NewGuid(), Data = data } };
            }
            return random.Next(8) switch
            {
                0 => entry with { Entry = entry.Entry with { Visibility = "members" } },
                1 => entry.WithPart(entry.Invariant with { Published = null }).WithPart(entry.Variant("en")! with { Published = null }),
                2 => entry with { Entry = entry.Entry with { Lifecycle = "deleted" } },
                3 => entry with { Entry = entry.Entry with { CreatedIn = Guid.NewGuid() } },
                4 => entry.WithPart(entry.Variant("en")! with { Published = null }),
                _ => entry.WithPart(With(entry.Invariant, "sections")).WithPart(With(entry.Variant("en")!, "blocks")),
            };
        }
    }

    /// <summary>
    /// Who has a value a <c>[Unique]</c> field may be given is what a walk of every overlaid entry finds, and then of the stored ones: values swapped
    /// and left behind in one publish, numbers written differently, and entries taken down among them.
    /// </summary>
    [Fact]
    public async Task Who_has_a_value_follows_every_change_laid_over_a_state()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var pages = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            pages.Add(Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.LandingPage($"p-{i}", $"Øy {i % 4}", site: "main", parent: root,
                extra: new JsonObject { ["readingMinutes"] = i % 4 }))));
        }
        await InContextAsync(host, async ctx =>
        {
            var inputs = await ctx.Content.GetEntryInputsAsync(pages, Ct);
            var loaded = pages.Select(id => EntryLoader.Load(ctx, inputs[id], null)).ToList();
            var locale = Publishing.LiveKeys(ctx.Schema, loaded[0])[0].Locale;
            var (overlaid, stored) = (0, 0);
            for (var seed = 0; seed < 40; seed++)
            {
                var random = new Random(seed);
                var states = new List<FutureState> { new(ctx) };
                for (var step = 0; step < 12; step++)
                {
                    var state = states[random.Next(states.Count)];
                    if (random.Next(3) == 0)
                    {
                        states.Add(state = state.Clone());
                    }
                    for (var i = random.Next(3); i > 0; i--)
                    {
                        var entry = loaded[random.Next(loaded.Count)];
                        var part = entry.AllParts.Single(p => p.Published?.Data.ContainsKey("heading") == true);
                        var data = (JsonObject)part.Published!.Data.DeepClone();
                        (data["heading"], data["readingMinutes"]) = (Heading(random), Minutes(random));
                        state.Apply(random.Next(4) == 0
                            ? entry with { Entry = entry.Entry with { Lifecycle = "deleted" } }
                            : entry.WithPart(part with { Published = part.Published with { Data = data } }));
                    }
                    var asked = states[random.Next(states.Count)];
                    if (asked.Entries.Count == 0)
                    {
                        continue;
                    }
                    // Whoever asks is laid over the state itself.
                    var except = asked.Entries.Keys.Order().ElementAt(random.Next(asked.Entries.Count));
                    var (field, value) = random.Next(2) == 0 ? ("heading", Heading(random)) : ("readingMinutes", Minutes(random));
                    var walked = asked.Entries.OrderBy(e => e.Key).Where(e => e.Key != except && asked.LiveKeys(e.Value).Any(k => k.Locale == locale) &&
                        JsonNode.DeepEquals(e.Value.Type.Upgrade(Publishing.PublishedValues(e.Value, locale))[field], value)).Select(e => (Guid?)e.Key).FirstOrDefault();
                    var expected = walked ?? (await ctx.Content.FindLiveDuplicatesAsync("landingPage", "main", locale, field, [value.ToJsonString()], [.. asked.Entries.Keys], Ct))[0];
                    Assert.Equal(expected, await asked.FindDuplicateAsync("landingPage", "main", locale, field, value, except, Ct));
                    overlaid += walked is null ? 0 : 1;
                    stored += walked is null && expected is not null ? 1 : 0;
                }
            }
            Assert.True(overlaid > 50 && stored > 20, $"Only {overlaid} found among changed entries and {stored} among stored ones.");
        });

        // As stored text and as a CLR value.
        static JsonNode Heading(Random random) => random.Next(2) == 0 ? JsonNode.Parse($"\"\\u00d8y {random.Next(5)}\"")! : JsonValue.Create($"Øy {random.Next(5)}");

        static JsonNode Minutes(Random random) => random.Next(3) switch
        {
            0 => JsonNode.Parse($"{random.Next(5)}.0")!,
            1 => JsonNode.Parse($"{random.Next(5)}")!,
            _ => JsonValue.Create(random.Next(5)),
        };
    }

    /// <summary>A site's singleton is found once it is laid over a state that was asked before, and only there; the first by id of several.</summary>
    [Fact]
    public async Task A_singleton_follows_every_change_laid_over_a_state()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var settings = Guid.Parse(await Routes.SettingsAsync(host, root));
        await InContextAsync(host, async ctx =>
        {
            var loaded = EntryLoader.Load(ctx, (await ctx.Content.GetEntryInputsAsync([settings], Ct))[settings], null);
            LoadedEntry Of(Guid id) => loaded with { Entry = loaded.Entry with { Id = id, SiteId = "docs" } };
            var (first, second) = (Guid.Parse("00000000-0000-0000-0000-000000000001"), Guid.Parse("00000000-0000-0000-0000-000000000002"));
            var state = new FutureState(ctx);
            Assert.Equal(settings, await state.SingletonAsync("settings", "main", Ct));
            Assert.Null(await state.SingletonAsync("settings", "docs", Ct));
            state.Apply(Of(second));
            var copy = state.Clone();
            Assert.Equal(second, await state.SingletonAsync("settings", "docs", Ct));
            state.Apply(Of(first));
            Assert.Equal(first, await state.SingletonAsync("settings", "docs", Ct));
            Assert.Equal(second, await copy.SingletonAsync("settings", "docs", Ct));
            Assert.Equal(settings, await state.SingletonAsync("settings", "main", Ct));
        });
    }

    /// <summary>Passes on every call to the storage a transaction uses, and counts those to a site's manual redirects.</summary>
    private class CountedStorage : DispatchProxy
    {
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Session>k__BackingField")]
        private static extern ref IStorageSession SessionOf(OperationContext ctx);

        private object _inner = null!;
        private CountedStorage _counts = null!;
        private IContentStore? _content;

        public int RedirectReads { get; private set; }

        /// <summary>Every call to the content store, by its name.</summary>
        public List<string> Calls { get; } = [];

        public int Count(string method) => Calls.Count(call => call == method);

        public static CountedStorage Of(OperationContext ctx)
        {
            ref var session = ref SessionOf(ctx);
            var content = Create<IContentStore, CountedStorage>();
            var counts = (CountedStorage)(object)content;
            (counts._inner, counts._counts) = (session.Content, counts);
            var counted = Create<IStorageSession, CountedStorage>();
            (((CountedStorage)(object)counted)._inner, ((CountedStorage)(object)counted)._counts, ((CountedStorage)(object)counted)._content) = (session, counts, content);
            session = counted;
            return counts;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (_content is not null && targetMethod!.Name == "get_Content")
            {
                return _content;
            }
            _counts.Calls.Add(targetMethod!.Name);
            _counts.RedirectReads += targetMethod!.Name == nameof(IContentStore.GetManualRedirectsAsync) ? 1 : 0;
            return targetMethod.Invoke(_inner, BindingFlags.DoNotWrapExceptions, null, args, null);
        }
    }

    /// <summary>
    /// What a confirm token binds to about where pages are placed is worked out from what validation read: nothing is read for each page, whether
    /// they go live, each under a parent of its own, or are taken down.
    /// </summary>
    [Fact]
    public async Task Observing_where_pages_are_placed_reads_nothing_per_page()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var pages = new List<Guid>();
        for (var i = 0; i < PlacedPages; i++)
        {
            var parent = await Routes.PageAsync(host, $"section-{i}", root);
            pages.Add(Guid.Parse(await Routes.PageAsync(host, "page", parent)));
        }
        foreach (var delete in new[] { false, true })
        {
            foreach (var size in new[] { 1, PlacedPages })
            {
                await InContextAsync(host, async ctx =>
                {
                    var inputs = await ctx.Content.GetEntryInputsAsync(pages, Ct);
                    var plans = pages.Take(size).Select(id => EntryLoader.Load(ctx, inputs[id], null))
                        .Select(before => delete ? new EntryPlan(before) { Unpublish = [before.Invariant], Lifecycle = "deleted" } : new EntryPlan(before) { Publish = [before.Invariant] });
                    var outcomes = Publisher.Prepare(ctx, [.. plans], null);
                    var counts = CountedStorage.Of(ctx);
                    var state = new FutureState(ctx);
                    await Publisher.ValidateAsync(ctx, state, outcomes, null, Ct);
                    counts.Calls.Clear();
                    var before = ctx.StateHash;
                    await Publisher.ObservePlacesAsync(ctx, state, outcomes, Ct);
                    Assert.NotEqual(before, ctx.StateHash);
                    Assert.Empty(counts.Calls);
                });
            }
        }
    }

    private const int PlacedPages = 12;

    private static JsonObject Redirect(string from, string to, string site = "main", string? locale = null) => new()
    {
        ["type"] = "redirect", ["site"] = site,
        ["fields"] = new JsonObject { ["from"] = from, ["fromLocale"] = locale, ["to"] = new JsonObject { ["kind"] = "external", ["href"] = to } },
    };

    /// <summary>
    /// Validating a publish reads a site's stored redirects once, however many redirects it changes, one leading to another, and however many
    /// changes are laid over it afterwards, as scheduled changesets are (#370).
    /// </summary>
    [Fact]
    public async Task Validating_a_publish_of_redirects_reads_the_sites_redirects_once()
    {
        await using var host = await Hosts.StartAsync();
        var redirects = new List<Guid>();
        for (var i = 0; i < 12; i++)
        {
            redirects.Add(Guid.Parse(await Entries.CreateAndPublishAsync(host, Redirect($"/r-{i}", $"/r-{i + 1}"))));
        }
        foreach (var size in new[] { 1, 12 })
        {
            await InContextAsync(host, async ctx =>
            {
                var inputs = await ctx.Content.GetEntryInputsAsync(redirects, Ct);
                var counts = CountedStorage.Of(ctx);
                var state = new FutureState(ctx);
                for (var i = 0; i < 3; i++)
                {
                    state = state.Clone();
                    var plans = redirects.Take(size).Select(id => EntryLoader.Load(ctx, inputs[id], null)).Select(before => new EntryPlan(before) { Publish = [before.Invariant] });
                    var outcomes = Publisher.Prepare(ctx, [.. plans], null);
                    await Publisher.ValidateAsync(ctx, state, outcomes, null, Ct);
                    Assert.All(outcomes, o => Assert.Single(o.Redirects));
                }
                Assert.Equal(1, counts.RedirectReads);
            });
        }
    }

    /// <summary>
    /// The redirect from a path is the stored one unless its entry is laid over the state, and then the one planned there: paths swapped, left,
    /// taken by another and taken down, in two locales and with a prefix, in states and copies of them.
    /// </summary>
    [Fact]
    public async Task The_redirect_from_a_path_follows_every_change_laid_over_a_state()
    {
        await using var host = await Hosts.StartWithHostsAsync();
        var places = (from locale in new[] { "en", "nb" } from path in new[] { "/a", "/b", "/c" } from prefix in new[] { false, true } select (Locale: locale, Path: path, Prefix: prefix)).ToList();
        var redirects = new List<Guid>();
        foreach (var (locale, path, prefix) in places.Take(8))
        {
            redirects.Add(Guid.Parse(await Entries.CreateAndPublishAsync(host, Redirect(prefix ? path + "/*" : path, "https://example.com", "hosts", locale))));
        }
        await InContextAsync(host, async ctx =>
        {
            var inputs = await ctx.Content.GetEntryInputsAsync(redirects, Ct);
            var loaded = redirects.Select(id => EntryLoader.Load(ctx, inputs[id], null)).ToList();
            var (planned, stored, none) = (0, 0, 0);
            for (var seed = 0; seed < 60; seed++)
            {
                var random = new Random(seed);
                // What each state should hold: where the redirects laid over it are from (null for nowhere).
                var states = new List<(FutureState State, Dictionary<Guid, int?> Laid)> { (new(ctx), []) };
                for (var step = 0; step < 15; step++)
                {
                    var (state, laid) = states[random.Next(states.Count)];
                    if (random.Next(3) == 0)
                    {
                        states.Add((state, laid) = (state.Clone(), new(laid)));
                    }
                    // A publish: every entry laid over first, then each redirect planned where there is none.
                    var changed = Enumerable.Range(0, random.Next(4)).Select(_ => random.Next(redirects.Count)).Distinct().ToList();
                    foreach (var i in changed)
                    {
                        state.Apply(loaded[i]);
                        laid[redirects[i]] = null;
                    }
                    foreach (var i in changed.Where(_ => random.Next(4) != 0))
                    {
                        var place = random.Next(places.Count);
                        if (Expected(laid, place, Guid.Empty) is null)
                        {
                            state.SetRedirects(redirects[i], [new RouteRow("hosts", places[place].Locale, places[place].Path, redirects[i],
                                places[place].Prefix ? RouteRow.PrefixRedirect : RouteRow.Redirect, ctx.Now) { SourceEntryId = redirects[i] }]);
                            laid[redirects[i]] = place;
                        }
                    }
                    var asked = states[random.Next(states.Count)];
                    var except = redirects[random.Next(redirects.Count)];
                    for (var place = 0; place < places.Count; place++)
                    {
                        var (locale, path, prefix) = places[place];
                        // Whoever asks is laid over the state itself.
                        var asking = asked.Laid.ContainsKey(except) ? except : Guid.Empty;
                        var expected = Expected(asked.Laid, place, asking);
                        Assert.Equal(expected, (await asked.State.ManualRedirectAsync("hosts", locale, path, prefix, asking, Ct))?.SourceEntryId);
                        Assert.Null(await asked.State.ManualRedirectAsync("main", locale, path, prefix, asking, Ct));
                        _ = expected is not { } id ? none++ : asked.Laid.ContainsKey(id) ? planned++ : stored++;
                    }
                }
            }
            Assert.True(planned > 500 && stored > 500 && none > 500, $"Only {planned} planned, {stored} stored and {none} missing.");
        });

        Guid? Expected(Dictionary<Guid, int?> laid, int place, Guid except) =>
            place < redirects.Count && !laid.ContainsKey(redirects[place]) ? redirects[place]
                : laid.Where(l => l.Key != except && l.Value == place).Select(l => (Guid?)l.Key).SingleOrDefault();
    }

    private static JsonArray Heroes(IEnumerable<Guid> by) => new([.. by.Select((id, i) => (JsonNode)new JsonObject
    {
        ["type"] = "hero", ["key"] = $"k{i}", ["fields"] = new JsonObject { ["headline"] = "By", ["by"] = id.ToString() },
    })]);

    /// <summary>The answer by its definition: stored references, then every overlaid entry's, for each entry asked about.</summary>
    private static async Task<List<ReferenceRow>> WalkedAsync(OperationContext ctx, FutureState state, Guid[] ids)
    {
        var rows = new List<ReferenceRow>();
        foreach (var target in ids)
        {
            var stored = await RequiredReferences.AsNowAsync(ctx, await ctx.Content.GetPublishedReferencesToAsync([target], Ct), Ct);
            rows.AddRange(stored.Where(r => r.Required && r.FromEntryId != target && !state.Contains(r.FromEntryId)));
            foreach (var (id, after) in state.Entries.Where(e => e.Key != target && e.Value.Entry is { Lifecycle: "active", CreatedIn: null }))
            {
                foreach (var part in after.AllParts.Where(p => p.Published is not null))
                {
                    rows.AddRange(ValueWalker.References(ctx.Schema, part.Schema, part.Schema.Upgrade(part.Published!.Data))
                        .Where(r => r.Required && r.Target == target)
                        .Select(r => new ReferenceRow(id, part.Locale, part.Published.Id, null, false, true, r.Path, target, EntryWrites.Kind(r.Kind), true) { Latest = true }));
                }
            }
        }
        return rows;
    }
    /// <summary>
    /// Children are indexed by parent once per state and dropped by Apply, so DescendantsAsync doesn't walk every
    /// overlaid entry for each page; subtrees and routed children are read in bulk, not once per page.
    /// </summary>
    [Fact]
    public async Task Descendants_and_routed_children_read_once_and_the_child_index_follows_Apply()
    {
        await using var host = await Hosts.StartAsync();
        var root = Guid.Parse(await Routes.PageAsync(host, "home"));
        var pages = new List<Guid>();
        for (var i = 0; i < 12; i++)
        {
            pages.Add(Guid.Parse(await Routes.PageAsync(host, $"p{i}", root.ToString())));
        }
        var child = pages[0];
        await InContextAsync(host, async ctx =>
        {
            var inputs = await ctx.Content.GetEntryInputsAsync([root, .. pages], Ct);
            var loaded = new[] { root }.Concat(pages).ToDictionary(id => id, id => EntryLoader.Load(ctx, inputs[id], null));
            var state = new FutureState(ctx);
            var future = ctx.Now.AddDays(30);
            var plans = loaded.Values.Select(e => new EntryPlan(e) { PublishUntilChanges = new Dictionary<string, DateTimeOffset?> { [""] = future } }).ToList();
            var outcomes = Publisher.Prepare(ctx, plans, null);
            foreach (var outcome in outcomes)
            {
                state.Apply(outcome.After);
            }
            // Bulk subtrees of every page: one statement, then the calls read nothing more.
            var counts = CountedStorage.Of(ctx);
            await state.SubtreesAsync(pages, Ct);
            Assert.Equal(1, counts.Count(nameof(IContentStore.GetSubtreesAsync)));
            await state.SubtreesAsync(pages, Ct);
            Assert.Equal(1, counts.Count(nameof(IContentStore.GetSubtreesAsync)));

            // Routed children of many pages in one language and site: one statement.
            var keys = pages.Select(p => (p, "main", "en")).ToList();
            await state.PrefetchRoutedChildrenAsync(keys, Ct);
            Assert.Equal(1, counts.Count(nameof(IContentStore.GetRoutedChildrenAsync)));
            await state.PrefetchRoutedChildrenAsync(keys, Ct);
            Assert.Equal(1, counts.Count(nameof(IContentStore.GetRoutedChildrenAsync)));

            // Descendants: repeated questions don't scan the overlaid entries or read storage again.
            var before = counts.Calls.Count;
            Assert.Empty(await state.DescendantsAsync(child, Ct));
            Assert.Equal(before, counts.Calls.Count);

            // Moving a page under another drops the index: the next question rebuilds it and follows the move.
            Assert.DoesNotContain(child, await state.DescendantsAsync(pages[1], Ct));
            var moved = loaded[child] with { Placement = loaded[child].Placement! with { ParentId = pages[1] }, Moved = true };
            state.Apply(moved);
            Assert.Contains(child, await state.DescendantsAsync(pages[1], Ct));
        });
    }

}
