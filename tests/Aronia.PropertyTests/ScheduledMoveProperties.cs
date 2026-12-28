using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using CsCheck;
using Aronia.Operations.Changesets;
using Aronia.Schema;
using Aronia.TestModel;
using Aronia.Testing;
using Aronia.TestStorage;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations;

namespace Aronia.PropertyTests;

/// <summary>One thing a changeset does to where pages are.</summary>
public abstract record MoveChange;

/// <summary>Gives a page, a category, a product or the story another slug.</summary>
public sealed record ReSlug(int Entry, int Slug) : MoveChange;

/// <summary>
/// Puts a section or a page below one under another page, or back to the home page (never below one that can come below it, so no program
/// makes a loop).
/// </summary>
public sealed record MoveBelow(int Page, int Parent) : MoveChange;

/// <summary>Changes a page, a category, a product or the story without moving anything.</summary>
public sealed record Edit(int Entry) : MoveChange;

/// <summary>Takes a product, the story or a page with nothing below it down for good.</summary>
public sealed record TakeForGood(int Entry) : MoveChange;

/// <summary>A new manual redirect, from where a page will be after everything scheduled, or from a path of its own; or from everything below that. A gone one answers 410 with no target.</summary>
public sealed record RedirectFrom(int Page, int[]? Path, bool Below = false, bool Gone = false) : MoveChange;

/// <summary>Takes a published redirect down for good.</summary>
public sealed record TakeRedirect(int Redirect) : MoveChange;

/// <summary>Puts a product below another category.</summary>
public sealed record MoveProduct(int Product, int Category) : MoveChange;

/// <summary>A new product, below a category that can have had none.</summary>
public sealed record AddProduct(int Category, int Slug) : MoveChange;

/// <summary>Mounts the story at another page.</summary>
public sealed record MoveMount(int Page) : MoveChange;

/// <summary>A new page, below another.</summary>
public sealed record AddBelow(int Parent, int Slug) : MoveChange;

/// <summary>
/// A step of a program: a changeset published now or scheduled, one taken off the schedule, given another time or published before its time, or
/// an hour that passes.
/// </summary>
public abstract record ScheduleStep;

public sealed record PublishNow(MoveChange[] Changes) : ScheduleStep;

public sealed record ScheduleAt(MoveChange[] Changes, int Minutes) : ScheduleStep;

public sealed record TakeOff(int Scheduled) : ScheduleStep;

public sealed record AnotherTime(int Scheduled, int Minutes) : ScheduleStep;

public sealed record PublishEarly(int Scheduled) : ScheduleStep;

public sealed record HourPasses : ScheduleStep;

/// <summary>
/// Scheduled changesets that move sections, category prefixes and a mount, and publish pages, over a small pool of paths (#327): a
/// publish, a schedule or an unschedule is refused exactly when two pages would have one URL after it or after a changeset that comes
/// due later, or a manual redirect would be from a page's, whatever moved them there; and so nothing scheduled fails when it is due, and
/// every page is where the model has it.
/// </summary>
/// <remarks>
/// A field is changed by one scheduled changeset at a time, as a second one would be a conflict of its own; a page can be moved by several.
/// Two categories start with two products and a third without one; a category has a prefix only while it has a product (#398). A redirect is refused only by the changeset that publishes it (#344): a page
/// can come to a path that is redirected already, and be below one that a redirect takes everything below.
/// </remarks>
public sealed class ScheduledMoveProperties
{
    private static readonly string[] Slugs = ["a", "b", "c", "d"];

    private static long Iterations => long.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_ITERATIONS"), out var n) ? n : 60;

    private static readonly Gen<MoveChange> AnyChange = Gen.Frequency(
        (8, Gen.Select(Gen.Int[0, 12], Gen.Int[0, 3], (e, s) => (MoveChange)new ReSlug(e, s))),
        (4, Gen.Select(Gen.Int[0, 5], Gen.Int[0, 6], (s, p) => (MoveChange)new MoveBelow(s, p))),
        (2, Gen.Int[0, 12].Select(e => (MoveChange)new Edit(e))),
        (1, Gen.Int[0, 5].Select(e => (MoveChange)new TakeForGood(e))),
        (2, Gen.Select(Gen.Int[0, 30], Gen.Int[0, 3].Array[1, 3], Gen.Int[0, 7], Gen.Bool, (e, path, how, gone) => (MoveChange)new RedirectFrom(e, how % 2 == 0 ? path : null, how > 5, gone))),
        (1, Gen.Int[0, 3].Select(r => (MoveChange)new TakeRedirect(r))),
        (1, Gen.Select(Gen.Int[0, 3], Gen.Int[0, 2], (p, c) => (MoveChange)new MoveProduct(p, c))),
        (1, Gen.Select(Gen.Int[0, 2], Gen.Int[0, 3], (c, s) => (MoveChange)new AddProduct(c, s))),
        (2, Gen.Int[0, 5].Select(p => (MoveChange)new MoveMount(p))),
        (1, Gen.Select(Gen.Int[0, 5], Gen.Int[0, 3], (p, s) => (MoveChange)new AddBelow(p, s))));

