namespace Aronia.Cli.Skill;

/// <summary>A field kind's value in a plan, with example values a test applies to the test model (docs/spec/08-agents.md#skills-and-agent-documentation).</summary>
/// <param name="Label">The kind column, as the reference prints it.</param>
/// <param name="Kinds">The manifest kinds the row covers.</param>
/// <param name="Value">The value column, as Markdown.</param>
/// <param name="Examples">Plan values the table promises are accepted; <c>{{name}}</c> in <see cref="FieldValueExample.Json"/> is filled by the test.</param>
/// <param name="Refusals">Plan values the table says are not accepted.</param>
internal sealed record FieldValueRow(
    string Label,
    IReadOnlyList<string> Kinds,
    string Value,
    IReadOnlyList<FieldValueExample> Examples,
    IReadOnlyList<FieldValueRefusal> Refusals);

/// <summary>An accepted plan value for a field kind, named by its shape.</summary>
internal sealed record FieldValueExample(string Kind, string Name, string Json);

/// <summary>A plan value the table says isn't accepted, or the reason a list item can't be null, and the problem expected.</summary>
internal sealed record FieldValueRefusal(string Kind, string Name, string Json, string Code = "validation", string Reason = "fieldInvalid");

/// <summary>
/// The rows of reference.md's Values table. Both the reference and the integration test that applies every value to the
/// test model read this one list, so the table can't drift from what the normaliser accepts.
/// </summary>
internal static class FieldValueTable
{
    public static readonly IReadOnlyList<FieldValueRow> Rows =
    [
        new("text, slug, enum", ["text", "slug", "enum"], """`"…"` (an enum's camelCase key)""",
            [
                new("text", "text", "\"Hello\""),
                new("slug", "slug", "\"about_us--2\""),
                new("enum", "enum", "\"inReview\""),
            ],
            []),
        new("number, boolean", ["number", "boolean"], "`42`, `true`",
            [
                new("number", "number", "42"),
                new("boolean", "boolean", "true"),
            ],
            []),
        new("decimal", ["decimal"], """`"19.99"`""",
            [new("decimal", "decimal", "\"19.99\"")],
            []),
        new("date, time, instant", ["date", "time", "instant"], """`"2027-03-01"`, `"09:30:00"`, `"2027-03-01T09:30:00Z"`""",
            [
                new("date", "date", "\"2027-03-01\""),
                new("time", "time", "\"09:30:00\""),
                new("instant", "instant", "\"2027-03-01T09:30:00Z\""),
            ],
            []),
        new("geo", ["geo"], """`{ "lat": 59.9, "lng": 10.7 }`""",
            [new("geo", "geo", """{ "lat": 59.9, "lng": 10.7 }""")],
            []),
        new("list", ["list"], "`[ … ]` of the item's value, no nulls",
            [new("list", "list", """["one", "two"]""")],
            [new("list", "nullItem", """["one", null]""")]),
        new("richText", ["richText"], """`{ "$markdown": "…" }`, `{ "$markdown": "@texts/a.md" }`, `{ "$html": "…" }`, `{ "$html": "@texts/page.html" }` (CLI), or the document itself""",
            [
                new("richText", "inline", """{ "$markdown": "## Hello" }"""),
                new("richText", "file", """{ "$markdown": "@texts/a.md" }"""),
                new("richText", "html", """{ "$html": "<h2>Hello</h2>" }"""),
                new("richText", "htmlFile", """{ "$html": "@texts/page.html" }"""),
                new("richText", "document", """{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [ { "type": "text", "text": "Hello" } ] } ] }"""),
            ],
            []),
        new("link", ["link"], """`{ "kind": "internal", "ref": { "$key": "about" }, "anchor": "team", "query": "a=1" }` or `{ "kind": "external", "href": "https://…" }`""",
            [
                new("link", "internal", """{ "kind": "internal", "ref": { "$key": "about" }, "anchor": "team", "query": "a=1" }"""),
                new("link", "external", """{ "kind": "external", "href": "https://example.com" }"""),
            ],
            []),
        new("ref", ["ref"], """`{ "$key": "kari" }`, `{ "id": "…" }` or the id as a string. Not `{ "$id": … }`""",
            [
                new("ref", "key", """{ "$key": "kari" }"""),
                new("ref", "id", """{ "id": "{{id}}" }"""),
                new("ref", "string", "\"{{id}}\""),
            ],
            [new("ref", "notId", """{ "$id": "{{id}}" }""", "usage", "notSupported")]),
        new("refs", ["refs"], "`[ … ]` of those",
            [new("refs", "refs", """[ { "$key": "news" }, { "id": "{{tag2}}" }, "{{tag3}}" ]""")],
            []),
        new("asset", ["asset"], """as ref, or `{ "$asset": "@files/hero.jpg", "alt": "…" }`, which makes the asset too""",
            [
                new("asset", "ref", """{ "$key": "hero-image" }"""),
                new("asset", "asset", """{ "$asset": "@files/hero.jpg", "alt": "Hero" }"""),
            ],
            []),
        new("blob (only in an asset entry)", ["blob"], """`{ "$blob": "@files/hero.jpg" }`, or `{ "sha256": "…", "name": "hero.jpg" }`. Not `$asset`""",
            [
                new("blob", "file", """{ "$blob": "@files/hero.jpg" }"""),
                new("blob", "sha256", """{ "sha256": "{{sha256}}", "name": "hero.jpg" }"""),
            ],
            [new("blob", "notAsset", """{ "$asset": "@files/hero.jpg" }""")]),
        new("object", ["object"], "`{ … }`, its fields by key",
            [new("object", "object", """{ "title": "Search" }""")],
            []),
        new("objects", ["objects"], """`[ { "key"?, "fields": { … } } ]`""",
            [new("objects", "objects", """[ { "key": "link1", "fields": { "label": "One", "target": { "kind": "external", "href": "https://example.com" } } }, { "fields": { "label": "Two" } } ]""")],
            []),
        new("component", ["component"], """`{ "type": "quote", "key"?, "fields": { … } }`; a shared one `{ "type": "quote", "key"?, "ref": { "$key": "q1" } }`""",
            [
                new("component", "embedded", """{ "type": "hero", "key": "feat1", "fields": { "headline": "Feature" } }"""),
                new("component", "shared", """{ "type": "hero", "key": "feat2", "ref": { "$key": "shared-hero" } }"""),
            ],
            []),
        new("components", ["components"], "`[ … ]` of those",
            [new("components", "components", """[ { "type": "hero", "key": "sec1", "fields": { "headline": "One" } }, { "type": "hero", "key": "sec2", "fields": { "headline": "Two" } } ]""")],
            []),
        new("json", ["json"], """any JSON, such as `{ "key": "value" }` or `[ 1, 2 ]`""",
            [new("json", "json", """{ "key": "value" }""")],
            []),
    ];
}
