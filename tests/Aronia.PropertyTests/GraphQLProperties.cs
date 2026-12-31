using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using CsCheck;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.PropertyTests;

/// <summary>
/// REST and GraphQL are two syntaxes for one query engine (ADR 0017, step 6): random selections drawn from the test model
/// (fields of every kind, references as stubs or expanded, a reference declared with an interface, component unions,
/// plain objects and lists of them, per-type selections on a root of several types) with random where, sort and paging,
/// run as REST's <c>select</c> (a batch) and as a GraphQL document, return the same data, the same order, the same next
/// cursor and the same cache tags, over published content and over a preview stack. So do random counts by a field's
/// values, a field the reader doesn't get and a target they don't see included.
/// </summary>
public sealed class GraphQLProperties
{
    private static long Iterations => long.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_ITERATIONS"), out var n) ? Math.Max(10, n) : 40;

    private static string? Seed => Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED");

    // ---------------------------------------------------------------------------------------------------------------
    // Selections, as both syntaxes write them
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>A field selection.</summary>
    public abstract record Sel(string Name);

    /// <summary>A value served as it is stored (text, numbers, dates, enums, lists of them, JSON).</summary>
    public sealed record Scalar(string Name) : Sel(Name);

    /// <summary>Rich text: <c>name { json }</c> in GraphQL, the document in REST.</summary>
    public sealed record Rich(string Name) : Sel(Name);

    /// <summary>A reference (or a list of them) left a stub: its id, title and URL.</summary>
    public sealed record Stub(string Name, bool List) : Sel(Name);

    /// <summary>A reference (or a list) expanded, with a selection per type it may name.</summary>
    public sealed record Expand(string Name, bool List, (string Type, Sel[] Fields)[] PerType) : Sel(Name);

    /// <summary>Components, with a selection per component type.</summary>
    public sealed record Comps(string Name, (string Type, Sel[] Fields)[] PerType) : Sel(Name);

    /// <summary>A plain object, or a list of them.</summary>
    public sealed record Obj(string Name, bool List, Sel[] Fields) : Sel(Name);

    private static readonly Dictionary<string, string> TypeNames = new(StringComparer.Ordinal)
    {
        ["landingPage"] = "LandingPage", ["article"] = "Article", ["author"] = "Author", ["tag"] = "Tag", ["category"] = "Category", ["promo"] = "Promo", ["bigPromo"] = "BigPromo",
        ["faq"] = "Faq", ["faqItem"] = "FaqItem", ["hero"] = "Hero",
    };

    private static string TypeKey(string typeName) => TypeNames.Single(t => t.Value == typeName).Key;

    /// <summary>A non-empty, duplicate-free pick of what <paramref name="choices"/> offers.</summary>
    private static Gen<Sel[]> Pick(params Gen<Sel>[] choices) =>
        Gen.Int[1, choices.Length].SelectMany(count => Gen.Shuffle(Enumerable.Range(0, choices.Length).ToArray(), count))
            .SelectMany(picked => All(picked.Select(i => choices[i])).Select(sels => sels.DistinctBy(s => s.Name).ToArray()));

    private static Gen<Sel[]> All(IEnumerable<Gen<Sel>> gens) =>
        gens.Aggregate(Gen.Const(Array.Empty<Sel>()), (acc, gen) => acc.SelectMany(list => gen.Select(sel => (Sel[])[.. list, sel])));

    private static Gen<Sel> Const(Sel sel) => Gen.Const(sel);

    private static Gen<Sel[]> TagFields(int depth) => Pick(Const(new Scalar("label")),
        depth >= 2 ? Const(new Stub("parent", false)) : Gen.OneOf(Const(new Stub("parent", false)), Gen.Const((Sel)new Expand("parent", false, [("tag", [new Scalar("label")])]))));

    private static Gen<Sel[]> AuthorFields() => Pick(Const(new Scalar("name")), Const(new Scalar("bio")));

    private static Gen<Sel[]> CategoryFields() => Pick(Const(new Scalar("name")), Const(new Scalar("slug")), Const(new Scalar("title")));

    private static Gen<Sel[]> LandingFields() => Pick(
        Const(new Scalar("heading")), Const(new Scalar("summary")), Const(new Scalar("readingMinutes")), Const(new Scalar("views")), Const(new Scalar("rating")),
        Const(new Scalar("featured")), Const(new Scalar("publishedOn")), Const(new Scalar("opensAt")), Const(new Scalar("eventStart")), Const(new Scalar("price")),
        Const(new Scalar("status")), Const(new Scalar("keywords")), Const(new Scalar("scores")), Const(new Scalar("history")), Const(new Scalar("location")),
        Const(new Rich("body")),
        Gen.Select(Pick(Const(new Scalar("text"))), Pick(Const(new Scalar("text")), Const(new Scalar("wide"))), (promo, big) => (Sel)new Comps("promos", [("promo", promo), ("bigPromo", big)])),
        Gen.Select(Pick(Const(new Scalar("label"))), fields => (Sel)new Obj("links", true, fields)));

    private static Gen<Sel[]> ArticleFields(int depth) => Pick(
        Const(new Scalar("heading")), Const(new Scalar("summary")), Const(new Scalar("slug")), Const(new Scalar("publishedOn")), Const(new Rich("body")),
        // Fields with a visibility (M20-B): left out for an anonymous reader, the members' note shown in a preview.
        Const(new Scalar("memberNote")), Const(new Scalar("editorNote")),
        // Computed values, with and without one of their own.
        Const(new Scalar("memberNoteLine")), Const(new Scalar("editorNoteLine")), Const(new Scalar("seoLine")),
        depth >= 2 ? Const(new Stub("author", false)) : Gen.OneOf(Const(new Stub("author", false)), AuthorFields().Select(f => (Sel)new Expand("author", false, [("author", f)]))),
        depth >= 2 ? Const(new Stub("tags", true)) : Gen.OneOf(Const(new Stub("tags", true)), TagFields(depth + 1).Select(f => (Sel)new Expand("tags", true, [("tag", f)]))),
        // Ref<IPage>: GraphQL's interface Page, REST's per-type selection on the reference.
        depth >= 2 ? Const(new Stub("related", false)) : Gen.OneOf(Const(new Stub("related", false)),
            Gen.Select(Pick(Const(new Scalar("heading")), Const(new Scalar("summary"))), Pick(Const(new Scalar("heading")), Const(new Scalar("slug")), Const(new Scalar("memberNote"))),
                (landing, article) => (Sel)new Expand("related", false, [("landingPage", landing), ("article", article)]))),
        Gen.Select(Pick(Const(new Scalar("question")), Const(new Rich("answer"))), Pick(Const(new Scalar("headline"))),
            (items, hero) => (Sel)new Comps("sections", [("faq", [new Comps("items", [("faqItem", items)])]), ("hero", hero)])),
        Gen.Select(Pick(Const(new Scalar("title")), Const(new Scalar("noIndex"))), fields => (Sel)new Obj("seo", false, fields)));