    /// <summary>
    /// A section, a category or the mount moves in a changeset of its own or with a redirect, which may be from where a page is after that.
    /// </summary>
    private static readonly Gen<ScheduleStep[]> MoveAndRedirect = Gen.Select(
        Gen.OneOf(Gen.Select(Gen.OneOfConst(0, 1, 6, 7), Gen.Int[0, 3], (e, s) => (MoveChange)new ReSlug(e, s)), Gen.Int[0, 5].Select(p => (MoveChange)new MoveMount(p))),
        Gen.Int[0, 30], Gen.Int[1, 240], Gen.Int[1, 240], Gen.Bool, (move, page, at, then, together) => together
            ? new ScheduleStep[] { new ScheduleAt([move, new RedirectFrom(page, null)], at) }
            : [new ScheduleAt([move], at), new ScheduleAt([new RedirectFrom(page, null)], then)]);

    /// <summary>One of the sections edited where it is, beside a redirect from where a page will be, which may be there because of it.</summary>
    private static readonly Gen<MoveChange[]> EditAndRedirect = Gen.Select(Gen.Int[0, 1], Gen.Int[0, 30], (section, page) => new MoveChange[] { new Edit(section), new RedirectFrom(page, null) });

    private static readonly Gen<MoveChange[]> SomeChanges = Gen.Frequency((6, AnyChange.Array[1, 1]), (4, AnyChange.Array[2, 4]), (1, EditAndRedirect));

    private static readonly Gen<ScheduleStep[]> AnySteps = Gen.Frequency(
        (4, SomeChanges.Select(c => (ScheduleStep)new PublishNow(c))),
        (7, Gen.Select(SomeChanges, Gen.Int[1, 240], (c, m) => (ScheduleStep)new ScheduleAt(c, m))),
        (1, Gen.Int[0, 5].Select(s => (ScheduleStep)new TakeOff(s))),
        (1, Gen.Select(Gen.Int[0, 5], Gen.Int[1, 240], (s, m) => (ScheduleStep)new AnotherTime(s, m))),
        (1, Gen.Int[0, 5].Select(s => (ScheduleStep)new PublishEarly(s))),
        (1, Gen.Const((ScheduleStep)new HourPasses()))).Array[3, 16];

    /// <summary>
    /// A section leaves its path to the other one, with a page that was below it, while a category may take that page's path: too many steps in the
    /// right order for chance alone.
    /// </summary>
    private static readonly Gen<ScheduleStep[]> Detour = Gen.Select(Gen.Int[1, 4], Gen.Int[6, 7], Gen.Int[0, 1], Gen.Int[0, 3], Gen.Int[1, 60], (away, category, slug, below, minutes) => new ScheduleStep[]
    {
        new ScheduleAt([new ReSlug(0, Math.Min(away, 3))], minutes),
        new ScheduleAt([new ReSlug(category, slug)], minutes + 60),
        // The other section's own page makes way for the one that comes.
        new ScheduleAt([new ReSlug(4, 3), new ReSlug(1, 2), new MoveBelow(2, below == 0 ? 0 : 4)], minutes + 120),
    });

    /// <summary>
    /// Two categories come to one slug, in either order, or one takes the slug the other leaves, before or after that; the third gets its first product
    /// on the way.
    /// </summary>
    private static readonly Gen<ScheduleStep[]> OnePrefix = Gen.Select(Gen.OneOfConst((6, 7), (7, 6), (6, 12), (12, 6)), Gen.Int[0, 3], Gen.Int[1, 240], Gen.Int[1, 240], Gen.Int[1, 240], Gen.Bool,
        (which, slug, first, second, product, leaves) => new ScheduleStep[]
        {
            new ScheduleAt([new AddProduct(2, 3)], product),
            leaves ? new PublishNow([new ReSlug(which.Item1, slug)]) : new ScheduleAt([new ReSlug(which.Item1, slug)], first),
            new ScheduleAt([leaves ? new ReSlug(which.Item1, (slug + 1) % 4) : new Edit(which.Item1)], first),
            new ScheduleAt([new ReSlug(which.Item2, slug)], second),
        });

