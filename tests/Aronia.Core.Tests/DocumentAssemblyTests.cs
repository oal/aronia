using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aronia.Content;
using Aronia.Operations;
using Aronia.Operations.Entries;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Core.Tests;

/// <summary>The one document body assembly shared by published, draft and preview documents.</summary>
public sealed class DocumentAssemblyTests
{
    private const string RelatedField = """{ "key": "related", "kind": "ref", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false, "targets": ["page"] }""";
    private const string ExtraField = """{ "key": "extra", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false }""";

    private static readonly string Manifest = ManifestFor("sha256:docs");
    private static readonly Guid EntryId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid ParentId = Guid.Parse("00000000-0000-0000-0000-000000000002");
    private static readonly Guid TargetId = Guid.Parse("00000000-0000-0000-0000-000000000003");
    private static readonly Guid VersionId = Guid.Parse("00000000-0000-0000-0000-000000000004");
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly DocumentKey Key = new("main", "en");

    private static string ManifestFor(string hash, bool computed = false, bool extra = false, string titleField = "heading")
    {
        var fields = extra ? $",\n            {RelatedField},\n            {ExtraField}" : $",\n            {RelatedField}";
        var computedJson = computed ? ",\n          \"computed\": [ { \"key\": \"line\", \"kind\": \"text\", \"format\": null, \"nullable\": true } ]" : "";
        return $$"""
            {
              "formatVersion": 1,
              "hash": "{{hash}}",
              "sites": [ { "id": "main", "locales": ["en", "nb"], "defaultLocale": "en", "urlStrategy": "singleLocale" } ],
              "types": [
                {
                  "key": "page", "name": "Page", "kind": "page", "localized": true, "titleField": "{{titleField}}",
                  "route": { "tokens": ["parent", "slug"], "tree": true },
                  "fields": [
                    { "key": "slug", "kind": "slug", "format": null, "required": true, "nullable": false, "localized": false, "default": null, "constraints": {}, "builtIn": true },
                    { "key": "heading", "kind": "text", "format": null, "required": true, "nullable": false, "localized": true, "default": null, "constraints": {}, "builtIn": false },
                    { "key": "summary", "kind": "text", "format": null, "required": false, "nullable": true, "localized": true, "default": null, "constraints": {}, "builtIn": false }{{fields}}
                  ]{{computedJson}}
                }
              ]
            }
            """;
    }

    private static JsonObject Line(JsonObject fields) => new() { ["line"] = "Line: " + (string?)fields["heading"] };

    [Fact]
    public void Published_and_draft_documents_assemble_the_same_body_when_their_values_match()
    {
        var schema = ContentSchema.Parse(Manifest);
        var ctx = NewContext(schema);
        var loaded = Loaded(schema, sharedDrafts: false, parent: ParentId);
        var alternates = new Dictionary<string, string>(StringComparer.Ordinal) { ["nb"] = "/nb/a", ["de"] = "/a" };

        var publishedValues = DocumentAssembly.Merge(loaded, "en", draft: false);
        var draftValues = DocumentAssembly.Merge(loaded, "en", draft: true);
        Assert.True(publishedValues.CarriesUnknown);
        Assert.False(publishedValues.Upgraded.ContainsKey("future"));
        Assert.Equal(7, (int?)publishedValues.Fields["future"]);
        Assert.Equal("a", (string?)publishedValues.Fields["slug"]);
        Assert.Equal("Hello", (string?)publishedValues.Fields["heading"]);
        Assert.Equal("World", (string?)publishedValues.Fields["summary"]);
        Assert.Equal(TargetId.ToString(), (string?)publishedValues.Fields["related"]!["id"]);

        var sys = new DocumentAssembly.Sys(VersionId, EntryStatus.Published, "/a", alternates, Now, Now.AddDays(-1), Now.AddDays(-2));
        var published = DocumentAssembly.Publish(ctx, loaded, Key, publishedValues, sys, computed: null);
        var draft = DocumentAssembly.Draft(ctx, loaded, Key, draftValues, sys);

        Assert.True(published.CarriesUnknown);
        Assert.True(draft.CarriesUnknown);
        Assert.Equal("Hello", published.Title);
        Assert.Equal([TargetId], published.RefIds);
        Assert.Equal(published.RefIds, draft.RefIds);
        Assert.Equal(published.SortKeysJson, draft.SortKeysJson);
        Assert.Equal(published.DocumentJson, draft.DocumentJson);
        var document = JsonNode.Parse(published.DocumentJson)!.AsObject();
        Assert.Equal(["id", "type", "locale", "sys", "fields"], document.Select(p => p.Key));
        Assert.Equal(["site", "version", "status", "title", "url", "alternates", "createdAt", "updatedAt", "publishedAt", "firstPublishedAt", "parent", "requestedLocale"],
            document["sys"]!.AsObject().Select(p => p.Key));
        Assert.Equal(["slug", "heading", "summary", "related", "future"], document["fields"]!.AsObject().Select(p => p.Key));
        Assert.Equal("published", (string?)document["sys"]!["status"]);
        Assert.Equal("/a", (string?)document["sys"]!["url"]);
        Assert.Equal(ParentId.ToString(), (string?)document["sys"]!["parent"]);
        var serializedAlternates = document["sys"]!["alternates"]!.AsObject();
        Assert.Equal(["nb", "de"], serializedAlternates.Select(p => p.Key));
        Assert.Equal("/nb/a", (string?)serializedAlternates["nb"]);
        Assert.Equal("/a", (string?)serializedAlternates["de"]);
        var sortKeys = JsonNode.Parse(published.SortKeysJson!)!.AsObject();
        Assert.Equal(SortKeys.Of("Hello", "en"), (string?)sortKeys[DocumentSortKeys.TitleField]);

        var draftWithoutAlternates = DocumentAssembly.Draft(ctx, loaded, Key, draftValues, sys with { Alternates = null });
        Assert.Empty(JsonNode.Parse(draftWithoutAlternates.DocumentJson)!["sys"]!["alternates"]!.AsObject());
    }

