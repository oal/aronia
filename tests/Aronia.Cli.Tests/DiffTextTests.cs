using System.Text.Json.Nodes;
using Aronia.Cli.Commands;

namespace Aronia.Cli.Tests;

/// <summary><c>aronia cs diff</c> as text (<see cref="DiffText"/>): each changed field as before → after, per locale.</summary>
public sealed class DiffTextTests
{
    private const string Kari = "0195f3a2-0000-7000-8000-000000000001";
    private const string Ola = "0195f3a2-0000-7000-8000-000000000002";
    private const string Home = "0195f3a2-0000-7000-8000-000000000003";
    private const string News = "0195f3a2-0000-7000-8000-000000000004";
    private const string Gone = "0195f3a2-0000-7000-8000-000000000005";

    private static JsonObject Doc(string text) => JsonNode.Parse($$"""
        { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [ { "type": "text", "text": "{{text}}" } ] } ] }
        """)!.AsObject();

    private static JsonObject Change(string path, JsonNode? before, JsonNode? after, string? component = null) =>
        new() { ["path"] = path, ["before"] = before, ["after"] = after, ["component"] = component };

    private static JsonObject Ref(string id, string type) => new() { ["id"] = id, ["type"] = type };

    private static JsonObject Part(string? locale, params JsonObject[] changes) =>
        new() { ["locale"] = locale, ["changes"] = new JsonArray(changes), ["conflicts"] = new JsonArray() };

    private static JsonObject Entry(string id, string type, string? title, bool created, JsonObject[] parts, params (string Kind, string? Locale)[] changes) => new()
    {
        ["entry"] = id,
        ["type"] = type,
        ["title"] = title,
        ["created"] = created,
        ["parts"] = new JsonArray(parts),
        ["changes"] = new JsonArray([.. changes.Select(c => (JsonNode)new JsonObject { ["kind"] = c.Kind, ["locale"] = c.Locale })]),
    };

    private static JsonObject Diff(params JsonObject[] entries) => new()
    {
        ["changeset"] = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01",
        ["contentHash"] = "sha256:0f1e2d",
        ["entries"] = new JsonArray(entries),
        ["total"] = entries.Length,
        ["next"] = null,
        ["state"] = "open",
        ["review"] = new JsonObject { ["approved"] = false, ["approvalStale"] = false },
    };

