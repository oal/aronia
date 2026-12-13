using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Problems;
using Aronia.Reading;

namespace Aronia.Core.Tests;

/// <summary>
/// The shared rich-text fixtures in tests/fixtures/richtext, also run by @aronia-cms/richtext's tests, so the schema the
/// validator enforces and the TS types and renderers agree. <c>valid/*.json</c> is <c>{ description, doc, html,
/// text }</c>: the validator accepts <c>doc</c> (the TS side checks <c>html</c> and <c>text</c>).
/// <c>invalid/*.json</c> is <c>{ description, doc, pointer }</c>: the validator rejects <c>doc</c> at <c>pointer</c>,
/// for a field called <c>body</c>.
/// </summary>
public sealed class RichTextFixtureTests
{
    private static readonly string Fixtures = FindFixtures();

    public static TheoryData<string> Valid => [.. Names("valid")];

    public static TheoryData<string> Invalid => [.. Names("invalid")];

    public static TheoryData<string> MarkdownCases => [.. Names("markdown")];

    /// <summary>
    /// <c>markdown/*.json</c> is <c>{ description, markdown, doc, unsupported, roundTrip, keys? }</c>: the server's Markdown parser
    /// gives exactly the document <c>fromMarkdown</c> in <c>@aronia-cms/richtext</c> does, and the validator accepts it.
    /// <c>keys</c> (a plan's keys and their ids) resolves key links (<c>aronia:$key</c>) and writes them back.
    /// </summary>
    [Theory]
    [MemberData(nameof(MarkdownCases))]
    public void Parses_the_markdown_fixture_like_the_front_end(string name)
    {
        var fixture = Load("markdown", name);
        var result = Markdown.ToRichText((string)fixture["markdown"]!, keys: Keys(fixture));
        Assert.True(JsonNode.DeepEquals(fixture["doc"], result.Document), $"{name}:\nexpected {fixture["doc"]!.ToJsonString()}\nactual   {result.Document.ToJsonString()}");
        Assert.Equal(fixture["unsupported"]!.AsArray().Select(u => (string)u!), result.Unsupported);
        if (fixture["issues"] is JsonArray issues)
        {
            Assert.Equal(issues.Select(i => new MarkdownIssue((string)i!["kind"]!, (int)i["line"]!, (int)i["column"]!, (int)i["block"]!)), result.Issues);
        }
        // Components from directives are normalised by the write (their body goes into a field); here they pass as they are.
        RichTextValidator.Validate("body", result.Document, "", null, (node, _) => (JsonObject)node.DeepClone());
    }

    /// <summary>
    /// <see cref="MarkdownWriter"/> is <c>toMarkdown</c>: a round-trip fixture's document is written as its Markdown
    /// (internal links as <c>aronia:</c> refs), and what it writes for any fixture reads back as the same document.
    /// </summary>
    [Theory]
    [MemberData(nameof(MarkdownCases))]
    public void Writes_the_markdown_fixture_like_the_front_end(string name)
    {
        var fixture = Load("markdown", name);
        var doc = fixture["doc"]!.AsObject();
        var keys = fixture["keys"] as JsonObject;
        var written = MarkdownWriter.Write(doc, new MarkdownWriteOptions
        {
            InternalLinksAsRefs = true,
            KeyOf = keys is null ? null : id => keys.FirstOrDefault(p => string.Equals((string?)p.Value, id, StringComparison.OrdinalIgnoreCase)).Key,
        });
        if ((bool)fixture["roundTrip"]!)
        {
            Assert.Equal((string)fixture["markdown"]!, written);
        }
        var again = Markdown.ToRichText(written, keys: Keys(fixture)).Document;
        Assert.True(JsonNode.DeepEquals(doc, again), $"{name}:\nwrote    {written}\nexpected {doc.ToJsonString()}\nactual   {again.ToJsonString()}");
    }

    private static Func<string, Guid?>? Keys(JsonObject fixture) =>
        fixture["keys"] is JsonObject keys ? key => Guid.TryParse((string?)keys[key], out var id) ? id : null : null;