    [Fact]
    public void References_read_where_they_are_stored_are_those_of_the_merged_values()
    {
        // A renamed field, a field the variant overlays, a retired one, and one with no stored value.
        const string Fields = """
            ,
            { "key": "related", "kind": "ref", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false, "targets": ["page"], "renamedFrom": ["linked"] },
            { "key": "must", "kind": "ref", "format": null, "required": true, "nullable": false, "localized": true, "default": null, "constraints": {}, "builtIn": false, "targets": ["page"] },
            { "key": "old", "kind": "ref", "format": null, "required": false, "nullable": true, "localized": false, "retired": true, "default": null, "constraints": {}, "builtIn": false, "targets": ["page"] },
            { "key": "none", "kind": "ref", "format": null, "required": false, "nullable": true, "localized": true, "default": null, "constraints": {}, "builtIn": false, "targets": ["page"] }
            """;
        var schema = ContentSchema.Parse(Regex.Replace(ManifestFor("sha256:refs", computed: false),
            """,\s*\{ "key": "related".*?\}(?=\s*\])""", Fields, RegexOptions.Singleline));
        var ctx = NewContext(schema);
        var (related, must, old, before) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        static JsonObject To(Guid id) => new() { ["id"] = id.ToString(), ["type"] = "page" };
        var loaded = Loaded(schema, sharedDrafts: false, invariantData: new JsonObject
        {
            ["slug"] = "a", ["linked"] = To(related), ["old"] = To(old),
            ["must"] = To(before), // from before the field was localized
        });
        var variant = loaded.Variant("en")!;
        loaded = loaded.WithPart(variant with { Published = variant.Published! with { Data = new JsonObject { ["heading"] = "Hello", ["must"] = To(must) } } });

        var found = Publishing.References(ctx, loaded, [Key]);

        Assert.Equal(ValueWalker.References(schema, loaded.Type, loaded.Type.Upgrade(Publishing.PublishedValues(loaded, "en"))).Select(r => r.Target), found.Targets[Key]);
        Assert.Equal([related, must, old], found.Targets[Key]);
        Assert.Equal([must], found.Required.Select(r => r.Ref.Target));
        Assert.Equal([related], found.Optional[Key].Select(r => r.Target));
        Assert.True(loaded.Invariant.Published!.Data.ContainsKey("linked"));
    }

