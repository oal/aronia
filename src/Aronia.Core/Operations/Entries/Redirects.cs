using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Aronia.Content;
using Aronia.Json;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Query;
using Aronia.Reading;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

[McpTool("list_redirects", Assistant = true, Title = "List redirects", Description = "A site's redirects: from which address, to which page or URL, and with which status. Those people made come first (drafts included, as entries you can read and change), then those left by pages that moved (read-only, each until it expires). q looks in the address and in the target's title and URL. A page can be short, or empty, while next is set: go on with cursor = next. To find out where one address leads, use check_address.")]
[Operation("redirects.list", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "A site's redirects as the shared drafts (or a changeset) have them, a page at a time: the redirect entries people made, by address, then what moved pages left at their old addresses (route history), each until it expires. Each says from which address it leads, to which page (its title and URL) or URL, and with which status; q looks in all of that.")]
[HttpEndpoint("GET", "redirects")]
[OperationExample("A site's redirects", """{ "site": "main" }""")]
[OperationExample("Those that mention the news", """{ "site": "main", "q": "news" }""")]
[OperationExample("What moved pages left", """{ "site": "main", "origin": "moved", "limit": 100 }""")]
[OperationExample("Not published yet, as a changeset has them", """{ "site": "main", "status": "draft", "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01" }""")]
[OperationReasons(NotFoundReason.Site, NotFoundReason.Changeset, UsageReason.BadInput, UsageReason.BadCursor)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ListRedirects : IOperation<RedirectList>, IValidatableOperation
{
    /// <summary>The site. Optional when the host serves one.</summary>
    public string? Site { get; init; }

    /// <summary>Text to look for in the address a redirect is from, and in the title and URL of what it leads to, case-insensitively. A path is looked for as a visitor's request for it is read.</summary>
    public string? Q { get; init; }

    /// <summary>Only those people made (<c>manual</c>), or only those a moved page left (<c>moved</c>).</summary>
    [System.ComponentModel.DataAnnotations.AllowedValues(RedirectOrigins.Manual, RedirectOrigins.Moved, null)]
    public string? Origin { get; init; }

    /// <summary>
    /// Only redirect entries with this status (as <c>entries.find</c>): <c>draft</c>, <c>published</c>, <c>changed</c>, <c>scheduled</c> or
    /// <c>deleted</c>. Those a moved page left have none, and are left out.
    /// </summary>
    [System.ComponentModel.DataAnnotations.AllowedValues("draft", "published", "changed", "scheduled", "deleted", null)]
    public string? Status { get; init; }

    /// <summary>Only redirect entries this actor last wrote: <c>me</c>, or an actor's id.</summary>
    public string? EditedBy { get; init; }

    /// <summary>See the redirect entries as this changeset has them.</summary>
    public Guid? Changeset { get; init; }

    /// <summary>How many per page: 1 to 100, default 50.</summary>
    [System.ComponentModel.DataAnnotations.Range(1, 100)]
    public int? Limit { get; init; }

    /// <summary>The <c>next</c> of the previous page, with the same input otherwise.</summary>
    public string? Cursor { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        if (Limit is < 1 or > 100)
        {
            yield return new ProblemError("/limit", "badInput", "'limit' must be between 1 and 100");
        }
        if (Origin is not (null or RedirectOrigins.Manual or RedirectOrigins.Moved))
        {
            yield return new ProblemError("/origin", "badInput", "'origin' must be manual or moved");
        }
        if (Status is not null && !EntryFindStatuses.All.Contains(Status))
        {
            yield return new ProblemError("/status", "badInput", $"'status' must be one of {string.Join(", ", EntryFindStatuses.All)}");
        }
        if (EditedBy is not null && string.IsNullOrWhiteSpace(EditedBy))
        {
            yield return new ProblemError("/editedBy", "badInput", "'editedBy' must be \"me\" or an actor's id");
        }
        if (Origin == RedirectOrigins.Moved && (Status ?? EditedBy) is not null)
        {
            yield return new ProblemError("/origin", "badInput", "a redirect a moved page left has no status and no editor; leave out 'status' and 'editedBy'");
        }
    }
}

/// <summary>Where a redirect comes from.</summary>
public static class RedirectOrigins
{
    /// <summary>A redirect entry.</summary>
    public const string Manual = "manual";

    /// <summary>Route history: a page moved, and its old address leads to it.</summary>
    public const string Moved = "moved";

    /// <summary>The page isn't published in the address's locale, and the site sends visitors to the locale it falls back to.</summary>
    public const string Fallback = "fallback";

    /// <summary>The host is an alias of the site's (or the locale's) origin.</summary>
    public const string Alias = "alias";

    /// <summary>The address differs only in letter case from another at the same site.</summary>
    public const string LetterCase = "letterCase";
}

/// <param name="Next">The cursor of the next page, null on the last. Set on a page that is short, or empty, when many redirects in a row didn't match <c>q</c>.</param>
public sealed record RedirectList(string Site, Guid? Changeset, IReadOnlyList<RedirectItem> Items, string? Next);

/// <summary>A redirect of a site.</summary>
/// <param name="Origin"><c>manual</c> (a redirect entry) or <c>moved</c> (a moved page left it: read-only).</param>
/// <param name="From">The address it is from: a path, or everything below one with <c>/*</c> at its end. An entry's is as it was written.</param>
/// <param name="Locale">The locale whose addresses it is among; null while a draft doesn't say it.</param>
/// <param name="Status">The status visitors get: 301, 302, 307, 308, or 410 (gone, with no target).</param>
/// <param name="To">Where it leads, or null for a redirect with status 410 (gone).</param>
public sealed record RedirectItem(
    [property: System.ComponentModel.DataAnnotations.AllowedValues(RedirectOrigins.Manual, RedirectOrigins.Moved)] string Origin,
    string? From,
    string? Locale,
    int Status,
    RedirectDestination? To)
{
    /// <summary>The redirect entry's summary in the layer read, as <c>entries.find</c> has it; null for one a moved page left.</summary>
    public EntrySummary? Entry { get; init; }

    /// <summary>What the reader's grants let it do with the entry: only for an actor with a limited grant, left out otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EntryRights? Rights { get; init; }

    /// <summary>When the page left the address; null for an entry.</summary>
    public DateTimeOffset? MovedAt { get; init; }

    /// <summary>When a redirect a moved page left stops answering; null for an entry.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }
}

/// <summary>What a redirect leads to: a page, or an address somebody wrote.</summary>
/// <param name="Entry">The page, null for a written address.</param>
/// <param name="Title">The page's title in the layer read.</param>
/// <param name="Url">
/// The page's URL now, or the address as it was written. While the page isn't published: for a redirect entry the URL its draft has, if any; null
/// for a redirect it left itself, which answers nothing until it is published again.
/// </param>
/// <param name="Live">Whether the page is published where the redirect leads; null for a written address.</param>
public sealed record RedirectDestination(Guid? Entry, string? Type, string? Title, string? Url, bool? Live);

[McpTool("check_address", Assistant = true, Title = "Check an address", Description = "Where an address of the site leads on the published site: each redirect it takes, and whether it ends at a page, at another site, in a loop, at something that is gone or at nothing. Takes a path (/old-page) or a full URL. A step's waiting is a redirect from there that isn't published yet. Use it before creating a redirect, and to explain why a link doesn't work.")]
[Operation("redirects.check", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "Where one address leads on the published site, by the same rules as resolve: each redirect a visitor is sent on by (a redirect entry, or what a moved page left), and how it ends: a page, another site, a loop, something gone or nothing. With each step, a redirect from there that is drafted and not published, as the shared drafts (or a changeset) have it.")]
[HttpEndpoint("GET", "redirects/check")]
[OperationExample("A path", """{ "site": "main", "address": "/old-page" }""")]
[OperationExample("A full URL, which names the site (and with a host per locale, the locale)", """{ "address": "https://www.example.com/old-page" }""")]
[OperationExample("With what a changeset would publish from there", """{ "site": "main", "address": "/old-page", "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01" }""")]
[OperationReasons(NotFoundReason.Site, NotFoundReason.Host, NotFoundReason.Changeset, UsageReason.BadInput, UsageReason.MissingLocale)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CheckAddress : IOperation<AddressCheck>, IValidatableOperation
{
    /// <summary>The most redirects followed: about where browsers give up. An address that goes on longer is a loop.</summary>
    public const int MaxRedirects = 20;

    /// <summary>The site. Optional when the host serves one, and with a full URL, whose host names it.</summary>
    public string? Site { get; init; }

    /// <summary>A path (<c>/old-page</c>, with the locale prefix it has in the URL) or a full URL on the site. A query string and a fragment aren't looked at.</summary>
    public required string Address { get; init; }

    /// <summary>The locale a path is in, on a site with a host per locale, where the path doesn't say it. Elsewhere leave it out.</summary>
    public string? Locale { get; init; }

    /// <summary>Look for redirects waiting to be published as this changeset has them.</summary>
    public Guid? Changeset { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        if (Address.Length > 2048)
        {
            yield return new ProblemError("/address", "badInput", "at most 2048 characters");
        }
        else if (!RedirectReads.IsAddress(Address))
        {
            yield return new ProblemError("/address", "badInput", "'address' must be a path that starts with / or a full http or https URL");
        }
    }
}

/// <param name="Outcome">
/// How it ends for a visitor: <c>page</c> (<see cref="AddressStep.Page"/> of the last step), <c>elsewhere</c> (another site, whose answer
/// isn't checked), <c>loop</c> (back where it has been, or more redirects than browsers follow), <c>gone</c> (what was there isn't
/// live any more) or <c>nothing</c>.
/// </param>
/// <param name="Steps">Every address on the way, the one asked first and the one it ends at last. All but the last are redirects.</param>
public sealed record AddressCheck(
    string Site,
    [property: System.ComponentModel.DataAnnotations.AllowedValues(AddressOutcomes.Page, AddressOutcomes.Elsewhere, AddressOutcomes.Loop, AddressOutcomes.Gone, AddressOutcomes.Nothing)] string Outcome,
    IReadOnlyList<AddressStep> Steps);

/// <summary>How an address ends.</summary>
public static class AddressOutcomes
{
    public const string Page = "page";
    public const string Elsewhere = "elsewhere";
    public const string Loop = "loop";
    public const string Gone = "gone";
    public const string Nothing = "nothing";
}

/// <summary>An address on the way, and what answers there on the published site.</summary>
/// <param name="Address">The path, as it is matched; a URL on another host.</param>
/// <param name="Locale">The locale the path was looked up in; null on another host.</param>
public sealed record AddressStep(string Address, string? Locale)
{
    /// <summary>The redirect that answers there; also at an address whose redirect leads to something gone.</summary>
    public AddressRedirect? Redirect { get; init; }

    /// <summary>The page that answers there.</summary>
    public AddressPage? Page { get; init; }

    /// <summary>
    /// A redirect from this address that is drafted in the layer read and not published as it is there: the one that would
    /// answer once published. Null when there is none.
    /// </summary>
    public RedirectItem? Waiting { get; init; }
}

/// <summary>A redirect as the published site has it.</summary>
/// <param name="Origin">
/// <c>manual</c> (a redirect entry), <c>moved</c> (a moved page left it), <c>fallback</c> (the page isn't published in the locale, and the site
/// sends visitors to one where it is), <c>alias</c> (another host name of the site's, which leads to its origin) or
/// <c>letterCase</c> (the address differs only in letter case from one that leads somewhere).
/// </param>
/// <param name="From">The address the redirect is from: with <c>/*</c> at its end, everything below it.</param>
/// <param name="Location">Where it sends the visitor from this address; null for a redirect with status 410, and when what it led to is gone.</param>
public sealed record AddressRedirect(
    [property: System.ComponentModel.DataAnnotations.AllowedValues(RedirectOrigins.Manual, RedirectOrigins.Moved, RedirectOrigins.Fallback, RedirectOrigins.Alias, RedirectOrigins.LetterCase)] string Origin,
    string From,
    int Status,
    string? Location)
{
    /// <summary>The redirect entry, with who edited it last.</summary>
    public EntrySummary? Entry { get; init; }

    /// <summary>When the page left the address (<c>moved</c>).</summary>
    public DateTimeOffset? MovedAt { get; init; }

    /// <summary>When the redirect stops answering (<c>moved</c>).</summary>
    public DateTimeOffset? ExpiresAt { get; init; }
}

/// <param name="Url">The page's own URL, which is another than the address at a page served in its fallback locale.</param>
/// <param name="Visibility">Who may read it (docs/spec/09-security.md#visibility-m20): requirements that must all hold, each a list of names; empty for everyone.</param>
public sealed record AddressPage(Guid Id, string? Type, string? Title, string Url, string Locale, IReadOnlyList<IReadOnlyList<string>> Visibility);

/// <summary>What <c>redirects.list</c> and <c>redirects.check</c> share: reading redirect entries and what redirects lead to, in bulk.</summary>
internal static class RedirectReads
{
    public static bool IsAddress(string text) => text.Trim() is var address && (address.StartsWith('/') || IsUrl(address));

    public static bool IsUrl(string text) => RequestUrl.TryParse(text, out var url) && url.Scheme is "http" or "https" && url.HostNameType != UriHostNameType.Unknown;

    public static SiteDefinition SiteOf(OperationContext ctx, string? named)
    {
        var readable = ctx.Schema.Sites.Where(s => ctx.Actor.ReadsSite(s.Id)).ToList();
        if (named is null)
        {
            var served = ctx.Registry.ServedSites.Where(s => ctx.Actor.ReadsSite(s.Id)).ToList();
            return served.Count == 1 ? served[0]
                : throw Fail.Usage(UsageReason.BadInput, "Name the site: this host serves several.", $"The sites are: {string.Join(", ", served.Select(s => s.Id))}.",
                    [new ProblemError("/site", "badInput", "a site's id")]);
        }
        return readable.FirstOrDefault(s => s.Id == named)
            ?? throw Fail.NotFound(NotFoundReason.Site, $"There is no site '{named}'.", $"The sites are: {string.Join(", ", readable.Select(s => s.Id))}.");
    }

    /// <summary>The redirect type of the model (one without pages has none, and one may declare a type of its own with the key).</summary>
    public static ContentTypeSchema? TypeOf(ContentSchema schema) => schema.Types.FirstOrDefault(t => t.IsRedirect);

    /// <summary>The query for a site's redirect entries as the layer has them, by address.</summary>
    public static EntryFindQuery Query(OperationContext ctx, ContentTypeSchema type, SiteDefinition site, Guid? layer, int limit) => new(layer, limit)
    {
        Types = [type.Key],
        SiteId = site.Id,
        ReadableSites = ctx.Actor.ReadableSites,
        VariantTypes = [.. ctx.Schema.Types.Where(t => t.HasVariants).Select(t => t.Key)],
        Sort = EntrySorts.Title,
        Descending = false,
        // The documents' titles are read from stored values, under the applied keys.
        TitleFields = layer is null ? [] : [.. type.TitleFields.Select(f => (type.Key, type.FindField(f)?.AppliedKey ?? f))],
        DefaultLocales = ctx.Schema.Sites.ToDictionary(s => s.Id, s => s.DefaultLocale, StringComparer.Ordinal),
        SharedDefaultLocale = EntryLoader.DefaultLocale(ctx.Schema, null),
    };

    /// <summary>A redirect entry as the layer has it, before what it leads to is read.</summary>
    public sealed record Written(EntryFindRow Row, LoadedEntry Shown, LoadedEntry InLayer, bool Shared, string? From, Routing.RedirectSource Source, int Status, Guid? Target, string? Href);

    public static async ValueTask<IReadOnlyList<Written>> ReadAsync(OperationContext ctx, ContentTypeSchema type, SiteDefinition site, Guid? layer, IReadOnlyList<EntryFindRow> rows, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return [];
        }
        var keys = EntryLoader.SummaryKeys(ctx.Schema);
        keys.UnionWith(type.Fields.SelectMany(f => f.VersionKeys));
        var inputs = await ctx.Content.GetEntryInputsAsync([.. rows.Select(r => r.Id)], ct, keys).ConfigureAwait(false);
        var found = new List<Written>();
        foreach (var row in rows)
        {
            if (!inputs.TryGetValue(row.Id, out var input))
            {
                continue;
            }
            var (shown, shared, own) = FindEntriesHandler.LoadForSummaryWithLayer(ctx, input, layer);
            var fields = shown.CurrentFields(null);
            var from = Text(fields["from"]);
            // A draft can hold anything; only what publishing would read as text is asked where it leads from.
            var source = Routing.ReadRedirectSource(site, new JsonObject { ["from"] = from, ["fromLocale"] = Text(fields["fromLocale"]) });
            var link = fields["to"] as JsonObject;
            var target = Text(link?["kind"]) == "internal" ? Routing.RefId(link!["ref"]) : null;
            var status = fields["status"] is JsonValue number && number.GetValueKind() == JsonValueKind.Number ? (int)FieldValues.AsDouble(number) : 301;
            found.Add(new Written(row, shown, own, shared, from, source, status, target, target is null ? RouteRow.CleanLocation(Text(link?["href"])) : null));
        }
        return found;
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    /// <summary>What redirects of a site lead to, in the layer's view: titles, and URLs published and drafted, in a constant number of reads.</summary>
    public sealed class Targets
    {
        private readonly SiteDefinition _site;
        private readonly Dictionary<Guid, (string Type, string? Title)> _entries = [];
        private readonly Dictionary<(Guid Entry, string Locale), string> _drafted = [];
        private ILookup<Guid, RouteRow> _routes = Array.Empty<RouteRow>().ToLookup(r => r.EntryId);

        private Targets(SiteDefinition site) => _site = site;

        public static async ValueTask<Targets> LoadAsync(OperationContext ctx, SiteDefinition site, Guid? layer, IEnumerable<Guid> entries, CancellationToken ct)
        {
            var targets = new Targets(site);
            var ids = entries.Distinct().ToList();
            if (ids.Count == 0)
            {
                return targets;
            }
            foreach (var (id, input) in await EntryLoader.SummaryInputsAsync(ctx, ids, ct).ConfigureAwait(false))
            {
                if (ctx.Schema.FindType(input.Entry.Type) is not { } type || (input.Entry.CreatedIn is { } createdIn && createdIn != layer) || !ctx.Actor.ReadsSite(input.Entry.SiteId))
                {
                    continue;
                }
                var (loaded, _) = FindEntriesHandler.LoadForSummary(ctx, input, layer);
                // As everywhere for such an actor: no title that could be a person's name.
                var withheld = !ctx.Actor.ReadsContent || (ctx.Actor.WithholdsPersonalData && type.TitleFields.Any(type.IsPersonal));
                targets._entries[id] = (type.Key, withheld ? null : EntryLoader.Title(type, loaded.CurrentFields(FindEntriesHandler.SummaryLocale(ctx, loaded))));
            }
            targets._routes = (await ctx.Content.GetEntryRoutesAsync(ids, ct).ConfigureAwait(false)).SelectMany(g => g).Where(r => r.SiteId == site.Id).ToLookup(r => r.EntryId);
            if (ids.Where(id => !targets._routes.Contains(id)).ToList() is { Count: > 0 } unpublished)
            {
                Guid[] layers = layer is { } own ? [own, ChangesetRules.SharedLayer] : [ChangesetRules.SharedLayer];
                foreach (var route in (await ctx.Content.GetCanonicalDraftRoutesAsync(layers, unpublished, ct).ConfigureAwait(false)).Where(r => r.SiteId == site.Id && r.Path != DraftProjection.NoPath))
                {
                    targets._drafted.TryAdd((route.EntryId, route.Locale), route.Path);
                }
            }
            return targets;
        }

        public (string? Type, string? Title) Of(Guid entry) => _entries.TryGetValue(entry, out var known) ? known : (null, null);

        /// <summary>Where a redirect in <paramref name="locale"/> leads: the page's URL by the engine's own rule for a redirect without a location.</summary>
        public RedirectDestination Page(Guid entry, string? locale, bool manual)
        {
            var (type, title) = Of(entry);
            var at = locale ?? _site.DefaultLocale;
            var asked = new RouteRow(_site.Id, at, "/", entry, RouteRow.Redirect, default) { SourceEntryId = manual ? Guid.Empty : null };
            var live = QueryEngine.RedirectTarget(_site, asked, [.. _routes[entry]]);
            var url = live?.Path ?? _site.FallbackChain(at).Select(l => _drafted.GetValueOrDefault((entry, l))).FirstOrDefault(p => p is not null);
            // Route history follows the page: while it isn't live, its old addresses lead nowhere, whatever a draft would give it.
            return new RedirectDestination(entry, type, title, manual || live is not null ? url : null, live is not null);
        }

        public RedirectDestination? Of(Written redirect) => redirect.Status == RedirectRules.Gone
            ? null
            : redirect.Target is { } page
                ? Page(page, redirect.Source.Locale, manual: true)
                : new RedirectDestination(null, null, null, redirect.Href, null);

        public RedirectDestination Of(RouteRow history)
        {
            if (history.AnchorPath is null && RouteRow.CleanLocation(history.Location) is null)
            {
                return Page(history.EntryId, history.Locale, manual: false);
            }
            // Below a prefix that moved: where the prefix is now, whatever is there.
            var (type, title) = Of(history.EntryId);
            return new RedirectDestination(type is null ? null : history.EntryId, type, title, history.AnchorPath ?? RouteRow.CleanLocation(history.Location), type is null ? null : _routes.Contains(history.EntryId));
        }
    }

    /// <summary>The address a redirect's route is from, as a person writes one.</summary>
    public static string From(RouteRow route) => route.Kind == RouteRow.PrefixRedirect ? RouteRow.Join(route.Path, "*") : route.Path;

    /// <summary>The address a redirect entry is from as a request for it is read, so decoded; null when it isn't a path.</summary>
    public static string? From(Routing.RedirectSource source) => source is { Prefix: true, Path: { } path } ? RouteRow.Join(path, "*") : source.Path;

    public static RedirectItem Item(RouteRow history, Targets targets) => new(RedirectOrigins.Moved, From(history), history.Locale, history.Status ?? 301, targets.Of(history))
    {
        MovedAt = history.CreatedAt, ExpiresAt = history.ExpiresAt,
    };

    /// <summary>Redirect entries as items: who edited each last, who has it open, and what a limited reader may do with it.</summary>
    public static async ValueTask<IReadOnlyList<RedirectItem>> ItemsAsync(OperationContext ctx, IReadOnlyList<Written> redirects, Targets targets, CancellationToken ct)
    {
        if (redirects.Count == 0)
        {
            return [];
        }
        var names = await ActorNames.LoadAsync(ctx, redirects.Select(r => r.Row.LastEditBy.Id), ct).ConfigureAwait(false);
        var leases = await EditLeases.LoadAsync(ctx, [.. redirects.Select(r => r.Row.Id)], ct).ConfigureAwait(false);
        var chains = new Dictionary<Guid, IReadOnlyList<Guid>>();
        var items = new List<RedirectItem>();
        foreach (var redirect in redirects)
        {
            items.Add(new RedirectItem(RedirectOrigins.Manual, redirect.From, redirect.Source.Locale, redirect.Status, targets.Of(redirect))
            {
                Entry = FindEntriesHandler.Summarize(ctx, redirect.Shown, FindEntriesHandler.SummaryLocale(ctx, redirect.Shown), []) with
                {
                    Layer = redirect.Shared ? FindEntriesHandler.SharedLayerName : null,
                    LastEdit = new EntryEdit(redirect.Row.LastEditAt, names.View(redirect.Row.LastEditBy)),
                    ScheduledAt = redirect.Row.ScheduledAt,
                    Deleted = redirect.Shown.Entry.Lifecycle == "active" ? null : true,
                    Leases = [.. leases[redirect.Row.Id]],
                },
                Rights = await EntryLimits.RightsAsync(ctx, redirect.InLayer, null, ct, chains).ConfigureAwait(false),
            });
        }
        return items;
    }
}

/// <summary>
/// redirects.list (docs/spec/06-api.md#redirects): the redirect entries by address (entries.find's walk by title, which a redirect's
/// <c>from</c> is), then route history by locale and path. What a text is looked for in is what the answer shows, so it is
/// compared here, over at most <see cref="Budget"/> redirects per page.
/// </summary>
internal sealed class ListRedirectsHandler(IUrlSites? hosts = null) : IOperationHandler<ListRedirects, RedirectList>
{
    /// <summary>How many redirects a page with <c>q</c> looks through before it answers with what it has.</summary>
    internal const int Budget = 1000;

    private const int Chunk = 200;

    public async ValueTask<RedirectList> Handle(ListRedirects op, OperationContext ctx, CancellationToken ct)
    {
        var site = RedirectReads.SiteOf(ctx, op.Site);
        if (op.Changeset is { } changeset)
        {
            await ChangesetRules.GetAsync(ctx, changeset, ct).ConfigureAwait(false);
        }
        var limit = op.Limit ?? 50;
        var texts = Texts(site, op.Q);
        var type = RedirectReads.TypeOf(ctx.Schema);
        var history = op.Origin != RedirectOrigins.Manual && op.Status is null && op.EditedBy is null;
        var position = Position.Decode(op.Cursor, op.Origin != RedirectOrigins.Moved, history);
        var manual = position?.Moved is null && op.Origin != RedirectOrigins.Moved && type is not null;

        var entries = new List<RedirectReads.Written>();
        var entryTargets = new List<Guid>();
        var moved = new List<RouteRow>();
        var (found, scanned) = (0, 0);
        string? next = null;
        // An entry's address is looked in as it was written and as a request for it is read.
        bool Matches(string? from, string? read, RedirectDestination? to) => texts.Count == 0
            || texts.Any(t => new[] { from, read, to?.Title, to?.Url }.Any(v => v?.Contains(t, StringComparison.OrdinalIgnoreCase) == true));

        while (next is null && (manual || history))
        {
            // One more than the page, to know whether there is one; with a text, a chunk at a time.
            var want = texts.Count == 0 ? limit + 1 - found : Chunk;
            var read = 0;
            if (manual)
            {
                var rows = await ctx.Content.FindEntriesAsync(RedirectReads.Query(ctx, type!, site, op.Changeset, want) with
                {
                    Deleted = op.Status == EntryFindStatuses.Deleted,
                    Status = op.Status is EntryFindStatuses.Deleted ? null : op.Status,
                    EditedBy = op.EditedBy?.Trim() is { } by ? by == "me" ? ctx.Actor.Id : by : null,
                    After = position?.Entry,
                }, ct).ConfigureAwait(false);
                read = rows.Count;
                var written = (await RedirectReads.ReadAsync(ctx, type!, site, op.Changeset, rows, ct).ConfigureAwait(false)).ToDictionary(w => w.Row.Id);
                var targets = texts.Count == 0 ? null : await RedirectReads.Targets.LoadAsync(ctx, site, op.Changeset, written.Values.Select(w => w.Target).OfType<Guid>(), ct).ConfigureAwait(false);
                foreach (var row in rows)
                {
                    if (written.TryGetValue(row.Id, out var redirect) && (targets is null || Matches(redirect.From, RedirectReads.From(redirect.Source), targets.Of(redirect))))
                    {
                        if (found == limit)
                        {
                            next = position!.Encode();
                            break;
                        }
                        entries.Add(redirect);
                        found++;
                    }
                    position = new Position(new EntryFindPosition(null, row.TitleKey ?? "", row.Id), null);
                }
                if (next is null && read < want)
                {
                    manual = false;
                    position = null;
                    continue;
                }
            }
            else
            {
                var rows = await ctx.Content.GetHistoryRedirectsAsync(site.Id, position?.Moved, want, ctx.Now, ct).ConfigureAwait(false);
                read = rows.Count;
                var targets = texts.Count == 0 ? null : await RedirectReads.Targets.LoadAsync(ctx, site, op.Changeset, rows.Select(r => r.EntryId), ct).ConfigureAwait(false);
                foreach (var row in rows)
                {
                    if (targets is null || Matches(RedirectReads.From(row), null, targets.Of(row)))
                    {
                        if (found == limit)
                        {
                            // The entries end where history begins.
                            next = (position ?? Position.StartOfMoved).Encode();
                            break;
                        }
                        moved.Add(row);
                        found++;
                    }
                    position = new Position(null, new HistoryRedirectPosition(row.Locale, row.Path, row.Id!.Value));
                }
                history = read == want;
            }
            scanned += read;
            if (next is null && texts.Count > 0 && scanned >= Budget && (manual || history))
            {
                next = position!.Encode();
            }
        }

        var shown = await RedirectReads.Targets.LoadAsync(ctx, site, op.Changeset, entries.Select(e => e.Target).OfType<Guid>().Concat(moved.Select(r => r.EntryId)), ct).ConfigureAwait(false);
        return new RedirectList(site.Id, op.Changeset,
            [.. await RedirectReads.ItemsAsync(ctx, entries, shown, ct).ConfigureAwait(false), .. moved.Select(r => RedirectReads.Item(r, shown))], next);
    }

    /// <summary>What <c>q</c> looks for: the text, and for an address the path a request for it is matched on (a URL's, when it is on the site).</summary>
    private List<string> Texts(SiteDefinition site, string? q)
    {
        if (q?.Trim() is not { Length: > 0 } text)
        {
            return [];
        }
        var path = text.StartsWith('/') ? RequestedPath.AsGiven(text).Path
            : RedirectReads.IsUrl(text) && RequestUrl.TryParse(text, out var url) && (hosts?.Configured != true || hosts.Match(url)?.Site.Id == site.Id) ? RequestedPath.OfUrl(url).Path : null;
        return path is null || path == text ? [text] : [text, path];
    }

    /// <summary>A place in the list: among the entries, or in history. Its text is base64url of a JSON array.</summary>
    private sealed record Position(EntryFindPosition? Entry, HistoryRedirectPosition? Moved)
    {
        public static readonly Position StartOfMoved = new(null, new HistoryRedirectPosition("", "", Guid.Empty));

        public string Encode() => Convert.ToBase64String(Encoding.UTF8.GetBytes((Moved is { } m
            ? new JsonArray("moved", m.Locale, m.Path, m.Id.ToString("N"))
            : new JsonArray("manual", Entry!.Title, Entry.Id.ToString("N"))).ToJsonString())).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        public static Position? Decode(string? cursor, bool manual, bool history)
        {
            if (cursor is null)
            {
                return null;
            }
            try
            {
                var base64 = cursor.Replace('-', '+').Replace('_', '/');
                var bytes = Convert.FromBase64String(base64.PadRight(base64.Length + ((4 - (base64.Length % 4)) % 4), '='));
                var json = RequestJson.Parse(Encoding.UTF8.GetString(bytes));
                if (json is JsonArray parts && parts.Any(p => ((string?)p)?.Contains('\0') == true))
                {
                    // Postgres takes no U+0000 in a text.
                    throw new FormatException();
                }
                return json switch
                {
                    JsonArray { Count: 3 } a when manual && (string?)a[0] == "manual"
                        && ((string?)a[1] is { Length: 0 } || ((string?)a[1] is { } key && SortKeys.IsKey(key)))
                        => new Position(new EntryFindPosition(null, (string?)a[1] ?? "", Guid.ParseExact((string)a[2]!, "N")), null),
                    JsonArray { Count: 4 } a when history && (string?)a[0] == "moved" => new Position(null, new HistoryRedirectPosition((string)a[1]!, (string)a[2]!, Guid.ParseExact((string)a[3]!, "N"))),
                    _ => throw new FormatException(),
                };
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException or JsonException or ProblemException)
            {
                throw Fail.Usage(UsageReason.BadCursor, "'cursor' isn't a cursor redirects.list gave out for this list.", "Pass the 'next' of the previous page, unchanged, with the same input otherwise.",
                    [new ProblemError("/cursor", "badCursor", "not a cursor of this list")]);
            }
        }
    }
}

/// <summary>
/// redirects.check (docs/spec/06-api.md#redirects): asks the query engine what answers at the address, as a visitor who isn't signed in is
/// answered (<see cref="QueryEngine.AnswersAsync"/>), and again where that sends the visitor. No rule of its own about which
/// redirect applies.
/// </summary>
internal sealed class CheckAddressHandler(ReadScopes scopes, QueryEngine engine, IUrlSites? hosts = null) : IOperationHandler<CheckAddress, AddressCheck>
{
    private sealed record Stop(AddressStep Step, AddressAnswer? Answer);

    public async ValueTask<AddressCheck> Handle(CheckAddress op, OperationContext ctx, CancellationToken ct)
    {
        if (op.Changeset is { } changeset)
        {
            await ChangesetRules.GetAsync(ctx, changeset, ct).ConfigureAwait(false);
        }
        var stops = new List<Stop>();
        var (site, at, locale) = Start(op, ctx, stops);
        var scope = await scopes.CreateAsync(new ReadRequest { Site = site.Id }, ct).ConfigureAwait(false) with { View = ctx.View };
        var seen = new HashSet<(string Locale, string Path)>();
        string? outcome = null;
        while (outcome is null)
        {
            var answer = await engine.AnswersAsync(scope, at, locale, ctx.Now, ct).ConfigureAwait(false);
            var step = new AddressStep(answer.Path ?? at.Path, answer.Locale);
            if (!seen.Add((step.Locale!, step.Address)) || seen.Count > CheckAddress.MaxRedirects + 1)
            {
                stops.Add(new Stop(step, null));
                outcome = AddressOutcomes.Loop;
                break;
            }
            if (answer.Route is { } route && answer.Page is null)
            {
                step = step with
                {
                    Redirect = new AddressRedirect(
                        answer.LetterCase ? RedirectOrigins.LetterCase
                            : route.Kind == RouteRow.Fallback ? RedirectOrigins.Fallback
                            : route.FromHistory ? RedirectOrigins.Moved : RedirectOrigins.Manual,
                        RedirectReads.From(route), answer.Location is null ? route.Status ?? 301 : answer.Status, answer.Location)
                    {
                        MovedAt = !answer.LetterCase && route.FromHistory ? route.CreatedAt : null,
                        ExpiresAt = !answer.LetterCase && route.FromHistory ? route.ExpiresAt : null,
                    },
                };
            }
            stops.Add(new Stop(step, answer));
            if (answer.Location is not { } location)
            {
                outcome = answer.Page is not null ? AddressOutcomes.Page : answer.Gone ? AddressOutcomes.Gone : AddressOutcomes.Nothing;
            }
            else if (at.Follow(location) is { Host: RequestedPath.OwnHost } here)
            {
                at = RequestedPath.OfUrl(here);
                locale = site.PathsNameLocale ? null : answer.LocationLocale ?? answer.Locale;
            }
            else if (at.Follow(location) is { } url && OnSite(site, url) is { } match)
            {
                (at, locale) = (RequestedPath.OfUrl(url), match.Locale);
                AddAlias(stops, site, match, url);
            }
            else
            {
                stops.Add(new Stop(new AddressStep(location, null), null));
                outcome = AddressOutcomes.Elsewhere;
            }
        }
        return new AddressCheck(site.Id, outcome, await StepsAsync(op, ctx, scope, stops, ct).ConfigureAwait(false));
    }

    /// <summary>The site, path and locale asked about; a URL's host names the site, and an alias of it is the first step.</summary>
    private (SiteDefinition Site, RequestedPath Path, string? Locale) Start(CheckAddress op, OperationContext ctx, List<Stop> stops)
    {
        var text = op.Address.Trim();
        RequestUrl.TryParse(text, out var url);
        if (!text.StartsWith('/') && url is not null && hosts?.Configured == true)
        {
            // A site the actor doesn't read isn't there (docs/spec/09-security.md#grant-limits-m21).
            var match = hosts.Match(url) is { } found && ctx.Actor.ReadsSite(found.Site.Id) && (found.Site.PathsNameLocale || found.Locale is not null) ? found
                : throw Fail.NotFound(NotFoundReason.Host, $"No site served here has the host '{url.Authority}' as its origin or an alias.",
                    "Check the path alone, with its site, or configure the site's origin or aliases (Aronia:Sites:{site}:Origin, :Aliases).");
            if (op.Site is { } named && RedirectReads.SiteOf(ctx, named).Id != match.Site.Id)
            {
                throw Fail.Usage(UsageReason.BadInput, $"'{url.Authority}' is the site '{match.Site.Id}', not '{named}'.", $"Check the URL with site '{match.Site.Id}', or leave the site out.",
                    [new ProblemError("/address", "badInput", $"an address of the site '{match.Site.Id}'")]);
            }
            if (op.Locale is { } other && match.Locale is { } own && other != own)
            {
                throw BadLocale($"The URL is in '{own}', not '{other}'.", "Leave the locale out with a full URL.");
            }
            AddAlias(stops, match.Site, match, url);
            return (match.Site, RequestedPath.OfUrl(url), match.Locale);
        }
        var site = RedirectReads.SiteOf(ctx, op.Site);
        var path = url is not null && !text.StartsWith('/') ? RequestedPath.OfUrl(url) : RequestedPath.AsGiven(text);
        if (op.Locale is { } locale && !site.Locales.Contains(locale))
        {
            throw BadLocale($"The site '{site.Id}' has no locale '{locale}'.", $"Its locales are: {string.Join(", ", site.Locales)}.");
        }
        if (!site.PathsNameLocale)
        {
            return (site, path, op.Locale ?? throw Fail.Usage(UsageReason.MissingLocale, $"'{site.Id}' serves each locale on its own host, so a path doesn't say its locale: name it.",
                $"The locales are: {string.Join(", ", site.Locales)}.", [new ProblemError("/locale", "missingLocale", "missing")]));
        }
        if (op.Locale is { } given && path.Normalized is { } normalized && site.LocaleOfPath(normalized) is var said && said != given)
        {
            throw BadLocale($"'{text}' is a path in '{said}' on '{site.Id}' (its locale prefix says so), not in '{given}'.", "Leave the locale out: the path says it.");
        }
        return (site, path, null);

        static ProblemException BadLocale(string message, string hint) => Fail.Usage(UsageReason.BadInput, message, hint, [new ProblemError("/locale", "badInput", "not the address's locale")]);
    }

    /// <summary>The host of a redirect's location, when it is one of the site's own and says its locale. Without configured origins every other host is another site.</summary>
    private SiteMatch? OnSite(SiteDefinition site, Uri url) =>
        url.Scheme is "http" or "https" && hosts?.Configured == true && hosts.Match(url) is { } match && match.Site.Id == site.Id && (site.PathsNameLocale || match.Locale is not null) ? match : null;

    private void AddAlias(List<Stop> stops, SiteDefinition site, SiteMatch match, Uri url)
    {
        if (match.Alias && hosts!.AddressOf(site.Id) is var address && (match.Locale is { } locale ? address.OriginOf(locale) : address.Origin) is { } origin)
        {
            stops.Add(new Stop(new AddressStep(url.GetLeftPart(UriPartial.Path), match.Locale)
            {
                Redirect = new AddressRedirect(RedirectOrigins.Alias, url.GetLeftPart(UriPartial.Authority), 308, origin + RequestedPath.PathAndQuery(url)),
            }, null));
        }
    }

    /// <summary>The steps with their pages' titles, their redirect entries' summaries and what is waiting to be published at each.</summary>
    private async ValueTask<IReadOnlyList<AddressStep>> StepsAsync(CheckAddress op, OperationContext ctx, ReadScope scope, List<Stop> stops, CancellationToken ct)
    {
        var site = scope.Site;
        var type = RedirectReads.TypeOf(ctx.Schema);
        var waiting = type is null ? [] : await WaitingAsync(ctx, type, scope, op.Changeset, stops, ct).ConfigureAwait(false);
        var held = waiting.Values.DistinctBy(w => w.Row.Id).ToList();
        var targets = await RedirectReads.Targets.LoadAsync(ctx, site, op.Changeset,
            stops.Select(s => s.Answer?.Page?.EntryId).OfType<Guid>().Concat(held.Select(w => w.Target).OfType<Guid>()), ct).ConfigureAwait(false);
        var items = (await RedirectReads.ItemsAsync(ctx, held, targets, ct).ConfigureAwait(false)).ToDictionary(i => i.Entry!.Id);
        var entries = await SummariesAsync(ctx, op.Changeset, [.. stops.Select(s => s.Answer?.Route?.SourceEntryId).OfType<Guid>().Distinct()], ct).ConfigureAwait(false);
        return [.. stops.Select((stop, i) => stop.Step with
        {
            Redirect = stop.Step.Redirect is { } redirect && stop.Answer?.Route?.SourceEntryId is { } source ? redirect with { Entry = entries.GetValueOrDefault(source) } : stop.Step.Redirect,
            Page = stop.Answer?.Page is { } page && targets.Of(page.EntryId) is var (pageType, title)
                ? new AddressPage(page.EntryId, pageType, title, page.Path, page.Locale, VisibilityRule.Parse(stop.Answer.Visibility ?? Reader.PublicVisibility).Requirements) : null,
            Waiting = waiting.TryGetValue(i, out var draft) ? items.GetValueOrDefault(draft.Row.Id) : null,
        })];
    }

    private static async ValueTask<IReadOnlyDictionary<Guid, EntrySummary>> SummariesAsync(OperationContext ctx, Guid? layer, IReadOnlyList<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return new Dictionary<Guid, EntrySummary>();
        }
        var loaded = (await EntryLoader.SummaryInputsAsync(ctx, ids, ct).ConfigureAwait(false)).ToDictionary(i => i.Key, i => FindEntriesHandler.LoadForSummary(ctx, i.Value, layer).Loaded);
        var edits = loaded.ToDictionary(l => l.Key, l => LastEdit(l.Value));
        var names = await ActorNames.LoadAsync(ctx, edits.Values.Select(e => e.By.Id), ct).ConfigureAwait(false);
        return loaded.ToDictionary(l => l.Key, l => FindEntriesHandler.Summarize(ctx, l.Value, FindEntriesHandler.SummaryLocale(ctx, l.Value), []) with
        {
            LastEdit = new EntryEdit(edits[l.Key].At, names.View(edits[l.Key].By)),
        });

        static (DateTimeOffset At, ActorRef By) LastEdit(LoadedEntry entry) => entry.AllParts
            .SelectMany(p => new (DateTimeOffset, ActorRef)?[] { p.Draft is { } d ? (d.UpdatedAt, d.UpdatedBy) : null, p.Published is { } v ? (v.CreatedAt, v.Actor) : null })
            .Where(e => e is not null).Select(e => e!.Value).OrderByDescending(e => e.Item1).FirstOrDefault((entry.Entry.CreatedAt, entry.Entry.CreatedBy));
    }

    /// <summary>
    /// By step, the unpublished redirect entry that would answer there: one from the address itself, else the longest prefix, unless
    /// something that comes before it answers already: a page before every redirect, a redirect from the address before a prefix. Where a
    /// page answers, a changeset's redirect from the address itself waits only if the changeset takes the page away: its preview says so. They are found by what
    /// their <c>from</c> can be written as, and judged by how publishing reads it.
    /// </summary>
    private async ValueTask<Dictionary<int, RedirectReads.Written>> WaitingAsync(OperationContext ctx, ContentTypeSchema type, ReadScope scope, Guid? layer, List<Stop> stops, CancellationToken ct)
    {
        static bool AtPage(AddressAnswer answer) => answer.Route is { Kind: RouteRow.Canonical or RouteRow.Fallback };
        var site = scope.Site;
        var asked = stops.Select((s, i) => (Index: i, s.Answer)).Where(s => s.Answer is { Path: not null } answer && (layer is not null || !AtPage(answer))).ToList();
        var patterns = asked.SelectMany(s => Spellings(s.Answer!.Path!)).Distinct(StringComparer.Ordinal).Select(FindEntriesHandler.Escape).ToList();
        var found = new List<RedirectReads.Written>();
        foreach (var status in patterns.Count == 0 ? [] : new[] { EntryFindStatuses.Draft, EntryFindStatuses.Changed })
        {
            var rows = await ctx.Content.FindEntriesAsync(RedirectReads.Query(ctx, type, site, layer, 200) with { Status = status, TitlePatterns = patterns }, ct).ConfigureAwait(false);
            found.AddRange(await RedirectReads.ReadAsync(ctx, type, site, layer, rows, ct).ConfigureAwait(false));
        }
        var waiting = new Dictionary<int, RedirectReads.Written>();
        foreach (var (index, answer) in asked)
        {
            var here = found.Where(f => f.Source.Problem is null && f.Source.Locale == answer!.Locale).ToList();
            var above = RoutePaths.Prefixes(answer!.Path!);
            var least = answer.Route switch { null => 0, { Kind: RouteRow.PrefixRedirect } route => route.Path.Length, _ => int.MaxValue };
            if ((here.FirstOrDefault(f => !f.Source.Prefix && f.Source.Path == answer.Path)
                ?? here.Where(f => f.Source.Prefix && f.Source.Path!.Length >= least && above.Contains(f.Source.Path)).MaxBy(f => f.Source.Path!.Length)) is { } first
                && (!AtPage(answer) || await TakenAwayAsync(layer!.Value, answer).ConfigureAwait(false)))
            {
                waiting[index] = first;
            }
        }
        return waiting;

        async ValueTask<bool> TakenAwayAsync(Guid changeset, AddressAnswer page)
        {
            var preview = scope with { Source = new StackSource([changeset]), Reader = Reader.Preview, Preview = true };
            return !AtPage(await engine.AnswersAsync(preview, RequestedPath.OfServer(page.Path!, null), site.PathsNameLocale ? null : page.Locale, ctx.Now, ct).ConfigureAwait(false));
        }
    }

    private const int MostSegments = 50;

    /// <summary>
    /// What a redirect that answers at a path may have as its <c>from</c>: the path or a prefix of it, decoded or as a URL has it. Prefixes of
    /// more than <see cref="MostSegments"/> segments aren't looked for: each costs a comparison with every unpublished redirect.
    /// </summary>
    private static IEnumerable<string> Spellings(string path)
    {
        static IEnumerable<string> Both(string path) => new[] { path, RequestedPath.OfServer(path, null).Written }.Distinct();
        return Both(path).SelectMany(p => new[] { p, p + "/" }).Concat(RoutePaths.Prefixes(path).Where(p => p != "/").OrderBy(p => p.Length).Take(MostSegments).SelectMany(Both).Select(p => p + "/*"));
    }
}