    /// <summary>A valid fixture's document is written as the Markdown it carries (internal links by their URL), as <c>toMarkdown</c> writes it.</summary>
    /// <summary><c>ToPlainText</c> is <c>toPlainText</c>: the fixture's <c>text</c>.</summary>
    [Theory]
    [MemberData(nameof(Valid))]
    public void Reads_the_text_of_the_fixture_like_the_front_end(string name)
    {
        var fixture = Load("valid", name);
        Assert.Equal((string?)fixture["text"], RichText.FromJson(fixture["doc"]!.AsObject()).ToPlainText());
    }

    [Theory]
    [MemberData(nameof(Valid))]
    public void Writes_the_valid_fixture_as_its_markdown(string name)
    {
        var fixture = Load("valid", name);
        Assert.Equal((string)fixture["markdown"]!, MarkdownWriter.Write(fixture["doc"]!.AsObject()));
    }

    /// <summary>The twin of <c>toMarkdown</c>'s test in @aronia-cms/richtext: a component's one document field is its body; a list field or a shared component can't be said.</summary>
    [Fact]
    public void Writes_a_component_as_a_directive_when_markdown_can_say_it()
    {
        const string Body = """{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [ { "type": "text", "text": "Hi" } ] } ] }""";
        var doc = JsonNode.Parse($$"""
            { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [
              { "type": "component", "attrs": { "key": "a", "componentType": "card", "fields": { "title": "Two words", "body": {{Body}} } } },
              { "type": "component", "attrs": { "key": "b", "componentType": "card", "fields": { "title": null, "body": {{Body}}, "tags": ["x"] } } },
              { "type": "component", "attrs": { "key": "c", "componentType": "card", "fields": { "title": "x", "body": {{Body}} }, "ref": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" } } ] }
            """)!.AsObject();
        Assert.Equal(":::card{#a title=\"Two words\"}\nHi\n:::", MarkdownWriter.Write(doc));
        Assert.Equal("> Two words", MarkdownWriter.Write(doc, new MarkdownWriteOptions { Component = attrs => (string?)attrs["key"] == "a" ? "> Two words" : "" }));
    }

    public static TheoryData<string> AdversarialCases =>
        [.. Load("markdown/adversarial", "cases")["cases"]!.AsArray().Select(c => (string)c!["name"]!)];

