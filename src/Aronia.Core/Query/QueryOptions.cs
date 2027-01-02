using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Problems;

namespace Aronia.Query;

/// <summary>Query API settings (<c>Aronia:Query</c>) and cache settings (<c>Aronia:Cache</c>).</summary>
public sealed class QueryOptions
{
    /// <summary>A listing's default page size (06: 50).</summary>
    public int DefaultLimit { get; set; } = 50;

    /// <summary>A listing's largest page size (06: 500).</summary>
    public int MaxLimit { get; set; } = 500;

    /// <summary>The default <see cref="MaxOffset"/>.</summary>
    public const int DefaultMaxOffset = 10_000;

    /// <summary>
    /// The most entries a listing or a search may skip (<c>Aronia:Query:MaxOffset</c>, default 10 000; zero allows only 0, turning offset off).
    /// More is <c>usage</c>/<c>badInput</c>, from REST, a batch, GraphQL and typed reads alike.
    /// </summary>
    public int MaxOffset { get; set; } = DefaultMaxOffset;

    /// <summary>The default <see cref="MaxWhereTerms"/>.</summary>
    public const int DefaultMaxWhereTerms = 1_000;

    /// <summary>
    /// The most terms a <c>where</c> may have (<c>Aronia:Query:MaxWhereTerms</c>, default 1 000): its conditions, the
    /// <c>and</c>/<c>or</c>/<c>not</c> holding them and the values of <c>in</c>, <c>nin</c> and <c>contains</c>. More is
    /// <c>usage</c>/<c>tooComplex</c>, from REST, a batch or GraphQL alike.
    /// </summary>
    public int MaxWhereTerms { get; set; } = DefaultMaxWhereTerms;

    /// <summary>The default <see cref="CostBudget"/>.</summary>
    public const int DefaultCostBudget = 20_000;

    /// <summary>
    /// The most work one request may ask for (<c>Aronia:Query:CostBudget</c>, default 20 000), estimated before anything is
    /// read (<see cref="QueryCost"/>): the entries each query may return times what each expands (1, plus each expanded
    /// reference's own cost, times 10 in a list), and a fixed weight for counts, searches and trees. A batch's sub-queries, and a
    /// GraphQL operation's root fields, share one budget. More is <c>usage</c>/<c>tooComplex</c>, from REST, a batch or GraphQL alike.
    /// </summary>
    public int CostBudget { get; set; } = DefaultCostBudget;

    /// <summary>
    /// The largest request body the Query API reads (<c>Aronia:Query:MaxRequestBytes</c>, default 64 KiB): a batch or a
    /// GraphQL request sent as a POST. More is <c>usage</c>/<c>tooComplex</c> before it is parsed.
    /// </summary>
    public int MaxRequestBytes { get; set; } = 64 * 1024;

    /// <summary>
    /// The secret cursors are sealed with (encrypted and authenticated), the same on every replica. Unset, a random key made once and kept in
    /// the system schema (<c>system_keys</c>) is used, which every replica shares.
    /// </summary>
    public string? CursorKey { get; set; }

    /// <summary>
    /// Sites whose published content needs a read token (<c>Aronia:Query:PrivateSites</c>). Every other site is public:
    /// a request without a token sees its <c>public</c> entries.
    /// </summary>
    public string[] PrivateSites { get; set; } = [];

    /// <summary>The most preview streams (<c>GET /preview/stream</c>) open at once for one preview token on a replica (<c>Aronia:Query:PreviewStreamsPerToken</c>, default 4).</summary>
    public int PreviewStreamsPerToken { get; set; } = 4;

    /// <summary>The most preview streams open at once on a replica for the preview tokens one person made, all together (<c>Aronia:Query:PreviewStreamsPerPerson</c>, default 20).</summary>
    public int PreviewStreamsPerPerson { get; set; } = 20;

    /// <summary>The most preview streams open at once on a replica (<c>Aronia:Query:PreviewStreams</c>, default 200).</summary>
    public int PreviewStreams { get; set; } = 200;