    [Fact]
    public void A_document_with_the_references_validation_found_is_the_one_built_without_them()
    {
        var schema = ContentSchema.Parse(ManifestFor("sha256:kept", computed: true));
        var ctx = NewContext(schema, [new ContentTypeInfo<JsonObject>("page", v => v, f => f, Line)]);
        var loaded = Loaded(schema, sharedDrafts: false);
        var stored = loaded.Invariant.Published!.Data.ToJsonString();
        var outcome = new EntryOutcome(new EntryPlan(loaded), loaded, []);
        outcome.FindReferences(ctx, [Key]);

        var kept = Assert.Single(Publishing.BuildDocuments(ctx, loaded, [Key], [], updatedAtPublish: true, planned: outcome));
        var built = Assert.Single(Publishing.BuildDocuments(ctx, loaded, [Key], [], updatedAtPublish: true));

        Assert.Equal(built.Row.DocumentJson, kept.Row.DocumentJson);
        Assert.Equal(built.Row.RefIds, kept.Row.RefIds);
        Assert.Equal([TargetId], kept.Row.RefIds);
        Assert.Equal(built.Row.SortKeysJson, kept.Row.SortKeysJson);
        // The computed value went into the document, not into the version.
        Assert.Equal(stored, loaded.Invariant.Published!.Data.ToJsonString());

        // They are never given for a version that wasn't validated.
        var variant = loaded.Variant("en")!;
        Assert.Null(outcome.TargetsOf(loaded.WithPart(variant with { Published = variant.Published! with { Data = new JsonObject { ["heading"] = "Other" } } }), Key));
        Assert.Equal([TargetId], outcome.TargetsOf(loaded.WithPart(variant with { Published = variant.Published! with { Number = 7 } }), Key));
    }

    [Fact]
    public void Validation_looks_through_copies_so_what_is_stored_stays_as_small_as_it_was_read()
    {
        var schema = ContentSchema.Parse(ManifestFor("sha256:unopened", computed: false));
        var ctx = NewContext(schema);
        var many = "{ " + string.Join(", ", Enumerable.Range(0, 500).Select(i => $"\"k{i}\": {{ \"v\": {i} }}")) + " }";
        var data = JsonNode.Parse($$"""{ "slug": "a", "related": { "id": "{{TargetId}}", "type": "page", "more": {{many}} } }""")!.AsObject();
        var loaded = Loaded(schema, sharedDrafts: false, invariantData: data);
        var outcome = new EntryOutcome(new EntryPlan(loaded), loaded, [(loaded.Invariant, loaded.Invariant)]);
        CopyOf(data); // compiled

        outcome.FindReferences(ctx, [Key]);
        Assert.Equal([TargetId], outcome.References!.Targets[Key]);
        Publishing.References(ctx, loaded, [Key]);
        // The rows of the version's references come of the same look, and the copy looked through is kept until the entry is validated.
        Assert.Equal([TargetId], outcome.VersionReferences(schema, loaded.Invariant.Schema, loaded.Invariant.Published!).Select(r => r.Target));
        Assert.Same(outcome.Looked(PartRow.Invariant), outcome.Looked(PartRow.Invariant));
        Assert.NotSame(data, outcome.Looked(PartRow.Invariant));

        // Copying a value nobody looked inside allocates the same however much is in it.
        Assert.InRange(CopyOf(data), 0, 4_000);
        Assert.Equal(500 * 499 / 2, data["related"]!["more"]!.AsObject().Sum(p => (int)p.Value!["v"]!));
        Assert.InRange(CopyOf(data), 40_000, long.MaxValue);

        static long CopyOf(JsonObject value)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            value.DeepClone();
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
    }

    [Fact]
    public void Draft_values_overlay_the_shared_draft_while_published_values_do_not()
    {
        var schema = ContentSchema.Parse(Manifest);
        var loaded = Loaded(schema, sharedDrafts: true);

        var published = DocumentAssembly.Merge(loaded, "en", draft: false);
        var draft = DocumentAssembly.Merge(loaded, "en", draft: true);

        Assert.Equal("a", (string?)published.Fields["slug"]);
        Assert.Equal("Hello", (string?)published.Fields["heading"]);
        Assert.Equal("World", (string?)draft.Fields["summary"]);
        Assert.Equal("Draft slug", (string?)draft.Fields["slug"]);
        Assert.Equal("Draft heading", (string?)draft.Fields["heading"]);
        Assert.False(draft.Upgraded.ContainsKey("future"));
        Assert.Equal(7, (int?)draft.Fields["future"]);
    }