    /// <summary>
    /// <c>markdown/adversarial/cases.json</c>: inputs up to the <c>$markdown</c> limit built from repeated parts. Each parses
    /// (or is refused as too large) like <c>fromMarkdown</c> does, under the ceiling and in time linear in its size (at most
    /// <c>maxGrowth</c> times as long as the input with every repeat count quartered: a wall-clock bound alone failed on
    /// slower CI runners), and its document stays within the validator's depth.
    /// </summary>
    [Theory]
    [MemberData(nameof(AdversarialCases))]
    public void Parses_the_adversarial_input_in_bounded_time(string name)
    {
        var fixtures = Load("markdown/adversarial", "cases");
        var fixture = fixtures["cases"]!.AsArray().Single(c => (string)c!["name"]! == name)!;
        string Build(int divisor) => string.Concat(fixture["parts"]!.AsArray().Select(p =>
            string.Concat(Enumerable.Repeat((string)p![0]!, Math.Max(1, (int)p[1]! / divisor)))));
        var input = Build(1);
        var quarter = Build(4);
        Assert.True(input.Length <= Markdown.MaxLength + 1, $"{name} is {input.Length} characters");
        var maxNodes = (int)(fixture["maxNodes"] ?? fixtures["maxNodes"])!;
        // A case with keys resolves its key links with them (a plan's apply).
        var keys = Keys(fixture.AsObject());
        MarkdownResult? result = null;
        // Each parse runs in a no-GC region where it can: collecting a growing document tree costs more than linear time
        // (the parse itself measured linear with the collector out of the way), and that cost is the runtime's, not the parser's.
        double Time(string text, out MarkdownResult? parsed)
        {
            GC.Collect();
            var noGc = GC.TryStartNoGCRegion(240_000_000);
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                parsed = Markdown.ToRichText(text, maxNodes, keys);
            }
            catch (MarkdownTooLargeException)
            {
                parsed = null;
            }
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (noGc && System.Runtime.GCSettings.LatencyMode == System.Runtime.GCLatencyMode.NoGCRegion)
            {
                try
                {
                    GC.EndNoGCRegion();
                }
                catch (InvalidOperationException)
                {
                    // Allocations elsewhere in the process outgrew the region and a collection ended it.
                }
            }
            return elapsed;
        }
        // The best of three runs at each size, interleaved, so a collection or a busy machine counts against both alike.
        double best = double.MaxValue, bestQuarter = double.MaxValue;
        for (var run = 0; run < 3; run++)
        {
            best = Math.Min(best, Time(input, out result));
            bestQuarter = Math.Min(bestQuarter, Time(quarter, out _));
        }
        Assert.True(best < (int)fixtures["maxMilliseconds"]!, $"{name} took {best:F0} ms");
        var growth = best / Math.Max(bestQuarter, 5);
        Assert.True(growth <= (double)fixtures["maxGrowth"]!,
            $"{name} took {best:F0} ms, {growth:F1} times as long as at a quarter of its size ({bestQuarter:F0} ms): not linear");
        if ((string?)fixture["error"] == "tooLarge")
        {
            Assert.Null(result);
            return;
        }
        Assert.NotNull(result);
        Assert.Equal((int)fixture["blocks"]!, result.Document["content"]!.AsArray().Count);
        Assert.Equal((int)fixture["depth"]!, Depth(result.Document));
        Assert.True(Depth(result.Document) <= RichTextValidator.MaxDepth);
        Assert.Equal(fixture["unsupported"]!.AsArray().Select(u => (string)u!), result.Unsupported);
    }

    private static int Depth(JsonObject node)
    {
        var deepest = 1;
        var pending = new Stack<(JsonObject Node, int Depth)>([(node, 1)]);
        while (pending.TryPop(out var item))
        {
            deepest = Math.Max(deepest, item.Depth);
            foreach (var child in (item.Node["content"] as JsonArray ?? []).OfType<JsonObject>())
            {
                pending.Push((child, item.Depth + 1));
            }
        }
        return deepest;
    }

    [Theory]
    [MemberData(nameof(Valid))]
    public void Accepts_the_valid_fixture(string name)
    {
        var doc = Load("valid", name)["doc"]!;
        var result = RichTextValidator.Validate("body", doc);
        Assert.True(JsonNode.DeepEquals(doc, result));
    }

    [Theory]
    [MemberData(nameof(Invalid))]
    public void Rejects_the_invalid_fixture_at_its_pointer(string name)
    {
        var fixture = Load("invalid", name);
        var e = Assert.Throws<ProblemException>(() => RichTextValidator.Validate("body", fixture["doc"]!));
        Assert.Equal(ProblemCode.Validation, e.Problem.Code);
        Assert.Equal((string?)fixture["pointer"], Assert.Single(e.Problem.Errors).Pointer);
    }

    [Fact]
    public void There_are_fixtures() => Assert.True(Names("valid").Count() >= 3 && Names("invalid").Count() >= 5 && Names("markdown").Count() >= 8);

    private static JsonObject Load(string kind, string name) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(Fixtures, kind, name + ".json")))!.AsObject();

    private static IEnumerable<string> Names(string kind) =>
        Directory.GetFiles(Path.Combine(Fixtures, kind), "*.json").Select(f => Path.GetFileNameWithoutExtension(f)!).Order(StringComparer.Ordinal);

    private static string FindFixtures()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Aronia.slnx")))
            {
                return Path.Combine(dir.FullName, "tests", "fixtures", "richtext");
            }
        }
        throw new InvalidOperationException("Can't find the repository root (Aronia.slnx).");
    }
}