    /// <summary>The default <see cref="StatementTimeout"/>.</summary>
    public static readonly TimeSpan DefaultStatementTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The longest a Query API statement may run (<c>Aronia:Query:StatementTimeout</c>, default 5 seconds; zero turns it
    /// off). A read that takes longer fails with <c>unavailable</c> (<c>queryTimeout</c>) instead of holding a pooled
    /// connection.
    /// </summary>
    public TimeSpan StatementTimeout { get; set; } = DefaultStatementTimeout;

    /// <summary>The default <see cref="ExactSearchTimeout"/>.</summary>
    public static readonly TimeSpan DefaultExactSearchTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long a vector search's exact ranking may take (<c>Aronia:Query:ExactSearchTimeout</c>, default 1 second): at
    /// most this, or what is left of <see cref="StatementTimeout"/> if that is less. It covers every search whose
    /// approximate scan comes back short or groups its chunks into fewer documents than wanted while more matching
    /// chunks exist. When it runs out, the search returns what the approximate HNSW scan found (for hybrid, fused with
    /// full text), uncached, with a warning (docs/spec/06-api.md#preview-stacks-batch-and-search). Zero never ranks exactly: those searches are
    /// answered that way too.
    /// </summary>
    public TimeSpan ExactSearchTimeout { get; set; } = DefaultExactSearchTimeout;

    /// <summary>The default <see cref="MaxExpandedSize"/>.</summary>
    public const int DefaultMaxExpandedSize = 16_000_000;

    /// <summary>
    /// The most JSON that references and shared components may bring into one answer (<c>Aronia:Query:MaxExpandedSize</c>, in
    /// characters, default 16 000 000), counted while they are expanded (<see cref="ExpansionBudget"/>). A listing's items, a batch's
    /// sub-queries and a GraphQL operation's root fields share it. More is <c>usage</c>/<c>tooComplex</c>, never a shorter answer.
    /// </summary>
    public int MaxExpandedSize { get; set; } = DefaultMaxExpandedSize;

    /// <summary>The default <see cref="OverlayLimit"/>.</summary>
    public const int DefaultOverlayLimit = 200;

    /// <summary>
    /// How many overlapping entries a preview stack merges per request (<c>Aronia:Query:OverlayLimit</c>, default 200;
    /// ADR 0013). Above it the rest read as their highest layer has them, and the response says so (a warning in
    /// <c>meta</c>, the <c>Aronia-Overlay</c> header), so a large stack's preview degrades instead of slowing down.
    /// </summary>
    public int OverlayLimit { get; set; } = DefaultOverlayLimit;

    /// <summary>The default <see cref="TreeBudget"/>.</summary>
    public const int DefaultTreeBudget = 2_000;

    /// <summary>
    /// A tree page's work budget (<c>Aronia:Query:TreeBudget</c>, default 2 000): how many pages hidden from the reader
    /// the walk may step over before the page ends (short, with <c>next</c> set). With the item limit it bounds what one
    /// page of the tree costs, whatever the tree's shape (docs/spec/06-api.md#trees).
    /// </summary>
    public int TreeBudget { get; set; } = DefaultTreeBudget;

    /// <summary>How many of a batch's sub-queries run at once (<c>Aronia:Query:BatchConcurrency</c>, default 4).</summary>
    public int BatchConcurrency { get; set; } = 4;

    /// <summary>The most cache tags a response carries before they are replaced by <c>s:{site}</c> and <c>x:{site}</c> (<c>Aronia:Cache:MaxTags</c>, default 200).</summary>
    public int MaxTags { get; set; } = 200;

    /// <summary>The response header carrying cache tags (<c>Aronia:Cache:TagHeader</c>; <c>Cache-Tag</c>, or <c>Surrogate-Key</c> for Fastly).</summary>
    public string TagHeader { get; set; } = "Cache-Tag";

    /// <summary>The <c>s-maxage</c> of public responses, in seconds (default 60).</summary>
    public int SharedMaxAge { get; set; } = 60;

    /// <summary>The <c>stale-while-revalidate</c> of public responses, in seconds (default 300).</summary>
    public int StaleWhileRevalidate { get; set; } = 300;

    /// <summary>
    /// Applies the tag budget: tags beyond <see cref="MaxTags"/> are replaced by the site's catch-all tag
    /// <c>s:{site}</c> and its budget tag <c>x:{site}</c>, because CDN header limits (about 16 KB) would otherwise
    /// truncate them. Every publish that can change a site's published content emits <c>x:{site}</c>.
    /// Each tag comes once, in ordinal order: what reads collect comes in the order of the rows and of the reads that ended
    /// first, and the tags are in the body that an ETag is made from. The tags of every answer go through here (a file's one tag aside).
    /// </summary>
    public IReadOnlyList<string> Budget(IEnumerable<string> tags, string siteId) => Budget(tags, [siteId]);

    /// <summary>The budget for a response over several sites (a batch): over it, each site's catch-all and budget tags.</summary>
    public IReadOnlyList<string> Budget(IEnumerable<string> tags, IReadOnlyCollection<string> siteIds)
    {
        var distinct = new HashSet<string>(tags, StringComparer.Ordinal);
        if (distinct.Count > MaxTags)
        {
            distinct = new HashSet<string>(siteIds.SelectMany(s => new[] { $"s:{s}", $"x:{s}" }), StringComparer.Ordinal);
        }
        var ordered = new string[distinct.Count];
        distinct.CopyTo(ordered);
        Array.Sort(ordered, StringComparer.Ordinal);
        return ordered;
    }
}

/// <summary>
/// Opaque, sealed keyset cursors (<see cref="CursorSeal"/>): the last row's sort values and id, bound to the query they came from (site, locale,
/// types, where and sort), so a cursor sent with another query is <c>usage</c>/<c>badCursor</c>.
/// </summary>
public static class QueryCursor
{
    public static string Encode(KeysetPosition position, string fingerprint, byte[] key)
    {
        var payload = new JsonObject
        {
            ["v"] = new JsonArray([.. position.Values.Select(v => (JsonNode?)JsonValue.Create(v))]),
            ["id"] = position.EntryId.ToString(),
            ["q"] = fingerprint,
        };
        return CursorSeal.Seal(Encoding.UTF8.GetBytes(payload.ToJsonString()), key);
    }