    /// <summary>
    /// A category's two products go, both down or to the third category, or one of each, in one changeset or two, while another category (the third
    /// too) comes to its slug, before, after or together with that, or both to a slug of their own.
    /// </summary>
    private static readonly Gen<ScheduleStep[]> Emptied = Gen.Select(Gen.Int[0, 1], Gen.Bool, Gen.Int[0, 3], Gen.Int[0, 3], Gen.Int[1, 240], Gen.Int[1, 240], Gen.Int[0, 5],
        (which, third, down, slug, first, second, how) =>
        {
            // Products 0 and 2 are the first category's, 1 and 3 the second's; downs are the leaves after a page.
            MoveChange Goes(int product, bool goes) => goes ? new TakeForGood(1 + product) : new MoveProduct(product, 2);
            var (one, two) = (Goes(which, (down & 1) == 0), Goes(which + 2, (down & 2) == 0));
            var (own, other) = (6 + which, third ? 12 : 7 - which);
            var takes = new ReSlug(other, slug);
            return how switch
            {
                0 => [new PublishNow([new ReSlug(own, slug)]), new ScheduleAt([one, two], first), new ScheduleAt([takes], second)],
                1 => [new PublishNow([new ReSlug(own, slug)]), new PublishNow([one, two, takes])],
                2 => [new PublishNow([new ReSlug(own, slug)]), new PublishNow([one]), new ScheduleAt([two, takes], first)],
                3 => [new ScheduleAt([new ReSlug(own, slug)], first), new ScheduleAt([takes], second), new PublishNow([one, two])],
                4 => [new ScheduleAt([one, two], second), new ScheduleAt([new ReSlug(own, slug), takes], first)],
                _ => new ScheduleStep[] { new PublishNow([one, two]), new ScheduleAt([new ReSlug(own, slug), takes], first), new ScheduleAt([new AddProduct(which, 3)], second) },
            };
        });

    private static readonly Gen<ScheduleStep[]> Steps = Gen.Frequency(
        (4, AnySteps),
        (2, Gen.Select(AnySteps, MoveAndRedirect, Gen.Int[0, 6], (any, both, before) => (ScheduleStep[])[.. any.Take(before), .. both, .. any.Skip(before).Take(6)])),
        (1, Gen.Select(AnySteps, Detour, Gen.Int[0, 2], (any, detour, before) => (ScheduleStep[])[.. any.Take(before), .. detour, .. any.Skip(before).Take(6)])),
        (1, Gen.Select(AnySteps, OnePrefix, Gen.Int[0, 2], (any, prefix, before) => (ScheduleStep[])[.. any.Take(before), .. prefix, .. any.Skip(before).Take(6)])),
        (1, Gen.Select(AnySteps, Emptied, Gen.Int[0, 2], (any, emptied, before) => (ScheduleStep[])[.. any.Take(before), .. emptied, .. any.Skip(before).Take(6)])));

    /// <summary>The steps, and whether the products are below the path a section starts at instead of right below the site's root.</summary>
    private static readonly Gen<(ScheduleStep[] Steps, bool Deeper)> Program = Gen.Select(Steps, Gen.Bool);

    [Fact]
    public async Task What_would_fail_when_it_is_due_is_refused_before()
    {
        await Lanes.RunAsync(Iterations, programs => Program.SampleAsync(
            async program =>
            {
                await using var host = program.Deeper
                    ? await AroniaTestHost.StartAsync<DeeperPaths>(cms => cms.AddSite<MainSite>())
                    : await AroniaTestHost.StartAsync<ShortPaths>(cms => cms.AddSite<MainSite>());
                await new Runner(host, program.Deeper ? "/c/" : "/").RunAsync(program.Steps);
            },
            seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
            iter: programs,
            threads: 1,
            print: program => (program.Deeper ? "Products below /c\n" : "") + string.Join("\n", program.Steps.Select((step, i) => $"{i}: {Print(step)}"))));
    }