    [Fact]
    public void Computed_values_are_added_in_both_paths_without_changing_the_route_values_of_a_draft()
    {
        var schema = ContentSchema.Parse(ManifestFor("sha256:computed", computed: true));
        var ctx = NewContext(schema, [new ContentTypeInfo<JsonObject>("page", v => v, f => f, Line)]);
        var sys = new DocumentAssembly.Sys(VersionId, EntryStatus.Published, "/a", null, Now, Now.AddDays(-1), Now.AddDays(-2));

        var plain = Loaded(schema, sharedDrafts: false, invariantData: new JsonObject
        {
            ["slug"] = "a", ["related"] = new JsonObject { ["id"] = TargetId.ToString() },
        });
        var plainPublished = DocumentAssembly.Merge(plain, "en", draft: false);
        Assert.False(plainPublished.CarriesUnknown);
        Assert.Same(plainPublished.Upgraded, plainPublished.Fields);
        var plainPublishedBody = DocumentAssembly.Publish(ctx, plain, Key, plainPublished, sys, computed: null);
        Assert.False(plainPublishedBody.CarriesUnknown);
        var plainDraft = DocumentAssembly.Merge(plain, "en", draft: true);
        Assert.False(plainDraft.CarriesUnknown);
        Assert.NotSame(plainDraft.Upgraded, plainDraft.Fields);
        var plainDraftBody = DocumentAssembly.Draft(ctx, plain, Key, plainDraft, sys);
        Assert.False(plainDraft.Upgraded.ContainsKey("line"));
        Assert.Equal("Line: Hello", (string?)plainDraft.Fields["line"]);
        Assert.Equal(plainPublishedBody.DocumentJson, plainDraftBody.DocumentJson);
        Assert.Equal(["slug", "heading", "summary", "related", "line"],
            JsonNode.Parse(plainPublishedBody.DocumentJson)!["fields"]!.AsObject().Select(p => p.Key));

        var carried = Loaded(schema, sharedDrafts: false);
        var carriedPublished = DocumentAssembly.Merge(carried, "en", draft: false);
        Assert.True(carriedPublished.CarriesUnknown);
        var carriedPublishedBody = DocumentAssembly.Publish(ctx, carried, Key, carriedPublished, sys, computed: null);
        Assert.True(carriedPublishedBody.CarriesUnknown);
        var carriedDraft = DocumentAssembly.Merge(carried, "en", draft: true);
        Assert.True(carriedDraft.CarriesUnknown);
        Assert.NotSame(carriedDraft.Upgraded, carriedDraft.Fields);
        var carriedDraftBody = DocumentAssembly.Draft(ctx, carried, Key, carriedDraft, sys);
        Assert.False(carriedDraft.Upgraded.ContainsKey("future"));
        Assert.False(carriedDraft.Upgraded.ContainsKey("line"));
        Assert.Equal(carriedPublishedBody.DocumentJson, carriedDraftBody.DocumentJson);
        Assert.Equal(["slug", "heading", "summary", "related", "future", "line"],
            JsonNode.Parse(carriedPublishedBody.DocumentJson)!["fields"]!.AsObject().Select(p => p.Key));
        Assert.Equal("Line: Hello", (string?)JsonNode.Parse(carriedPublishedBody.DocumentJson)!["fields"]!["line"]);
    }

    [Fact]
    public void Older_model_storing_uses_the_applied_shape_and_copies_the_computed_value()
    {
        var hostSchema = ContentSchema.Parse(ManifestFor("sha256:older", computed: true));
        var storedSchema = ContentSchema.Parse(ManifestFor("sha256:newer", computed: true, extra: true, titleField: "extra"));
        var view = new SchemaView(hostSchema) { Stored = storedSchema, IsApplied = true, AppliedHash = storedSchema.Hash };
        var ctx = NewContext(hostSchema, [new ContentTypeInfo<JsonObject>("page", v => v, f => f, Line)], view);
        var loaded = Loaded(hostSchema, sharedDrafts: false, invariantData: new JsonObject
        {
            ["slug"] = "a", ["related"] = new JsonObject { ["id"] = TargetId.ToString() }, ["extra"] = "from newer", ["future"] = 7,
        });

        var values = DocumentAssembly.Merge(loaded, "en", draft: false);
        Assert.True(values.CarriesUnknown);
        var body = DocumentAssembly.Publish(ctx, loaded, Key, values,
            new DocumentAssembly.Sys(VersionId, EntryStatus.Published, "/a", null, Now, Now.AddDays(-1), Now.AddDays(-2)), computed: null);

        Assert.True(body.CarriesUnknown);
        Assert.Equal("from newer", body.Title);
        var document = JsonNode.Parse(body.DocumentJson)!.AsObject();
        Assert.Equal("from newer", (string?)document["sys"]!["title"]);
        Assert.Equal(["slug", "heading", "summary", "related", "extra", "line"], document["fields"]!.AsObject().Select(p => p.Key));
        Assert.Equal("from newer", (string?)document["fields"]!["extra"]);
        Assert.Equal("Line: Hello", (string?)document["fields"]!["line"]);
        Assert.False(document["fields"]!.AsObject().ContainsKey("future"));
    }