    /// <summary>Whether a cursor is one of the query with this fingerprint.</summary>
    public static bool Matches(string cursor, string fingerprint, byte[] key)
    {
        try
        {
            return CursorSeal.Open(cursor, key) is { } body && (string?)JsonNode.Parse(body)?["q"] == fingerprint;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    public static KeysetPosition Decode(string cursor, string fingerprint, byte[] key, int keys, Func<int, string?, bool>? fits = null)
    {
        try
        {
            var body = CursorSeal.Open(cursor, key) ?? throw Bad("it isn't one this server issued");
            var payload = JsonNode.Parse(body)!.AsObject();
            if ((string?)payload["q"] != fingerprint)
            {
                throw Bad("it belongs to another query");
            }
            var values = payload["v"]!.AsArray().Select(v => (string?)v).ToList();
            if (values.Count != keys)
            {
                throw Bad("it belongs to another sort");
            }
            if (fits is not null && values.Select((v, i) => fits(i, v)).Any(ok => !ok))
            {
                throw Bad("its values don't fit the query");
            }
            return new KeysetPosition(values, Guid.Parse((string)payload["id"]!));
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentOutOfRangeException or InvalidOperationException or NullReferenceException)
        {
            throw Bad("it doesn't parse");
        }
    }

    /// <summary>
    /// A <c>where</c> as a cursor's fingerprint sees it: objects with their keys sorted (recursively), arrays in order, so the
    /// same filter written with its keys in another order (REST's query string, a GraphQL literal, GraphQL variables) is
    /// the same query and its cursors carry over.
    /// </summary>
    public static string? CanonicalWhere(JsonNode? where)
    {
        if (where is null)
        {
            return null;
        }
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            Write(writer, where);
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);

        static void Write(Utf8JsonWriter writer, JsonNode? node)
        {
            switch (node)
            {
                case null:
                    writer.WriteNullValue();
                    break;
                case JsonObject obj:
                    writer.WriteStartObject();
                    foreach (var (name, value) in obj.OrderBy(p => p.Key, StringComparer.Ordinal))
                    {
                        writer.WritePropertyName(name);
                        Write(writer, value);
                    }
                    writer.WriteEndObject();
                    break;
                case JsonArray array:
                    writer.WriteStartArray();
                    foreach (var item in array)
                    {
                        Write(writer, item);
                    }
                    writer.WriteEndArray();
                    break;
                default:
                    node.WriteTo(writer);
                    break;
            }
        }
    }

    /// <summary>A short hash of what a cursor is bound to.</summary>
    public static string Fingerprint(params string?[] parts)
    {
        var buffer = new ArrayBufferWriter<byte>(64);
        for (var i = 0; i < parts.Length; i++)
        {
            if (i > 0)
            {
                buffer.GetSpan(1)[0] = (byte)'\n';
                buffer.Advance(1);
            }
            if (parts[i] is { Length: > 0 } part)
            {
                var count = Encoding.UTF8.GetByteCount(part);
                var span = buffer.GetSpan(count);
                Encoding.UTF8.GetBytes(part, span);
                buffer.Advance(count);
            }
        }
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(buffer.WrittenSpan, hash);
        return Convert.ToHexStringLower(hash[..12]);
    }

    private static ProblemException Bad(string why) =>
        Fail.Usage(UsageReason.BadCursor, $"The cursor can't be used: {why}.", "Send back the next value of the previous page unchanged, with the same query.",
            [new ProblemError("/cursor", "badCursor", why)]);
}

/// <summary><c>Aronia:Preview</c>: how the Query API serves preview reads.</summary>
public sealed class PreviewOptions
{
    /// <summary>
    /// Whether a preview read that sends <c>Aronia-Stega: 1</c> gets stega marks (docs/spec/07-frontend.md#stega), for
    /// the admin's preview pane. Default true; <c>false</c> ignores the header.
    /// </summary>
    public bool Stega { get; set; } = true;

    /// <summary>
    /// How long a stored version overlay (M24-B, ADR 0037) is kept after the last preview token made for it
    /// (<c>Aronia:Preview:OverlayRetention</c>, default 7 days; more than a preview token lives): <c>previews.pruneOverlays</c> removes it then.
    /// Never less than a preview token lives (24 hours): a shorter value counts as that (<see cref="OverlayRetentionUsed"/>), or the
    /// job would remove overlays live tokens read.
    /// </summary>
    public TimeSpan OverlayRetention { get; set; } = TimeSpan.FromDays(7);

    /// <summary>The retention the prune uses: <see cref="OverlayRetention"/>, at least the longest a preview token lives.</summary>
    public TimeSpan OverlayRetentionUsed =>
        OverlayRetention < Operations.Tokens.CreatePreviewTokenHandler.MaxLifetime ? Operations.Tokens.CreatePreviewTokenHandler.MaxLifetime : OverlayRetention;
}