    private static string Print(ScheduleStep step) => step switch
    {
        PublishNow(var changes) => $"now: {string.Join("; ", changes.Select(Print))}",
        ScheduleAt(var changes, var minutes) => $"in {minutes} minutes: {string.Join("; ", changes.Select(Print))}",
        _ => step.ToString(),
    };

    private static string Print(MoveChange change) => change is RedirectFrom(var page, var path, var below, var gone)
        ? $"{(gone ? "Retire" : "RedirectFrom")} {(path is null ? $"page {page}'s" : string.Join('/', path))}{(below ? "/*" : "")}"
        : change.ToString();

    /// <summary>The test model with products right below their category and stories right below their mount, so that both can meet pages of the tree.</summary>
    private sealed class ShortPaths : IContentModel
    {
        public static ContentModel Model { get; } = Edited(["ref:category:slug"]);

        internal static ContentModel Edited(string[] product)
        {
            var manifest = JsonNode.Parse(TestModel.TestModel.ManifestJson)!.AsObject();
            foreach (var (type, first) in new[] { ("product", product), ("story", ["mount:settings:newsPage"]) })
            {
                manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == type)!["route"] =
                    new JsonObject { ["tokens"] = new JsonArray([.. first.Append("slug").Select(t => (JsonNode)t)]), ["tree"] = false };
            }
            var hash = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(manifest.ToJsonString())));
            manifest["hash"] = hash;
            return new ContentModel(manifest.ToJsonString(), hash, TestModel.TestModel.Model.Types, TestModel.TestModel.Model.Sites);
        }
    }

    /// <summary>The same with the categories' prefixes below <c>/c</c>.</summary>
    private sealed class DeeperPaths : IContentModel
    {
        public static ContentModel Model { get; } = ShortPaths.Edited(["literal:c", "ref:category:slug"]);
    }

    private enum What
    {
        Slug,
        Place,
        Text,
        Down,
        Redirect,
    }

    /// <summary>What a changeset does to one entry: its slug, what it is below, a heading, taking it down, or being a redirect from a path.</summary>
    private sealed record Did(string Entry, What What, string Value);

    private sealed class Runner(AroniaTestHost host, string categories)
    {
        /// <summary>
        /// Where everything is: slugs by entry, and what each page is below (a page, a category, or the mount for the story; the mount is
        /// below the page it is at). And the paths redirected.
        /// </summary>
        private sealed record World(IReadOnlyDictionary<string, string> Slug, IReadOnlyDictionary<string, string> Below, IReadOnlyDictionary<string, string> Redirects)
        {
            public World With(IEnumerable<Did> changes)
            {
                var (slug, below, redirects) = (Copy(Slug), Copy(Below), Copy(Redirects));
                foreach (var (entry, what, value) in changes)
                {
                    switch (what)
                    {
                        case What.Down:
                            slug.Remove(entry);
                            below.Remove(entry);
                            redirects.Remove(entry);
                            break;
                        case not What.Text:
                            (what == What.Slug ? slug : what == What.Place ? below : redirects)[entry] = value;
                            break;
                    }
                }
                return new World(slug, below, redirects);

                static Dictionary<string, string> Copy(IReadOnlyDictionary<string, string> of) => new(of, StringComparer.Ordinal);
            }
        }

        private sealed record Scheduled(string Id, DateTimeOffset At, List<Did> Changes);

        private const string MountKey = "mount";
        private World _now = new(new Dictionary<string, string>(), new Dictionary<string, string>(), new Dictionary<string, string>());
        private readonly List<Scheduled> _scheduled = [];
        private string _root = "", _settings = "", _story = "";
        private string[] _sections = [], _tops = [], _pages = [], _categories = [], _named = [], _moving = [], _leaves = [];
        private int _edits;

        public async Task RunAsync(ScheduleStep[] program)
        {
            _root = await PageAsync("home", null);
            // Two pages that stay below the home page, two sections that move, and pages below those.
            _tops = [await PageAsync("a", _root), await PageAsync("b", _root)];
            _sections = [await PageAsync("c", _root), await PageAsync("s", _root)];
            var children = new List<string>();
            foreach (var section in _sections)
            {
                children.Add(await PageAsync("a", section));
                children.Add(await PageAsync("b", children[^1]));
            }
            _pages = [.. _tops, .. _sections, .. children];
            _categories = [await CategoryAsync("x"), await CategoryAsync("y"), await CategoryAsync("z")];
            // Slugs of their own, so that only their prefixes meet when the categories do.
            var products = new[]
            {
                await ProductAsync("a", _categories[0]), await ProductAsync("b", _categories[1]), await ProductAsync("keep", _categories[0]), await ProductAsync("kept", _categories[1]),
            };
            _settings = await PublishedAsync(new JsonObject { ["type"] = "settings", ["site"] = "main", ["fields"] = new JsonObject { ["newsPage"] = _tops[0] } });
            _story = await PublishedAsync(new JsonObject { ["type"] = "story", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "d", ["heading"] = "d", ["publishedOn"] = "2027-03-01" } });
            _now = _now.With([new(MountKey, What.Place, _tops[0]), new(_story, What.Slug, "d"), new(_story, What.Place, MountKey)]);
            // The sections, their pages and the categories more often than the others.
            _named = [.. _sections, .. children, .. _categories[..2], .. _categories[..2], .. products[..2], _categories[2]];
            _moving = [.. _sections, children[0], children[2], children[1], children[3]];
            _leaves = [children[3], .. products, _story];
            await CheckAsync("At the start");
            for (var step = 0; step < program.Length; step++)
            {
                await StepAsync(program[step], $"After step {step} ({Print(program[step])})", products);
            }
            while (_scheduled.Count > 0)
            {
                await StepAsync(new HourPasses(), "At the end", products);
            }
        }

        private async Task StepAsync(ScheduleStep step, string when, string[] products)
        {
            host.Clock.Advance(TimeSpan.FromSeconds(1));
            var which = step switch
            {
                TakeOff(var n) => n,
                AnotherTime(var n, _) => n,
                PublishEarly(var n) => n,
                _ => 0,
            };
            var chosen = _scheduled.Count == 0 ? null : _scheduled[which % _scheduled.Count];
            List<Scheduled> others = [.. _scheduled.Where(s => s != chosen)];
            switch (step)
            {
                case PublishNow(var wanted):
                    var (id, changes) = await DraftAsync(wanted, products);
                    if (changes.Count > 0 && await ExpectAsync(when, $"changesets/{id}/publish", new JsonObject(), Judge([changes, .. _scheduled.Select(s => s.Changes)]), id))
                    {
                        _now = _now.With(changes);
                    }
                    break;
                case ScheduleAt(var wanted, var minutes):
                    (id, changes) = await DraftAsync(wanted, products);
                    if (changes.Count > 0)
                    {
                        await ScheduleAsync(when, new Scheduled(id, host.Clock.GetUtcNow().AddMinutes(minutes), changes));
                    }
                    break;
                case TakeOff or AnotherTime or PublishEarly when chosen is not null:
                    if (await ExpectAsync(when, $"changesets/{chosen.Id}/unschedule", new JsonObject(), Judge([.. others.Select(s => s.Changes)]), null))
                    {
                        _scheduled.Remove(chosen);
                        if (step is AnotherTime(_, var later))
                        {
                            await ScheduleAsync(when, chosen with { At = host.Clock.GetUtcNow().AddMinutes(later) });
                        }
                        else if (step is PublishEarly &&
                            await ExpectAsync(when, $"changesets/{chosen.Id}/publish", new JsonObject(), Judge([chosen.Changes, .. others.Select(s => s.Changes)]), chosen.Id))
                        {
                            _now = _now.With(chosen.Changes);
                        }
                    }
                    break;
                case HourPasses:
                    host.Clock.Advance(TimeSpan.FromHours(1));
                    await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(TestContext.Current.CancellationToken);
                    foreach (var due in _scheduled.Where(s => s.At <= host.Clock.GetUtcNow()).ToList())
                    {
                        _now = _now.With(due.Changes);
                        _scheduled.Remove(due);
                    }
                    break;
            }
            await CheckAsync(when);
        }

        private async Task ScheduleAsync(string when, Scheduled added)
        {
            List<Scheduled> with = [.. _scheduled.Append(added).OrderBy(s => s.At)];
            if (await ExpectAsync(when, $"changesets/{added.Id}/schedule", new JsonObject { ["publishAt"] = added.At.ToString("O") }, Judge([.. with.Select(s => s.Changes)]), added.Id))
            {
                _scheduled.Clear();
                _scheduled.AddRange(with);
            }
        }

        /// <summary>What is wrong after one of these changesets, published one after another: a URL two pages would have, a path two categories would, two redirects from one path, or a redirect published from a page's. Null when nothing is.</summary>
        private string? Judge(IReadOnlyList<List<Did>> changesets)
        {
            var world = _now;
            string? taken = null;
            foreach (var changes in changesets)
            {
                world = world.With(changes);
                foreach (var redirect in changes.Where(c => c.What == What.Redirect))
                {
                    if (world.Redirects.Any(r => r.Key != redirect.Entry && r.Value == redirect.Value))
                    {
                        taken ??= redirect.Value + " (redirect)";
                    }
                    if (Urls(world).Any(u => u.Url == redirect.Value))
                    {
                        taken ??= redirect.Value + " (redirect from a page's)";
                    }
                }
                taken ??= Urls(world).Select(u => u.Url).Concat(_categories.Where(c => world.Below.Values.Contains(c)).Select(c => Url(world, c) + " (category)"))
                    .GroupBy(u => u, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1)?.Key;
            }
            return taken;
        }

        private IEnumerable<(string Url, string Entry)> Urls(World world) => world.Slug.Keys.Where(e => !_categories.Contains(e)).Select(e => (Url(world, e), e));

        private string Url(World world, string entry) => entry == _root ? "/"
            : entry == MountKey ? Url(world, world.Below[MountKey])
            : _categories.Contains(entry) ? categories + world.Slug[entry]
            : Url(world, world.Below[entry]).TrimEnd('/') + "/" + world.Slug[entry];

        /// <summary>Drafts what of the changes is one, and isn't about something a scheduled changeset changes, in a changeset.</summary>
        private async Task<(string Id, List<Did>)> DraftAsync(MoveChange[] wanted, string[] products)
        {
            var id = (string)(await SendAsync(HttpMethod.Post, "changesets", new JsonObject { ["title"] = "Step" })).Json!["id"]!;
            var changes = new List<Did>();
            foreach (var change in wanted)
            {
                switch (change)
                {
                    case AddBelow(var parent, var added):
                        var page = await CreateAsync(Page(Slugs[added], _pages[parent]), id);
                        changes.AddRange([new(page, What.Slug, Slugs[added]), new(page, What.Place, _pages[parent])]);
                        continue;
                    case AddProduct(var below, var its):
                        var product = await CreateAsync(Product(Slugs[its], _categories[below]), id);
                        changes.AddRange([new(product, What.Slug, Slugs[its]), new(product, What.Place, _categories[below])]);
                        continue;
                    case RedirectFrom(var which, var path, var all, var gone):
                        var last = _scheduled.Aggregate(_now, (world, s) => world.With(s.Changes));
                        var urls = Urls(last).Select(u => u.Url).Order(StringComparer.Ordinal).ToList();
                        var from = path is null ? urls[which % urls.Count] : "/" + string.Join('/', path.Select(n => Slugs[n]));
                        from += all && from != "/" ? "/*" : "";
                        var fields = gone
                            ? new JsonObject { ["from"] = from, ["status"] = 410 }
                            : new JsonObject { ["from"] = from, ["to"] = new JsonObject { ["kind"] = "external", ["href"] = "https://example.com/" } };
                        changes.Add(new(await CreateAsync(new JsonObject { ["type"] = "redirect", ["site"] = "main", ["fields"] = fields }, id), What.Redirect, from));
                        continue;
                    case TakeRedirect(var n):
                        var live = _now.Redirects.Keys.Where(r => !changes.Concat(_scheduled.SelectMany(s => s.Changes)).Any(c => c.Entry == r)).Order(StringComparer.Ordinal).ToList();
                        if (live.Count > 0)
                        {
                            var gone = live[n % live.Count];
                            var (answer, why) = await SendAsync(HttpMethod.Post, $"entries/{gone}/unpublish", new JsonObject { ["changeset"] = id });
                            Expect(answer == HttpStatusCode.OK, $"{change} couldn't be drafted: {why}");
                            changes.Add(new(gone, What.Down, ""));
                        }
                        continue;
                }
                var did = change switch
                {
                    ReSlug(var e, var slug) => new Did(Named(e), What.Slug, Slugs[slug]),
                    MoveBelow(var moving, var to) => new Did(_moving[moving], What.Place, Parents(moving) is var parents ? parents[to % parents.Length] : ""),
                    MoveProduct(var moved, var category) => new Did(products[moved], What.Place, _categories[category]),
                    MoveMount(var at) => new Did(MountKey, What.Place, _pages[at]),
                    Edit(var e) => new Did(Named(e), What.Text, $"Edited {++_edits}"),
                    TakeForGood(var e) => new Did(_leaves[e], What.Down, ""),
                    _ => throw new InvalidOperationException(),
                };
                var (entry, what, value) = did;
                var moves = what == What.Place && _moving.Contains(entry);
                var others = _scheduled.SelectMany(s => s.Changes).Where(c => c.Entry == entry).ToList();
                var again = others.Any(c => c.What == What.Place);
                if ((entry != MountKey && !_now.Slug.ContainsKey(entry)) ||
                    changes.Any(c => c.Entry == entry && (c.What == what || c.What == What.Down || what == What.Down)) ||
                    others.Any(c => (c.What == what && !moves) || c.What == What.Down || what == What.Down) ||
                    // Where it is already is a move only to come back there, which the home page has other pages for to be put beside.
                    (what == What.Slug && _now.Slug[entry] == value) || (what == What.Place && _now.Below[entry] == value && !(again && value == _root)))
                {
                    continue;
                }
                var (status, json) = what switch
                {
                    What.Place when moves && _now.Below[entry] == value => await BesideAsync(entry, id),
                    What.Place when moves => await SendAsync(HttpMethod.Post, $"entries/{entry}/move", new JsonObject { ["parent"] = value, ["changeset"] = id }),
                    What.Down => await SendAsync(HttpMethod.Post, $"entries/{entry}/unpublish", new JsonObject { ["changeset"] = id }),
                    What.Text => await SetAsync(entry, id, _categories.Contains(entry) || products.Contains(entry) ? "name" : "heading", value),
                    _ => await SetAsync(entry == MountKey ? _settings : entry, id, entry == MountKey ? "newsPage" : what == What.Place ? "category" : "slug", value),
                };
                Expect(status == HttpStatusCode.OK, $"{change} couldn't be drafted: {json}");
                changes.Add(did);
            }
            return (id, changes);
        }

        private string Named(int entry) => entry < _named.Length ? _named[entry] : _story;

        /// <summary>What a page can go below: the pages that never move, for one below a section also the sections, and for one below that also those.</summary>
        private string[] Parents(int moving) => [_root, .. _tops, .. moving < 2 ? [] : _sections, .. moving < 4 ? [] : _moving[2..4]];

        /// <summary>Another place among the home page's, which puts a page back there wherever an earlier changeset leaves it.</summary>
        private async Task<(HttpStatusCode Status, JsonNode? Json)> BesideAsync(string entry, string changeset)
        {
            var moved = await SendAsync(HttpMethod.Post, $"entries/{entry}/move", new JsonObject { ["after"] = _tops[0], ["changeset"] = changeset });
            return (bool?)moved.Json?["unchanged"] == true
                ? await SendAsync(HttpMethod.Post, $"entries/{entry}/move", new JsonObject { ["before"] = _tops[0], ["changeset"] = changeset }) : moved;
        }

        /// <summary>Does what the step does, and compares its answer with the model's. True when it was done.</summary>
        private async Task<bool> ExpectAsync(string when, string url, JsonObject body, string? shared, string? changeset)
        {
            var (status, json) = await SendAsync(HttpMethod.Post, url, body);
            if (shared is null)
            {
                Expect(status == HttpStatusCode.OK, $"{when}: refused, though no two pages would ever have one URL: {json}");
                return true;
            }
            Expect(status != HttpStatusCode.OK, $"{when}: two would have {shared}, but it was accepted.");
            Expect(((string?)json?["reason"] == "breaksScheduled" ? (string?)json["cause"]?["reason"] : (string?)json?["reason"]) == "routeTaken", $"{when}: {shared} is taken, but the refusal is {json}");
            if (changeset is not null)
            {
                await SendAsync(HttpMethod.Post, $"changesets/{changeset}/abandon", new JsonObject());
            }
            return false;
        }

        /// <summary>Nothing scheduled failed, and every page is where the model has it.</summary>
        private async Task CheckAsync(string when)
        {
            await using var connection = await TestDb.OpenAsync(host.ConnectionString);
            await using (var failed = connection.Command("SELECT count(*) FROM aronia.changesets WHERE state = 'failed'"))
            {
                Expect(Convert.ToInt64(await failed.ExecuteScalarAsync(), CultureInfo.InvariantCulture) == 0, $"{when}, a scheduled changeset failed when it was due.");
            }
            await using (var prefixes = connection.Command("SELECT count(*) FROM aronia.routes WHERE kind = 'anchor'"))
            {
                Expect(Convert.ToInt64(await prefixes.ExecuteScalarAsync(), CultureInfo.InvariantCulture) == _categories.Count(c => _now.Below.Values.Contains(c)),
                    $"{when}, a prefix is stored that no page is below, or one is missing.");
            }
            var stored = new List<string>();
            await using var command = connection.Command(
                """
                SELECT CASE WHEN a.id IS NULL THEN r.path WHEN a.path = '/' THEN '/' || r.path ELSE a.path || '/' || r.path END, r.entry_id
                FROM aronia.routes r LEFT JOIN aronia.routes a ON a.id = r.anchor_route_id WHERE r.kind = 'canonical'
                """);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                stored.Add($"{reader.GetString(0)} {reader.GetGuid(1)}");
            }
            var expected = Urls(_now).Select(u => $"{u.Url} {u.Entry}").Order(StringComparer.Ordinal).ToList();
            Expect(expected.SequenceEqual(stored.Order(StringComparer.Ordinal)), $"{when}, the pages are at\n{string.Join("\n", stored.Order(StringComparer.Ordinal))}\nand not at\n{string.Join("\n", expected)}");
        }

        private static JsonObject Page(string slug, string? parent)
        {
            var body = new JsonObject { ["type"] = "landingPage", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = slug, ["heading"] = slug, ["publishedOn"] = "2027-03-01" } };
            if (parent is not null)
            {
                body["parent"] = parent;
            }
            return body;
        }

        private async Task<string> PageAsync(string slug, string? parent)
        {
            var id = await PublishedAsync(Page(slug, parent));
            _now = _now.With(parent is null ? [new(id, What.Slug, slug)] : [new(id, What.Slug, slug), new(id, What.Place, parent)]);
            return id;
        }

        private async Task<string> CategoryAsync(string slug)
        {
            var id = await PublishedAsync(new JsonObject { ["type"] = "category", ["fields"] = new JsonObject { ["name"] = slug, ["slug"] = slug } });
            _now = _now.With([new(id, What.Slug, slug)]);
            return id;
        }

        private static JsonObject Product(string slug, string category) =>
            new() { ["type"] = "product", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = slug, ["name"] = slug, ["category"] = category } };

        private async Task<string> ProductAsync(string slug, string category)
        {
            var id = await PublishedAsync(Product(slug, category));
            _now = _now.With([new(id, What.Slug, slug), new(id, What.Place, category)]);
            return id;
        }

        private async Task<string> PublishedAsync(JsonObject body)
        {
            var id = await CreateAsync(body, null);
            var published = await SendAsync(HttpMethod.Post, $"entries/{id}/publish", new JsonObject());
            Expect(published.Status == HttpStatusCode.OK, $"Publishing {body.ToJsonString()} answered {published.Json}");
            return id;
        }

        private async Task<string> CreateAsync(JsonObject body, string? changeset)
        {
            if (changeset is not null)
            {
                body["changeset"] = changeset;
            }
            var (status, json) = await SendAsync(HttpMethod.Post, "entries", body);
            Expect(status == HttpStatusCode.Created, $"Creating {body.ToJsonString()} answered {(int)status}: {json}");
            return (string)json!["entry"]!["id"]!;
        }

        private Task<(HttpStatusCode Status, JsonNode? Json)> SetAsync(string entry, string changeset, string field, string value)
        {
            var body = new JsonObject { ["set"] = new JsonObject { [field] = value }, ["changeset"] = changeset };
            if (_categories.Contains(entry))
            {
                body["locale"] = "en";
            }
            return SendAsync(HttpMethod.Patch, $"entries/{entry}", body);
        }

        private async Task<(HttpStatusCode Status, JsonNode? Json)> SendAsync(HttpMethod method, string url, JsonObject body)
        {
            using var request = new HttpRequestMessage(method, url) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
            using var response = await host.Authoring.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            return (response.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text));
        }

        private static void Expect(bool condition, string message)
        {
            if (!condition)
            {
                throw new PropertyFailure(message);
            }
        }
    }
}