    private static Gen<Sel[]> FieldsOf(string type) => type switch
    {
        "landingPage" => LandingFields(),
        "article" => ArticleFields(0),
        "author" => AuthorFields(),
        _ => TagFields(0),
    };

    /// <summary>A query: one root field, its arguments in both syntaxes, and the selection per type it may return (a tree's depth in <c>First</c>).</summary>
    public sealed record Spec(string Kind, string Site, string? Type, string[] Types, (string Type, Sel[] Fields)[] PerType, JsonObject? Where, string[] Sort, int First,
        int Target, bool Preview)
    {
        /// <summary>Whether both ask for stega marks (<c>Aronia-Stega: 1</c>; only a preview gets them): both must mark the same values.</summary>
        public bool Stega { get; init; }

        /// <summary>The field counts go by.</summary>
        public string? By { get; init; }

        /// <summary>The locale read in (null for the site's default).</summary>
        public string? Locale { get; init; }

        /// <summary>Entries skipped before the page (listings and entries only).</summary>
        public int Offset { get; init; }

        public override string ToString() =>
            $"{Kind} {Site} {Type ?? string.Join("+", Types)} locale={Locale} by={By} where={Where?.ToJsonString()} sort={string.Join(",", Sort)} first={First} offset={Offset} target={Target} preview={Preview} stega={Stega} " +
            string.Join(" ", PerType.Select(p => $"{p.Type}{{{Describe(p.Fields)}}}"));

        private static string Describe(IEnumerable<Sel> sels) => string.Join(",", sels.Select(s => s switch
        {
            Expand e => $"{e.Name}{{{string.Join(",", e.PerType.Select(p => $"{p.Type}:{Describe(p.Fields)}"))}}}",
            Comps c => $"{c.Name}{{{string.Join(",", c.PerType.Select(p => $"{p.Type}:{Describe(p.Fields)}"))}}}",
            Obj o => $"{o.Name}{{{Describe(o.Fields)}}}",
            Stub st => st.Name + ":stub",
            _ => s.Name,
        }));
    }

    private static readonly Gen<JsonObject?> LandingWhere = Gen.Frequency(
        (2, Gen.Const((JsonObject?)null)),
        (2, Gen.Int[0, 60].Select(m => (JsonObject?)new JsonObject { ["readingMinutes"] = new JsonObject { ["gte"] = m } })),
        (1, Gen.Bool.Select(b => (JsonObject?)new JsonObject { ["featured"] = new JsonObject { ["eq"] = b } })),
        (1, Gen.OneOfConst("draft", "inReview", "published").Array[1, 2].Select(s => (JsonObject?)new JsonObject { ["status"] = new JsonObject { ["in"] = new JsonArray([.. s.Distinct().Select(v => (JsonNode)v)]) } })),
        (1, Gen.Bool.Select(b => (JsonObject?)new JsonObject { ["summary"] = new JsonObject { ["exists"] = b } })),
        (1, Gen.OneOfConst("summary 1", "UMMaRy 2", "missing").Select(t => (JsonObject?)new JsonObject { ["summary"] = new JsonObject { ["containsText"] = t } })),
        (1, Gen.OneOfConst("summary", "SUMMARY", "Sum").Select(t => (JsonObject?)new JsonObject { ["summary"] = new JsonObject { ["startsWith"] = t } })),
        (1, Gen.OneOfConst("red", "green", "blue").Select(k => (JsonObject?)new JsonObject { ["keywords"] = new JsonObject { ["contains"] = new JsonArray(k) } })),
        // Several keys, in a field and across fields: REST's where carries them in the other order (Reversed; GraphQL coerces
        // variables in the input type's order), and the
        // cursors must still be the same (the fingerprint canonicalizes the where).
        (2, Gen.Select(Gen.Int[0, 30], Gen.Int[20, 60], Gen.Bool, (lo, hi, b) => (JsonObject?)new JsonObject
        {
            ["readingMinutes"] = new JsonObject { ["gte"] = lo, ["lt"] = hi }, ["featured"] = new JsonObject { ["eq"] = b },
        })),
        (1, Gen.Select(Gen.Int[0, 30], Gen.Bool, (m, b) => (JsonObject?)new JsonObject
        {
            ["or"] = new JsonArray(new JsonObject { ["readingMinutes"] = new JsonObject { ["lt"] = m } }, new JsonObject { ["featured"] = new JsonObject { ["eq"] = b } }),
        })));