    [Fact]
    public void Each_changed_field_is_a_line_with_before_and_after_per_locale()
    {
        var article = "0195f3a2-0000-7000-8000-0000000000a1";
        var longText = new string('x', 100);
        var diff = Diff(
            Entry(article, "article", "Hello, world", false,
            [
                Part(null, Change("author", Ref(Kari, "author"), Ref(Ola, "author")), Change("tags", new JsonArray(), new JsonArray(Ref(Gone, "tag")))),
                Part("en",
                    Change("heading", "Hello", "Hello, world"),
                    Change("summary", "Short", longText),
                    Change("body", Doc("Why Aronia matters"), Doc("Why Aronia really matters")),
                    Change("sections[k:start].callToAction", new JsonObject { ["kind"] = "internal", ["ref"] = Ref(Home, "landingPage"), ["anchor"] = "top", ["query"] = "tab=1" }, null, "hero"),
                    Change("sections[k:new]", null, new JsonObject { ["type"] = "quote", ["key"] = "new", ["fields"] = new JsonObject() }),
                    Change("sections#order", new JsonArray(), new JsonArray())),
                Part("nb", Change("heading", "Hei", "Hei, verden")),
            ]));
        var names = new DiffNames();
        names.Titles[Kari] = "Kari Nordmann";
        names.Titles[Ola] = "Ola Nordmann";
        names.Titles[Home] = "Home";

        var text = DiffText.Text(diff, names);

        Assert.StartsWith("changeset 0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01  [open]  1 entry\ncontentHash: sha256:0f1e2d\n", text, StringComparison.Ordinal);
        Assert.Contains($"\narticle \"Hello, world\"  {article}\n", text, StringComparison.Ordinal);
        Assert.Contains("\n  author: Kari Nordmann → Ola Nordmann\n", text, StringComparison.Ordinal);
        // A reference whose title wasn't read shows its type and id.
        Assert.Contains($"\n  tags: (empty) → tag {Gone}\n", text, StringComparison.Ordinal);
        Assert.Contains("\n  [en] heading: \"Hello\" → \"Hello, world\"\n", text, StringComparison.Ordinal);
        Assert.Contains($"\n  [en] summary: \"Short\" → \"{new string('x', DiffText.ValueLength)}…\"\n", text, StringComparison.Ordinal);
        Assert.Contains("\n  [en] body: rich text changed (+7/−0 chars)\n", text, StringComparison.Ordinal);
        Assert.Contains("\n  [en] sections[k:start].callToAction: link to Home?tab=1#top → (none)\n", text, StringComparison.Ordinal);
        Assert.Contains("\n  [en] sections[k:new]: added (quote)\n", text, StringComparison.Ordinal);
        Assert.Contains("\n  [en] sections: reordered\n", text, StringComparison.Ordinal);
        Assert.EndsWith("\n  [nb] heading: \"Hei\" → \"Hei, verden\"", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Created_deleted_moved_and_unpublished_entries_say_so()
    {
        var created = "0195f3a2-0000-7000-8000-0000000000b1";
        var deleted = "0195f3a2-0000-7000-8000-0000000000b2";
        var moved = "0195f3a2-0000-7000-8000-0000000000b3";
        var reordered = "0195f3a2-0000-7000-8000-0000000000b4";
        var unpublished = "0195f3a2-0000-7000-8000-0000000000b5";
        var diff = Diff(
            Entry(created, "author", "Per", true, [Part(null, Change("name", null, "Per")), Part("en", Change("bio", null, Doc("Writes.")))]),
            Entry(deleted, "tag", "Releases", false, [], ("delete", null)),
            Entry(moved, "landingPage", "About", false, [], ("move", null)),
            Entry(reordered, "landingPage", "Contact", false, [], ("move", null)),
            Entry(unpublished, "landingPage", "Old", false, [], ("unpublish", "nb")));
        var names = new DiffNames();
        names.Titles[Home] = "Home";
        names.Titles[News] = "News";
        names.Parents[moved] = (Home, News);
        names.Parents[reordered] = (Home, Home);

        var text = DiffText.Text(diff, names);

        Assert.Contains($"\nauthor \"Per\"  {created}  created\n  name: \"Per\"\n  [en] bio: rich text (7 chars)\n", text, StringComparison.Ordinal);
        Assert.Contains($"\ntag \"Releases\"  {deleted}  deleted\n", text, StringComparison.Ordinal);
        Assert.Contains($"\nlandingPage \"About\"  {moved}\n  moved: parent Home → News\n", text, StringComparison.Ordinal);
        Assert.Contains($"\nlandingPage \"Contact\"  {reordered}\n  moved among its siblings under Home\n", text, StringComparison.Ordinal);
        Assert.EndsWith($"\nlandingPage \"Old\"  {unpublished}\n  unpublished [nb]", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Conflicts_and_an_empty_page_are_shown()
    {
        var entry = Entry("0195f3a2-0000-7000-8000-0000000000c1", "article", "Hello", false, [Part("en", Change("heading", "A", "B"))]);
        entry["parts"]![0]!["conflicts"] = new JsonArray(new JsonObject { ["field"] = "heading", ["theirs"] = "C", ["mine"] = "B" });
        Assert.Contains("\n  [en] conflict on heading: published now \"C\", this draft \"B\"", DiffText.Text(Diff(entry), new DiffNames()), StringComparison.Ordinal);
        Assert.EndsWith("0 entries\ncontentHash: sha256:0f1e2d\n\n(no changes)", DiffText.Text(Diff(), new DiffNames()), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Same", "Same", "rich text changed (formatting only)")]
    [InlineData("Hello world", "Hello, world", "rich text changed (+1/−0 chars)")]
    [InlineData("A long paragraph", "A paragraph", "rich text changed (+0/−5 chars)")]
    [InlineData("abc", "xyz", "rich text changed (+3/−3 chars)")]
    public void Rich_text_changes_count_the_characters_between_the_common_start_and_end(string before, string after, string expected) =>
        Assert.Equal(expected, DiffText.RichTextChange(before, after));
}