    [Fact]
    public void A_published_document_requires_a_version_and_both_publish_times()
    {
        var schema = ContentSchema.Parse(Manifest);
        var ctx = NewContext(schema);
        var loaded = Loaded(schema, sharedDrafts: false);
        var values = DocumentAssembly.Merge(loaded, "en", draft: false);

        void Rejects(DocumentAssembly.Sys sys) =>
            Assert.Throws<ArgumentException>(() => DocumentAssembly.Publish(ctx, loaded, Key, values, sys, computed: null));

        Rejects(new DocumentAssembly.Sys(null, EntryStatus.Published, "/a", null, Now, Now, Now));
        Rejects(new DocumentAssembly.Sys(VersionId, EntryStatus.Published, "/a", null, Now, null, Now));
        Rejects(new DocumentAssembly.Sys(VersionId, EntryStatus.Published, "/a", null, Now, Now, null));
    }

    [Fact]
    public void A_draft_document_serializes_as_the_json_node_tree_did()
    {
        var schema = ContentSchema.Parse(Manifest);
        var ctx = NewContext(schema);
        var loaded = Loaded(schema, sharedDrafts: false);
        const string Heading = "Blåbær <b>&'\"</b> 😀";
        const string Summary = "é\nline";
        var draftValues = DocumentAssembly.Merge(loaded, "en", draft: true);
        draftValues.Fields["heading"] = Heading;
        draftValues.Fields["summary"] = Summary;
        var publishedValues = DocumentAssembly.Merge(loaded, "en", draft: false);
        publishedValues.Fields["heading"] = Heading;
        publishedValues.Fields["summary"] = Summary;
        var alternates = new Dictionary<string, string>(StringComparer.Ordinal) { ["nb"] = "/nb/café" };
        var sys = new DocumentAssembly.Sys(VersionId, EntryStatus.Changed, "/café", alternates, Now, Now.AddDays(-1), Now.AddDays(-2));
        var published = DocumentAssembly.Publish(ctx, loaded, Key, publishedValues, sys, computed: null);
        var expected = JsonNode.Parse(published.DocumentJson)!.AsObject();
        var draft = DocumentAssembly.Draft(ctx, loaded, Key, draftValues, sys);
        Assert.Equal(expected.ToJsonString(), draft.DocumentJson);

        var unpublishedSys = sys with { Version = null, Status = EntryStatus.Unpublished, Url = null, PublishedAt = null, FirstPublishedAt = null };
        var unpublished = DocumentAssembly.Draft(ctx, loaded, Key, draftValues, unpublishedSys);
        var expectedUnpublished = expected.DeepClone().AsObject();
        expectedUnpublished["sys"]!["version"] = null;
        expectedUnpublished["sys"]!["status"] = "unpublished";
        expectedUnpublished["sys"]!["url"] = null;
        expectedUnpublished["sys"]!["publishedAt"] = null;
        expectedUnpublished["sys"]!["firstPublishedAt"] = null;
        Assert.Equal(expectedUnpublished.ToJsonString(), unpublished.DocumentJson);
    }