    private static Gen<JsonObject?> ArticleWhere(Content content) => Gen.Frequency(
        (2, Gen.Const((JsonObject?)null)),
        (2, Gen.Int[0, 10].Select(d => (JsonObject?)new JsonObject { ["publishedOn"] = new JsonObject { ["gte"] = new DateOnly(2027, 1, 1).AddDays(d * 3).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) } })),
        (1, Gen.Int[0, content.Authors.Count - 1].Select(a => (JsonObject?)new JsonObject { ["author"] = new JsonObject { ["eq"] = content.Authors[a] } })),
        (1, Gen.Int[0, content.Tags.Count - 1].Select(t => (JsonObject?)new JsonObject { ["tags"] = new JsonObject { ["contains"] = new JsonArray(content.Tags[t]) } })));

    /// <summary>Counts by a field: every kind of it, and fields an anonymous reader doesn't get, to count by and to filter on.</summary>
    private static Gen<Spec> Counts(Content content) => Gen.Frequency(
        (2, Gen.Select(Gen.OneOfConst("featured", "status", "keywords", "scores"), LandingWhere, Gen.Int[1, 4], Gen.Bool,
            (by, where, first, preview) => new Spec("counts", "main", "landingPage", [], [], where, [], first, 0, preview) { By = by })),
        (3, Gen.Select(Gen.OneOfConst("author", "tags", "tags", "memberPick"), Gen.Frequency(
                (5, ArticleWhere(content)),
                (1, Gen.Bool.Select(b => (JsonObject?)new JsonObject { ["memberNote"] = new JsonObject { ["exists"] = b } })),
                (1, Gen.Bool.Select(b => (JsonObject?)new JsonObject { ["memberPick"] = new JsonObject { ["eq"] = b } }))), Gen.Int[1, 5], Gen.Bool,
            Gen.OneOfConst<string?>(null, "nb"),
            (by, where, first, preview, locale) => new Spec("counts", "docs", "article", [], [], where, [], first, 0, preview) { By = by, Locale = locale })));

    private static Gen<string[]> SortOf(params string[] keys) =>
        Gen.Int[0, 2].SelectMany(count => Gen.Shuffle(keys, count)).SelectMany(picked => Gen.Bool.Array[picked.Length].Select(desc => picked.Select((k, i) => desc[i] ? "-" + k : k).ToArray()));

    private static readonly Gen<int> Offset = Gen.Frequency((2, Gen.Const(0)), (5, Gen.Int[1, 12]));

    private static Gen<Spec> Specs(Content content) => Gen.Frequency(
        (3, Counts(content)),
        (3, Gen.Select(LandingFields(), LandingWhere, SortOf("readingMinutes", "title", "summary", "eventStart", "status"), Gen.Int[1, 4], Offset, Gen.Bool,
            (fields, where, sort, first, offset, preview) => new Spec("listing", "main", "landingPage", [], [("landingPage", fields)], where, sort, first, 0, preview) { Offset = offset })),
        (3, Gen.Select(ArticleFields(0), ArticleWhere(content), SortOf("publishedOn", "title"), Gen.Int[1, 4], Offset, Gen.Bool, Gen.OneOfConst<string?>(null, "nb"),
            (fields, where, sort, first, offset, preview, locale) => new Spec("listing", "docs", "article", [], [("article", fields)], where, sort, first, 0, preview) { Locale = locale, Offset = offset })),
        (2, Gen.Select(CategoryFields(), SortOf("title", "createdAt"), Gen.Int[1, 3], Offset, Gen.Bool,
            (fields, sort, first, offset, preview) => new Spec("listing", "main", "category", [], [("category", fields)], null, sort, first, 0, preview) { Offset = offset })),
        (2, Gen.Select(Gen.Shuffle(new[] { "landingPage", "author", "tag" }, 2), Gen.Int[2, 6], Offset, Gen.Bool, (types, first, offset, preview) => (types, first, offset, preview))
            .SelectMany(t => Gen.Select(FieldsOf(t.types[0]), FieldsOf(t.types[1]), SortOf("title", "createdAt"),
                (a, b, sort) => new Spec("entries", "main", null, t.types, [(t.types[0], a), (t.types[1], b)], null, sort, t.first, 0, t.preview) { Offset = t.offset }))),
        // The tree: every page's entry, depth and hasChildren, down to the depth asked for (the page size in Target).
        (1, Gen.Select(LandingFields(), Gen.Int[0, 2], Gen.Int[1, 4], Gen.Bool,
            (fields, depth, size, preview) => new Spec("tree", "main", null, [], [("landingPage", fields)], null, [], depth, size, preview))),
        (2, Gen.Select(Gen.Int[0, content.ById.Count - 1], LandingFields(), ArticleFields(0), AuthorFields(), TagFields(0), Gen.Bool,
            (target, landing, article, author, tag, preview) => new Spec("entry", content.ById[target].Site, null, [],
                [("landingPage", landing), ("article", article), ("author", author), ("tag", tag)], null, [], 0, target, preview))),
        // The docs site in nb (source in fallback, a target live in both): reading it resolves references in nb.
        (2, Gen.Select(Gen.Int[0, content.Docs.Count - 1], LandingFields(), ArticleFields(0), AuthorFields(), TagFields(0), Gen.Bool,
            (pick, landing, article, author, tag, preview) => new Spec("entry", "docs", null, [],
                [("landingPage", landing), ("article", article), ("author", author), ("tag", tag)], null, [], 0, content.Docs[pick], preview) { Locale = "nb" })));

    // ---------------------------------------------------------------------------------------------------------------
    // Writing a selection in each syntax
    // ---------------------------------------------------------------------------------------------------------------

    private static string Rest(IEnumerable<Sel> sels) => string.Join(",", sels.Select(s => s switch
    {
        Stub st => st.Name,
        Expand e when e.PerType.Length == 1 => $"{e.Name}{{{Rest(e.PerType[0].Fields)}}}",
        Expand e => $"{e.Name}{{{string.Join(",", e.PerType.Select(p => $"...{p.Type}{{{Rest(p.Fields)}}}"))}}}",
        Comps c => $"{c.Name}{{{string.Join(",", c.PerType.Select(p => $"...{p.Type}{{{Rest(p.Fields)}}}"))}}}",
        Obj o => $"{o.Name}{{{Rest(o.Fields)}}}",
        _ => s.Name,
    }));

    private static string GraphQL(IEnumerable<Sel> sels) => string.Join(" ", sels.Select(s => s switch
    {
        Rich r => $"{r.Name} {{ json }}",
        Stub st => $"{st.Name} {{ id sys {{ title url }} }}",
        Expand e when e.PerType.Length == 1 => $"{e.Name} {{ id {GraphQL(e.PerType[0].Fields)} }}",
        Expand e => $"{e.Name} {{ __typename id {string.Join(" ", e.PerType.Select(p => $"... on {TypeNames[p.Type]} {{ {GraphQL(p.Fields)} }}"))} }}",
        Comps c => $"{c.Name} {{ __typename {string.Join(" ", c.PerType.Select(p => $"... on {TypeNames[p.Type]} {{ key {GraphQL(p.Fields)} }}"))} }}",
        Obj o => $"{o.Name} {{ {GraphQL(o.Fields)} }}",
        _ => s.Name,
    }));

    private static string GraphQLSort(string[] sort) => "[" + string.Join(", ", sort.Select(k => k.StartsWith('-') ? k[1..] + "_DESC" : k + "_ASC")) + "]";

    // ---------------------------------------------------------------------------------------------------------------
    // Reading both answers into one shape
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>An entry as both answers carry it: its id and type, and each selected field's value in a common shape.</summary>
    private static JsonNode? Entry(JsonNode? node, bool graphql, IReadOnlyList<(string Type, Sel[] Fields)> perType, string? knownType)
    {
        if (node is not JsonObject entry)
        {
            return null;
        }
        var type = graphql ? (string?)entry["__typename"] is { } name ? TypeKey(name) : knownType : (string?)entry["type"];
        var result = new JsonObject { ["id"] = entry["id"]?.DeepClone(), ["type"] = type };
        var values = graphql ? entry : entry["fields"] as JsonObject;
        foreach (var sel in perType.FirstOrDefault(p => p.Type == type).Fields ?? [])
        {
            result[sel.Name] = Value(sel, values?[sel.Name], graphql);
        }
        return result;
    }

    /// <summary>A tree page as both answers carry it: its entry, depth and hasChildren.</summary>
    private static JsonObject TreeItem(JsonNode? node, bool graphql, IReadOnlyList<(string Type, Sel[] Fields)> perType)
    {
        Assert.True(node?["hasChildren"] is JsonValue && node["depth"] is JsonValue, $"A tree page without depth or hasChildren: {node?.ToJsonString()}");
        return new JsonObject
        {
            ["entry"] = Entry(graphql ? node!["entry"] : node, graphql, perType, null),
            ["depth"] = node!["depth"]!.DeepClone(),
            ["hasChildren"] = node["hasChildren"]!.DeepClone(),
        };
    }

    /// <summary>A value and its count as both answers carry them: what a reference's stub has, or the value with the union member its kind is.</summary>
    private static JsonObject Counted(JsonNode? node, bool graphql)
    {
        var value = node!["value"]!;
        static string Kind(JsonNode value) => value is JsonObject ? "CountedEntry" : value.GetValueKind() switch
        {
            System.Text.Json.JsonValueKind.String => "CountedString",
            System.Text.Json.JsonValueKind.Number => "CountedNumber",
            _ => "CountedBoolean",
        };
        var member = graphql ? (string)value["__typename"]! : Kind(value);
        var result = new JsonObject { ["count"] = node["count"]!.DeepClone(), ["member"] = member };
        if (member == "CountedEntry")
        {
            var sys = graphql ? value : value["sys"]!;
            (result["id"], result["type"]) = (value["id"]!.DeepClone(), value["type"]!.DeepClone());
            (result["title"], result["url"]) = (sys["title"]?.DeepClone(), sys["url"]?.DeepClone());
            return result;
        }
        result["value"] = (graphql ? value[member["Counted".Length..].ToLowerInvariant()]! : value).DeepClone();
        Assert.Equal(member, Kind(result["value"]!));
        return result;
    }

    private static JsonNode? Value(Sel sel, JsonNode? value, bool graphql)
    {
        static JsonNode? Each(JsonNode? value, bool list, Func<JsonNode?, JsonNode?> one) =>
            list ? new JsonArray([.. (value as JsonArray ?? []).Select(one)]) : one(value);
        return sel switch
        {
            Rich => graphql ? value?["json"]?.DeepClone() : value?.DeepClone(),
            Stub st => Each(value, st.List, v => v is JsonObject o ? new JsonObject { ["id"] = o["id"]?.DeepClone(), ["title"] = o["sys"]?["title"]?.DeepClone(), ["url"] = o["sys"]?["url"]?.DeepClone() } : null),
            Expand e => Each(value, e.List, v => Entry(v, graphql, e.PerType, e.PerType.Length == 1 ? e.PerType[0].Type : null)),
            Comps c => new JsonArray([.. (value as JsonArray ?? []).Select(v => Component(v, c, graphql))]),
            Obj o => Each(value, o.List, v => v is JsonObject item ? Object(graphql || !o.List ? item : item["fields"] as JsonObject, o.Fields, graphql) : null),
            _ => value?.DeepClone(),
        };
    }

    private static JsonNode? Component(JsonNode? node, Comps comps, bool graphql)
    {
        if (node is not JsonObject component)
        {
            return null;
        }
        var type = graphql ? TypeKey((string)component["__typename"]!) : (string?)component["type"];
        var result = new JsonObject { ["type"] = type, ["key"] = component["key"]?.DeepClone() };
        var values = graphql ? component : component["fields"] as JsonObject;
        foreach (var sel in comps.PerType.FirstOrDefault(p => p.Type == type).Fields ?? [])
        {
            result[sel.Name] = Value(sel, values?[sel.Name], graphql);
        }
        return result;
    }

    private static JsonObject Object(JsonObject? values, IEnumerable<Sel> sels, bool graphql)
    {
        var result = new JsonObject();
        foreach (var sel in sels)
        {
            result[sel.Name] = Value(sel, values?[sel.Name], graphql);
        }
        return result;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // The content both read, published and in a preview stack
    // ---------------------------------------------------------------------------------------------------------------

    private const string MemberMarker = "Members-note";
    private const string EditorMarker = "Editors-note";
    private const string ClosedMarker = "Members tag";

    private sealed record Content(List<string> Authors, List<string> Tags, List<(string Id, string Site)> ById, string Token)
    {
        /// <summary>Indices in <see cref="ById"/> of the docs site's articles (the last of which are the fallback pair).</summary>
        public IReadOnlyList<int> Docs { get; init; } = [];
    }

    /// <summary>Seed data for a target live in both locales, and a source live only in en that references it.</summary>
    private static async Task<string> SourceAsync(Api api, string author, string target)
    {
        var source = await api.CreateAndPublishAsync(new JsonObject
        {
            ["type"] = "article", ["site"] = "docs", ["parent"] = target,
            ["fields"] = new JsonObject
            {
                ["slug"] = "source", ["heading"] = "Source", ["publishedOn"] = "2027-01-01", ["author"] = author,
                ["related"] = new JsonObject { ["id"] = target },
                ["callToAction"] = new JsonObject { ["kind"] = "internal", ["ref"] = target },
                ["body"] = LinkedParagraph("Source", target),
            },
        });
        return source;
    }

    private static JsonObject LinkedParagraph(string text, string target) => new()
    {
        ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
        ["content"] = new JsonArray(new JsonObject
        {
            ["type"] = "paragraph",
            ["content"] = new JsonArray(new JsonObject
            {
                ["type"] = "text", ["text"] = text,
                ["marks"] = new JsonArray(new JsonObject
                {
                    ["type"] = "link",
                    ["attrs"] = new JsonObject { ["kind"] = "internal", ["ref"] = new JsonObject { ["id"] = target } },
                }),
            }),
        }),
    };

    private static async Task<Content> SeedAsync(Api api)
    {
        var authors = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            authors.Add(await api.CreateAndPublishAsync(new JsonObject { ["type"] = "author", ["fields"] = new JsonObject { ["name"] = $"Author {i}", ["bio"] = i == 1 ? null : $"Writes {i}" } }));
        }
        var tags = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            var fields = new JsonObject { ["label"] = $"Tag {(char)('a' + i)}" };
            if (i > 0)
            {
                fields["parent"] = tags[0];
            }
            tags.Add(await api.CreateAndPublishAsync(new JsonObject { ["type"] = "tag", ["fields"] = fields }));
        }
        // A tag only members see: left out of every answer an anonymous reader gets, a count's included.
        var closed = await api.CreateAndPublishAsync(new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = ClosedMarker } });
        await api.SendAsync(HttpMethod.Post, $"entries/{closed}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") }, HttpStatusCode.OK);
        await api.SendAsync(HttpMethod.Post, $"entries/{closed}/publish", null, HttpStatusCode.OK);
        // Categories have an unsortable title field: sort=title sorts by the entry's title (their name).
        for (var i = 0; i < 4; i++)
        {
            await api.CreateAndPublishAsync(new JsonObject
            {
                ["type"] = "category",
                ["fields"] = new JsonObject { ["name"] = $"Category {(char)('d' - i)}", ["slug"] = $"category-{i}", ["title"] = $"Sort {i}" },
            });
        }
        var root = await api.CreateAndPublishAsync(new JsonObject { ["type"] = "landingPage", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "home", ["heading"] = "Home", ["publishedOn"] = "2027-01-01" } });
        var pages = new List<string> { root };
        string[] words = ["red", "green", "blue"];
        string[] statuses = ["draft", "inReview", "published"];
        for (var i = 0; i < 7; i++)
        {
            pages.Add(await api.CreateAndPublishAsync(new JsonObject
            {
                ["type"] = "landingPage", ["site"] = "main", ["parent"] = root,
                ["fields"] = new JsonObject
                {
                    ["slug"] = $"page-{i}", ["heading"] = $"Page {(char)('g' - i)}", ["summary"] = i % 3 == 0 ? null : $"Summary {i % 4}", ["readingMinutes"] = (i * 17) % 50,
                    ["views"] = i * 1000L, ["rating"] = i / 4.0, ["featured"] = i % 2 == 0, ["publishedOn"] = new DateOnly(2027, 1, 1).AddDays(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["opensAt"] = $"{8 + i:D2}:30:00", ["eventStart"] = new DateTimeOffset(2027, 2, 1, 9, 0, 0, TimeSpan.Zero).AddHours(i * 13).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                    ["price"] = (i * 12.5m).ToString(CultureInfo.InvariantCulture), ["status"] = statuses[i % 3],
                    ["keywords"] = new JsonArray([.. words.Take(i % 4).Select(w => (JsonNode)w)]), ["scores"] = new JsonArray([.. Enumerable.Range(0, i % 3).Select(s => (JsonNode)(s * i))]),
                    ["history"] = new JsonArray([.. statuses.Take(i % 3).Select(s => (JsonNode)s)]), ["location"] = i % 2 == 0 ? new JsonObject { ["lat"] = 59 + i, ["lng"] = 10 } : null,
                    ["body"] = Paragraphs($"Body of page {i}."),
                    ["promos"] = new JsonArray([.. Enumerable.Range(0, i % 3).Select(p => (JsonNode)new JsonObject
                    {
                        ["type"] = p == 0 ? "promo" : "bigPromo", ["fields"] = p == 0 ? new JsonObject { ["text"] = $"Promo {i}" } : new JsonObject { ["text"] = $"Big {i}", ["wide"] = i % 2 == 1 },
                    })]),
                    ["links"] = new JsonArray([.. Enumerable.Range(0, i % 2 + 1).Select(l => (JsonNode)new JsonObject { ["fields"] = new JsonObject { ["label"] = $"Link {i}.{l}" } })]),
                },
            }));
        }
        var docsRoot = await api.CreateAndPublishAsync(new JsonObject
        {
            ["type"] = "article", ["site"] = "docs", ["fields"] = new JsonObject { ["slug"] = "home", ["heading"] = "Docs", ["publishedOn"] = "2027-01-01", ["author"] = authors[0] },
        });
        await api.AddAndPublishLocaleAsync(docsRoot, "nb", new JsonObject { ["slug"] = "hjem", ["heading"] = "Hjem" });
        var articles = new List<string> { docsRoot };
        for (var i = 0; i < 6; i++)
        {
            articles.Add(await api.CreateAndPublishAsync(new JsonObject
            {
                ["type"] = "article", ["site"] = "docs", ["parent"] = docsRoot,
                ["fields"] = new JsonObject
                {
                    ["slug"] = $"article-{i}", ["heading"] = $"Article {(char)('m' - i)}", ["summary"] = i % 2 == 0 ? $"About {i}" : null,
                    ["publishedOn"] = new DateOnly(2027, 1, 1).AddDays(i * 5).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ["author"] = authors[i % 3],
                    ["tags"] = new JsonArray([.. tags.Skip(i % 4).Take(i % 3).Concat(i % 2 == 0 ? [closed] : []).Select(t => (JsonNode)t)]), ["related"] = i % 3 == 0 ? null : articles[^1],
                    ["body"] = Paragraphs($"Article {i} says hello."),
                    ["sections"] = new JsonArray(
                        new JsonObject { ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = $"Headline {i}" } },
                        new JsonObject { ["type"] = "faq", ["fields"] = new JsonObject { ["items"] = new JsonArray([.. Enumerable.Range(0, i % 3).Select(q => (JsonNode)new JsonObject
                        {
                            ["type"] = "faqItem", ["fields"] = new JsonObject { ["question"] = $"Question {i}.{q}", ["answer"] = Paragraphs($"Answer {q}") },
                        })]) } }),
                    ["seo"] = new JsonObject { ["title"] = $"Seo {i}", ["noIndex"] = i % 2 == 1 },
                    ["memberNote"] = i % 2 == 1 ? $"{MemberMarker} {i}" : null, ["editorNote"] = $"{EditorMarker} {i}",
                    ["memberPick"] = i % 3 == 2 ? null : i % 2 == 0,
                },
            }));
        }

        // A target live in both locales, and a source live only in en referencing it: read in nb it is a fallback
        // document whose references resolve in nb. The preview stack edits entries around them.
        var target = await api.CreateAndPublishAsync(new JsonObject
        {
            ["type"] = "article", ["site"] = "docs", ["parent"] = docsRoot,
            ["fields"] = new JsonObject
            {
                ["slug"] = "target", ["heading"] = "Target", ["publishedOn"] = "2027-01-01", ["author"] = authors[0],
                ["body"] = Paragraphs("Target en."), ["tags"] = new JsonArray(tags[0]),
            },
        });
        await api.AddAndPublishLocaleAsync(target, "nb", new JsonObject { ["slug"] = "mal", ["heading"] = "Mål", ["body"] = Paragraphs("Target nb.") });
        var source = await SourceAsync(api, authors[1], target);
        articles.Add(target);
        articles.Add(source);
        // A preview stack over it: the shared drafts and a changeset that edit, add and take down.
        var changeset = (string)(await api.SendAsync(HttpMethod.Post, "changesets", new JsonObject { ["title"] = "Preview" }, HttpStatusCode.Created))["id"]!;
        await api.SendAsync(HttpMethod.Patch, $"entries/{pages[1]}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Page drafted", ["readingMinutes"] = 59 } }, HttpStatusCode.OK);
        await api.SendAsync(HttpMethod.Patch, $"entries/{pages[2]}", new JsonObject { ["changeset"] = changeset, ["set"] = new JsonObject { ["featured"] = true, ["summary"] = "In the changeset" } }, HttpStatusCode.OK);
        await api.SendAsync(HttpMethod.Post, $"entries/{pages[3]}/unpublish", new JsonObject { ["changeset"] = changeset }, HttpStatusCode.OK);
        await api.SendAsync(HttpMethod.Patch, $"entries/{authors[1]}", new JsonObject { ["changeset"] = changeset, ["set"] = new JsonObject { ["bio"] = "A bio at last" } }, HttpStatusCode.OK);
        await api.SendAsync(HttpMethod.Patch, $"entries/{articles[2]}", new JsonObject
        {
            ["changeset"] = changeset, ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = "Article drafted", ["tags"] = new JsonArray(tags[3]), ["related"] = articles[0] },
        }, HttpStatusCode.OK);
        await api.SendAsync(HttpMethod.Post, "entries", new JsonObject
        {
            ["type"] = "landingPage", ["site"] = "main", ["parent"] = root, ["changeset"] = changeset,
            ["fields"] = new JsonObject { ["slug"] = "new", ["heading"] = "A new page", ["publishedOn"] = "2027-03-01", ["readingMinutes"] = 33, ["keywords"] = new JsonArray("red") },
        }, HttpStatusCode.Created);
        var token = (string)(await api.SendAsync(HttpMethod.Post, "preview-tokens", new JsonObject { ["site"] = "main", ["shared"] = true, ["changesets"] = new JsonArray(changeset) }, HttpStatusCode.Created))["secret"]!;
        var docsToken = (string)(await api.SendAsync(HttpMethod.Post, "preview-tokens", new JsonObject { ["site"] = "docs", ["shared"] = true, ["changesets"] = new JsonArray(changeset) }, HttpStatusCode.Created))["secret"]!;
        api.DocsToken = docsToken;
        var byId = pages.Select(p => (p, "main")).Concat(articles.Select(a => (a, "docs"))).Concat(authors.Select(a => (a, "main"))).Concat(tags.Select(t => (t, "main"))).ToList();
        return new Content(authors, tags, byId, token) { Docs = [.. Enumerable.Range(pages.Count, articles.Count)] };
    }

    private static JsonObject Paragraphs(string text) => new()
    {
        ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
        ["content"] = new JsonArray(new JsonObject { ["type"] = "paragraph", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) }),
    };

    // ---------------------------------------------------------------------------------------------------------------
    // The property
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task REST_select_and_GraphQL_return_the_same_data_order_cursor_and_cache_tags()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        var api = new Api(host);
        var content = await SeedAsync(api);
        var compared = 0;
        var marked = 0;
        var (counted, hidden) = (0, 0);
        // Half the previews ask for stega marks (M17-A, docs/spec/07-frontend.md#stega): the engine marks as it shapes, so
        // REST and GraphQL must mark the same values with the same addresses, and the cache tags can't change.
        var specs = Specs(content).SelectMany(spec => Gen.Bool.Select(stega => spec with { Stega = spec.Preview && stega }));
        async Task CheckAsync(Spec spec)
        {
            var token = spec.Preview ? spec.Site == "docs" ? api.DocsToken : content.Token : null;
            var (rest, graphql) = await RunAsync(api, spec, content, token);
            if (rest.Data is JsonArray { Count: > 0 } || rest.Data is JsonObject entry && !entry.ContainsKey("problem"))
            {
                Interlocked.Increment(ref compared);
            }
            if (spec.By is not null)
            {
                Interlocked.Increment(ref rest.Data is JsonObject ? ref hidden : ref counted);
                Assert.True(rest.Data is JsonArray || !spec.Preview && rest.Data!.ToJsonString().Contains("usage/fieldHidden", StringComparison.Ordinal), $"{spec}\n{rest.Data?.ToJsonString()}");
            }
            if (HasMark(rest.Data))
            {
                Assert.True(spec.Stega, $"{spec}\nMarks without asking: {rest.Data?.ToJsonString()}");
                Interlocked.Increment(ref marked);
            }
            // No hidden value reaches a reader its field's visibility doesn't admit (a preview reads the members' note).
            foreach (var answer in new[] { rest.Data, graphql.Data })
            {
                var text = answer?.ToJsonString() ?? "";
                Assert.False(text.Contains(EditorMarker, StringComparison.Ordinal), $"{spec}\nAn authoring-only value: {text}");
                Assert.False(!spec.Preview && text.Contains(MemberMarker, StringComparison.Ordinal), $"{spec}\nA members-only value read anonymously: {text}");
                Assert.False(!spec.Preview && text.Contains(ClosedMarker, StringComparison.Ordinal), $"{spec}\nA members-only entry read anonymously: {text}");
            }
            Assert.True(JsonNode.DeepEquals(rest.Data, graphql.Data), $"{spec}\nREST    {rest.Data?.ToJsonString()}\nGraphQL {graphql.Data?.ToJsonString()}");
            Assert.True(rest.Next == graphql.Next, $"{spec}\nnext: REST {rest.Next} GraphQL {graphql.Next}");
            Assert.True(rest.Tags.SetEquals(graphql.Tags), $"{spec}\ntags: REST {string.Join(",", rest.Tags.Order())} GraphQL {string.Join(",", graphql.Tags.Order())}");
        }
        await specs.SampleAsync(CheckAsync, seed: Seed, iter: Iterations, threads: 1, print: s => s.ToString());
        // Many samples compare entries, not empty pages (a where may match nothing).
        Assert.True(compared > Iterations / 4, $"Only {compared} of {Iterations} samples compared entries.");
        // One preview with marks on a text field, so a run whose random samples picked no marked field still checks them.
        await CheckAsync(new Spec("entry", "main", null, [], [("landingPage", [new Scalar("heading")])], null, [], 0, 0, true) { Stega = true });
        Assert.True(marked > 0, $"None of {Iterations + 1} samples compared marked values.");
        // One count by a visible field and one by a hidden field (refused), so a run whose random samples miss them still checks both.
        var before = (counted, hidden);
        await CheckAsync(new Spec("counts", "main", "landingPage", [], [], null, [], 1, 0, false) { By = "featured" });
        Assert.True((counted, hidden) == (before.counted + 1, before.hidden), "A count by a visible field was refused.");
        await CheckAsync(new Spec("counts", "docs", "article", [], [], null, [], 1, 0, false) { By = "memberPick" });
        Assert.True((counted, hidden) == (before.counted + 1, before.hidden + 1), "A count by a hidden field was answered.");
    }

    /// <summary>Whether any string in a value carries a stega mark that decodes to an address.</summary>
    private static bool HasMark(JsonNode? node) => node switch
    {
        JsonObject o => o.Any(p => HasMark(p.Value)),
        JsonArray a => a.Any(HasMark),
        JsonValue v when v.TryGetValue<string>(out var text) => Aronia.Content.Stega.Decode(text) is not null,
        _ => false,
    };

    private sealed record Answer(JsonNode? Data, string? Next, HashSet<string> Tags);

    /// <summary>The same JSON with every object's keys in reverse order (arrays keep theirs).</summary>
    private static JsonNode? Reversed(JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o.Reverse().Select(p => KeyValuePair.Create(p.Key, Reversed(p.Value)))),
        JsonArray a => new JsonArray([.. a.Select(Reversed)]),
        _ => node?.DeepClone(),
    };

    private static async Task<(Answer FromRest, Answer FromGraphQL)> RunAsync(Api api, Spec spec, Content content, string? token)
    {
        JsonObject query;
        string document;
        var variables = new JsonObject();
        switch (spec.Kind)
        {
            case "listing":
            {
                var fields = spec.PerType[0].Fields;
                query = new JsonObject { ["site"] = spec.Site, ["type"] = spec.Type, ["select"] = Rest(fields), ["limit"] = spec.First, ["count"] = "exact" };
                var arguments = new List<string> { $"site: \"{spec.Site}\"", $"first: {spec.First}" };
                if (spec.Offset > 0)
                {
                    query["offset"] = spec.Offset;
                    arguments.Add($"offset: {spec.Offset}");
                }
                if (spec.Locale is not null)
                {
                    query["locale"] = spec.Locale;
                    arguments.Insert(1, $"locale: \"{spec.Locale}\"");
                }
                if (spec.Where is not null)
                {
                    query["where"] = Reversed(spec.Where);
                    variables["w"] = spec.Where.DeepClone();
                }
                if (spec.Sort.Length > 0)
                {
                    query["sort"] = new JsonArray([.. spec.Sort.Select(s => (JsonNode)s)]);
                    arguments.Add($"sort: {GraphQLSort(spec.Sort)}");
                }
                var listing = spec.Type switch
                {
                    "landingPage" => "landingPages",
                    "article" => "articles",
                    "category" => "categories",
                    _ => throw new InvalidOperationException($"No listing root field for '{spec.Type}'."),
                };
                var where = spec.Where is null ? "" : $"($w: {TypeNames[spec.Type!]}Where)";
                if (spec.Where is not null)
                {
                    arguments.Add("where: $w");
                }
                document = $"query Q{where} {{ r: {listing}({string.Join(", ", arguments)}) {{ nodes {{ id {GraphQL(fields)} }} pageInfo {{ endCursor hasNextPage }} totalCount }} }}";
                query = new JsonObject { ["q"] = new JsonObject { ["entries"] = query } };
                break;
            }
            case "entries":
            {
                var select = string.Join(",", spec.PerType.Select(p => $"...{p.Type}{{{Rest(p.Fields)}}}"));
                var inner = new JsonObject { ["site"] = spec.Site, ["type"] = string.Join(",", spec.Types), ["select"] = select, ["limit"] = spec.First, ["count"] = "exact" };
                var arguments = new List<string> { $"site: \"{spec.Site}\"", $"types: [{string.Join(", ", spec.Types)}]", $"first: {spec.First}" };
                if (spec.Offset > 0)
                {
                    inner["offset"] = spec.Offset;
                    arguments.Add($"offset: {spec.Offset}");
                }
                if (spec.Locale is not null)
                {
                    inner["locale"] = spec.Locale;
                    arguments.Insert(1, $"locale: \"{spec.Locale}\"");
                }
                if (spec.Sort.Length > 0)
                {
                    inner["sort"] = new JsonArray([.. spec.Sort.Select(s => (JsonNode)s)]);
                    arguments.Add($"sort: {GraphQLSort(spec.Sort)}");
                }
                document = $"{{ r: entries({string.Join(", ", arguments)}) {{ nodes {{ __typename id {string.Join(" ", spec.PerType.Select(p => $"... on {TypeNames[p.Type]} {{ {GraphQL(p.Fields)} }}"))} }} pageInfo {{ endCursor hasNextPage }} totalCount }} }}";
                query = new JsonObject { ["q"] = new JsonObject { ["entries"] = inner } };
                break;
            }
            case "tree":
            {
                var fields = spec.PerType[0].Fields;
                query = new JsonObject { ["q"] = new JsonObject { ["tree"] = new JsonObject { ["site"] = spec.Site, ["depth"] = spec.First, ["limit"] = spec.Target, ["select"] = $"...landingPage{{{Rest(fields)}}}" } } };
                document = $"{{ r: tree(site: \"{spec.Site}\", depth: {spec.First}, first: {spec.Target}) {{ nodes {{ depth hasChildren entry {{ __typename id ... on LandingPage {{ {GraphQL(fields)} }} }} }} pageInfo {{ endCursor hasNextPage }} }} }}";
                break;
            }
            case "counts":
            {
                var inner = new JsonObject { ["site"] = spec.Site, ["type"] = spec.Type, ["by"] = spec.By, ["limit"] = spec.First };
                var arguments = $"site: \"{spec.Site}\", by: $by, first: {spec.First}";
                if (spec.Locale is not null)
                {
                    inner["locale"] = spec.Locale;
                    arguments = $"site: \"{spec.Site}\", locale: \"{spec.Locale}\", by: $by, first: {spec.First}";
                }
                var declared = $"$by: {TypeNames[spec.Type!]}CountBy!";
                variables["by"] = spec.By;
                if (spec.Where is not null)
                {
                    inner["where"] = Reversed(spec.Where);
                    variables["w"] = spec.Where.DeepClone();
                    arguments += ", where: $w";
                    declared += $", $w: {TypeNames[spec.Type!]}Where";
                }
                query = new JsonObject { ["q"] = new JsonObject { ["counts"] = inner } };
                document = $"query Q({declared}) {{ r: {spec.Type}Counts({arguments}) {{ items {{ count value {{ __typename ... on CountedEntry {{ id type title url }} " +
                    "... on CountedString { string } ... on CountedNumber { number } ... on CountedBoolean { boolean } } } more } }";
                break;
            }
            default:
            {
                var (id, site) = content.ById[spec.Target];
                var select = string.Join(",", spec.PerType.Select(p => $"...{p.Type}{{{Rest(p.Fields)}}}"));
                var entryQuery = new JsonObject { ["site"] = site, ["id"] = id, ["select"] = select };
                var entryArguments = $"id: \"{id}\", site: \"{site}\"";
                if (spec.Locale is not null)
                {
                    entryQuery["locale"] = spec.Locale;
                    entryArguments += $", locale: \"{spec.Locale}\"";
                }
                query = new JsonObject { ["q"] = new JsonObject { ["entry"] = entryQuery } };
                document = $"{{ r: entry({entryArguments}) {{ __typename id {string.Join(" ", spec.PerType.Select(p => $"... on {TypeNames[p.Type]} {{ {GraphQL(p.Fields)} }}"))} }} }}";
                break;
            }
        }

        var restBody = await api.PostQueryAsync("batch", query, token, spec.Stega);
        var sub = restBody["q"]!;
        var graphqlBody = await api.PostQueryAsync("graphql", new JsonObject { ["query"] = document, ["variables"] = variables }, token, spec.Stega);
        var root = graphqlBody["data"]!["r"];
        var restTags = (sub["meta"]?["cacheTags"]?.AsArray() ?? []).Select(t => (string)t!).ToHashSet(StringComparer.Ordinal);
        var graphqlTags = (graphqlBody["extensions"]?["cacheTags"]?.AsArray() ?? []).Select(t => (string)t!).ToHashSet(StringComparer.Ordinal);
        if (graphqlBody["errors"] is JsonArray errors)
        {
            // A root field's problem is REST's problem (an entry the preview takes down, say): the same code and reason.
            var problem = errors[0]!["extensions"]!;
            Assert.True(sub["code"] is not null, $"{spec}\n{document}\nGraphQL {graphqlBody.ToJsonString()}\nREST {sub.ToJsonString()}");
            return (new Answer(new JsonObject { ["problem"] = $"{sub["code"]}/{sub["reason"]}" }, null, []),
                new Answer(new JsonObject { ["problem"] = $"{problem["code"]}/{problem["reason"]}" }, null, []));
        }
        Assert.True(sub["code"] is null, $"{spec}\nREST {query.ToJsonString()}\n{sub.ToJsonString()}\nGraphQL {graphqlBody.ToJsonString()}");
        if (spec.Kind == "counts")
        {
            // Whether there are more values is the cursor's place: a count has no pages.
            return (new Answer(new JsonArray([.. sub["items"]!.AsArray().Select(i => (JsonNode)Counted(i, false))]), sub["more"]!.ToJsonString(), restTags),
                new Answer(new JsonArray([.. root!["items"]!.AsArray().Select(i => (JsonNode)Counted(i, true))]), root["more"]!.ToJsonString(), graphqlTags));
        }
        if (spec.Kind == "tree")
        {
            Assert.Equal(root!["pageInfo"]!["hasNextPage"]!.GetValue<bool>(), sub["next"] is not null);
            return (new Answer(new JsonArray([.. sub["items"]!.AsArray().Select(i => (JsonNode)TreeItem(i, false, spec.PerType))]), (string?)sub["next"], restTags),
                new Answer(new JsonArray([.. root["nodes"]!.AsArray().Select(n => (JsonNode)TreeItem(n, true, spec.PerType))]), (string?)root["pageInfo"]!["endCursor"], graphqlTags));
        }
        if (spec.Kind == "entry")
        {
            return (new Answer(Entry(sub["entry"] ?? sub, false, spec.PerType, null), null, restTags), new Answer(Entry(root, true, spec.PerType, null), null, graphqlTags));
        }
        var known = spec.Kind == "listing" ? spec.Type : null;
        var restItems = new JsonArray([.. sub["items"]!.AsArray().Select(i => Entry(i, false, spec.PerType, known))]);
        var graphqlItems = new JsonArray([.. root!["nodes"]!.AsArray().Select(n => Entry(n, true, spec.PerType, known))]);
        Assert.Equal(root["pageInfo"]!["hasNextPage"]!.GetValue<bool>(), sub["next"] is not null);
        Assert.Equal((long?)sub["total"], (long?)root["totalCount"]);
        Assert.NotNull(sub["total"]);
        return (new Answer(restItems, (string?)sub["next"], restTags), new Answer(graphqlItems, (string?)root["pageInfo"]!["endCursor"], graphqlTags));
    }

    private sealed class Api(AroniaTestHost host)
    {
        public string? DocsToken { get; set; }

        public async Task<JsonObject> SendAsync(HttpMethod method, string url, JsonNode? body, HttpStatusCode expected)
        {
            using var request = new HttpRequestMessage(method, url);
            if (body is not null)
            {
                request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
            }
            var response = await host.Authoring.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == expected, $"{method} {url} {body?.ToJsonString()}: {(int)response.StatusCode} {text}");
            return text.Length == 0 ? [] : JsonNode.Parse(text)!.AsObject();
        }

        public async Task<string> CreateAndPublishAsync(JsonObject body)
        {
            var id = (string)(await SendAsync(HttpMethod.Post, "entries", body, HttpStatusCode.Created))["entry"]!["id"]!;
            await SendAsync(HttpMethod.Post, $"entries/{id}/publish", null, HttpStatusCode.OK);
            return id;
        }

        public async Task AddAndPublishLocaleAsync(string id, string locale, JsonObject fields)
        {
            await SendAsync(HttpMethod.Post, $"entries/{id}/locales", new JsonObject { ["locale"] = locale, ["fields"] = fields }, HttpStatusCode.Created);
            await SendAsync(HttpMethod.Post, $"entries/{id}/publish", new JsonObject { ["locales"] = new JsonArray(locale) }, HttpStatusCode.OK);
        }

        public async Task<JsonObject> PostQueryAsync(string url, JsonObject body, string? token, bool stega = false)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, new MediaTypeHeaderValue("application/json")) };
            if (token is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
            if (stega)
            {
                request.Headers.Add("Aronia-Stega", "1");
            }
            var response = await host.Query.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"POST {url} {body.ToJsonString()}: {(int)response.StatusCode} {text}");
            return JsonNode.Parse(text)!.AsObject();
        }
    }
}