    [Fact]
    public void A_draft_document_of_a_never_published_part_has_no_version_or_publish_times()
    {
        var schema = ContentSchema.Parse(Manifest);
        var type = schema.FindType("page")!;
        var ctx = NewContext(schema);
        var entry = new EntryRow(EntryId, "page", "main", "active", Now.AddDays(-5), Actor.System.ToRef());
        var invariant = new PartState(type.Invariant, Part(EntryId, PartRow.Invariant, published: null), Draft(EntryId, PartRow.Invariant, "slug", "fresh"), Published: null);
        var variant = new PartState(type.Variant, Part(EntryId, "en", published: null), Draft(EntryId, "en", "heading", "Fresh"), Published: null);
        var loaded = new LoadedEntry(entry, type, invariant, new Dictionary<string, PartState>(StringComparer.Ordinal) { ["en"] = variant }, Placement: null);

        var values = DocumentAssembly.Merge(loaded, "en", draft: true);
        var body = DocumentAssembly.Draft(ctx, loaded, Key, values, new DocumentAssembly.Sys(
            null, EntryStatus.Unpublished, null, null, Now, null, null));
        var document = JsonNode.Parse(body.DocumentJson)!.AsObject();
        Assert.Null(document["sys"]!["version"]);
        Assert.Null(document["sys"]!["publishedAt"]);
        Assert.Null(document["sys"]!["firstPublishedAt"]);
        Assert.Equal("unpublished", (string?)document["sys"]!["status"]);
        Assert.Equal("fresh", (string?)document["fields"]!["slug"]);
        Assert.Equal("Fresh", (string?)document["fields"]!["heading"]);
    }

    private static LoadedEntry Loaded(ContentSchema schema, bool sharedDrafts, Guid? parent = null, JsonObject? invariantData = null)
    {
        var type = schema.FindType("page")!;
        var entry = new EntryRow(EntryId, "page", "main", "active", Now.AddDays(-5), Actor.System.ToRef());
        var invariantVersion = Version(EntryId, PartRow.Invariant, invariantData ?? new JsonObject
        {
            ["slug"] = "a", ["related"] = new JsonObject { ["id"] = TargetId.ToString() }, ["future"] = 7,
        });
        var invariant = new PartState(type.Invariant,
            Part(EntryId, PartRow.Invariant, invariantVersion),
            sharedDrafts ? Draft(EntryId, PartRow.Invariant, "slug", "Draft slug") : null,
            invariantVersion);
        var variantVersion = Version(EntryId, "en", new JsonObject { ["heading"] = "Hello", ["summary"] = "World" });
        var variant = new PartState(type.Variant,
            Part(EntryId, "en", variantVersion),
            sharedDrafts ? Draft(EntryId, "en", "heading", "Draft heading") : null,
            variantVersion);
        var placement = parent is { } parentId ? new PlacementRow(EntryId, parentId, "sort", "main") : null;
        return new LoadedEntry(entry, type, invariant, new Dictionary<string, PartState>(StringComparer.Ordinal) { ["en"] = variant }, placement);
    }

    private static VersionRow Version(Guid entry, string locale, JsonObject data) =>
        new(VersionId, entry, locale, 1, VersionRow.Published, data, null, "sha256:docs", [], null, Actor.System.ToRef(), Now.AddDays(-1));

    private static PartRow Part(Guid entry, string locale, VersionRow? published) =>
        new(entry, locale, published?.Id, published?.CreatedAt, published?.CreatedAt, 1, new JsonObject(), Now.AddDays(-5), published?.CreatedAt ?? Now);

    private static DraftRow Draft(Guid entry, string locale, string field, string value) =>
        new(entry, locale, null, 2, new JsonObject { [field] = value }, null, [field], new JsonObject(), [], Actor.System.ToRef(), Now);

    private static OperationContext NewContext(ContentSchema schema, IReadOnlyList<IContentTypeInfo>? types = null, SchemaView? view = null)
    {
        var content = DispatchProxy.Create<IContentStore, DoNothing>();
        return new OperationContext(CoreOperations.Descriptors[0], Actor.System, dryRun: false, TimeProvider.System,
            new TestSession(content), new SchemaRegistry(new ContentModel(schema.Json, schema.Hash, types ?? [], []), []),
            new DefaultChangesetPolicy(), new EmptyServices(), view: view);
    }

    private sealed class TestSession(IContentStore content) : IStorageSession
    {
        public IContentStore Content => content;
        public ISchemaStore Schema => throw new NotSupportedException();
        public IEventStore Events => throw new NotSupportedException();
        public IOperationStore Operations => throw new NotSupportedException();
        public IPlatformStore Platform => throw new NotSupportedException();
        public IIdentityStore Identity => throw new NotSupportedException();
        public IStatisticsStore Statistics => throw new NotSupportedException();
        public ValueTask CommitAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask RollbackAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class EmptyServices : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private class DoNothing : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => throw new NotSupportedException(targetMethod?.Name);
    }
}
