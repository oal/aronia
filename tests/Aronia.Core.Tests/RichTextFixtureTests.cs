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

    public static TheoryData<string> HtmlCases => [.. Names("html-input")];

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
    /// <c>html-input/*.json</c> is <c>{ description, html, doc, unsupported, issues?, omittedIssues?, allow? }</c>: the core's
    /// HTML conversion gives exactly the document and issues, and the validator accepts it.
    /// <c>allow</c> (nodes and marks) is the field's allow-list; what it doesn't allow is unwrapped or dropped and reported.
    /// </summary>
    [Theory]
    [MemberData(nameof(HtmlCases))]
    public void Parses_the_html_fixture(string name)
    {
        var fixture = Load("html-input", name);
        HtmlAllow? allow = fixture["allow"] is JsonObject rules
            ? new HtmlAllow((rules["nodes"] as JsonArray)?.Select(n => (string)n!).ToList(), (rules["marks"] as JsonArray)?.Select(m => (string)m!).ToList())
            : null;
        var result = Html.ToRichText((string)fixture["html"]!, allow: allow);
        Assert.True(JsonNode.DeepEquals(fixture["doc"], result.Document), $"{name}:\nexpected {fixture["doc"]!.ToJsonString()}\nactual   {result.Document.ToJsonString()}");
        Assert.Equal(fixture["unsupported"]!.AsArray().Select(u => (string)u!), result.Unsupported);
        if (fixture["omittedIssues"] is JsonValue omitted)
        {
            Assert.Equal((int)omitted, result.OmittedIssues);
        }
        if (fixture["issues"] is JsonArray issues)
        {
            Assert.Equal(issues.Select(i => new HtmlIssue((string)i!["kind"]!, (string)i["name"]!, (int)i["line"]!, (int)i["column"]!, (int)i["block"]!)), result.Issues);
        }
        RichTextValidator.Validate("body", result.Document);
    }

    /// <summary>The validator's pointers, written only for problems and links, say where in nested content each one is.</summary>
    [Theory]
    [InlineData("""{"type":"bulletList","content":[{"type":"listItem","content":[{"type":"paragraph","content":[{"type":"text","text":"a","marks":[{"type":"bold"},{"type":"bold"}]}]}]}]}""", "/fields/body/content/1/content/0/content/0/content/0/marks/1")]
    [InlineData("""{"type":"paragraph","content":[{"type":"text","text":"a"},{"type":"text","text":"b","marks":[{"type":"link","attrs":{"kind":"external","href":"https://example.com","rel":"x"}}]}]}""", "/fields/body/content/1/content/1/marks/0/attrs/rel")]
    [InlineData("""{"type":"paragraph","content":[{"type":"text","text":"a\u0000"}]}""", "/fields/body/content/1/content/0/text")]
    [InlineData("""{"type":"heading","attrs":{"level":2,"colour":"red"},"content":[]}""", "/fields/body/content/1/attrs/colour")]
    [InlineData("""{"type":"blockquote","content":[{"type":"paragraph","content":[{"type":"text","text":"a","extra":1}]}]}""", "/fields/body/content/1/content/0/content/0/extra")]
    public void Points_at_the_node_a_problem_is_in(string block, string pointer)
    {
        var doc = JsonNode.Parse($$"""{"type":"doc","attrs":{"schemaVersion":1},"content":[{"type":"paragraph","content":[{"type":"text","text":"first"}]},{{block}}]}""")!;
        var ex = Assert.Throws<ProblemException>(() => RichTextValidator.Validate("body", doc));
        Assert.Equal(pointer, ex.Problem.Errors![0].Pointer);
    }

    /// <summary>An internal link is reported with the pointer to its <c>ref</c>.</summary>
    [Fact]
    public void Reports_an_internal_link_at_its_ref()
    {
        var doc = JsonNode.Parse("""{"type":"doc","attrs":{"schemaVersion":1},"content":[{"type":"paragraph","content":[{"type":"text","text":"a"},{"type":"text","text":"b","marks":[{"type":"bold"},{"type":"link","attrs":{"kind":"internal","ref":"0195f3a2-0000-7000-8000-000000000001"}}]}]}]}""")!;
        var links = new List<string>();
        RichTextValidator.Validate("body", doc, "/fields/body", (node, at) => links.Add($"{at} {node["id"]}"));
        Assert.Equal(["/fields/body/content/0/content/1/marks/1/attrs/ref 0195f3a2-0000-7000-8000-000000000001"], links);
    }

    /// <summary>
    /// A document a write made itself (Markdown's conversion) is validated in place: the same document, and the same
    /// internal links at the same pointers, as validating a copy of it.
    /// </summary>
    [Theory]
    [MemberData(nameof(MarkdownCases))]
    public void Validates_a_converted_document_in_place_as_a_copy(string name)
    {
        var fixture = Load("markdown", name);
        var converted = Markdown.ToRichText((string)fixture["markdown"]!, keys: Keys(fixture)).Document;
        var copiedLinks = new List<string>();
        var copied = RichTextValidator.Validate("body", converted, "/fields/body", (node, at) => copiedLinks.Add($"{at} {node.ToJsonString()}"),
            (node, at) => (JsonObject)node.DeepClone(), new RichTextBudget(RichTextValidator.DefaultMaxNodes));
        var inPlaceLinks = new List<string>();
        var inPlace = RichTextValidator.Validate("body", converted, "/fields/body", (node, at) => inPlaceLinks.Add($"{at} {node.ToJsonString()}"),
            (node, at) => (JsonObject)node.DeepClone(), new RichTextBudget(RichTextValidator.DefaultMaxNodes), copy: false);
        Assert.Same(converted, inPlace);
        Assert.Equal(copied.ToJsonString(), inPlace.ToJsonString());
        Assert.Equal(copiedLinks, inPlaceLinks);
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

    [Fact]
    public void Writes_a_new_tab_link_without_its_target_and_reports_it_dropped()
    {
        var doc = JsonNode.Parse("""
            { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [
              { "type": "text", "text": "Read", "marks": [ { "type": "link", "attrs": { "kind": "external", "href": "https://example.com", "newTab": true } } ] } ] } ] }
            """)!.AsObject();
        var warnings = new List<string>();
        Assert.Equal("[Read](https://example.com)", MarkdownWriter.Write(doc, new MarkdownWriteOptions { Warnings = warnings }));
        Assert.Equal(["newTab"], warnings);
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
    [Trait("Timing", "true")]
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

    public static TheoryData<string> HtmlAdversarialCases =>
        [.. Load("html-input/adversarial", "cases")["cases"]!.AsArray().Select(c => (string)c!["name"]!)];

    /// <summary>
    /// <c>html-input/adversarial/cases.json</c>: hostile HTML up to the <c>$html</c> limit built from repeated parts. Each
    /// parses (or is refused as too large) in time linear in its size (at most <c>maxGrowth</c> times as long as the input
    /// with every repeat count quartered), under the ceiling.
    /// </summary>
    [Theory]
    [MemberData(nameof(HtmlAdversarialCases))]
    [Trait("Timing", "true")]
    public void Parses_the_adversarial_html_in_bounded_time(string name)
    {
        var run = RunHtmlAdversarial(name);
        Assert.True(run.BestMilliseconds < (int)run.Fixtures["maxMilliseconds"]!, $"{name} took {run.BestMilliseconds:F0} ms");
        var growth = run.BestMilliseconds / Math.Max(run.BestQuarterMilliseconds, 5);
        Assert.True(growth <= (double)run.Fixtures["maxGrowth"]!,
            $"{name} took {run.BestMilliseconds:F0} ms, {growth:F1} times as long as at a quarter of its size ({run.BestQuarterMilliseconds:F0} ms): not linear");
    }

    /// <summary>
    /// Each of the same hostile HTML inputs allocates in linear proportion to its size (at most <c>maxGrowth</c> times as much
    /// as the input with every repeat count quartered), stays within the ceiling and the validator's depth, and is parsed or
    /// refused as too large.
    /// </summary>
    [Theory]
    [MemberData(nameof(HtmlAdversarialCases))]
    public void Parses_the_adversarial_html_with_linear_allocations(string name)
    {
        var run = RunHtmlAdversarial(name);
        Assert.True(run.BestBytes < (long)run.Fixtures["maxAllocatedBytes"]!, $"{name} allocated {run.BestBytes:N0} bytes");
        var byteGrowth = (double)run.BestBytes / Math.Max(run.BestQuarterBytes, 4096);
        Assert.True(byteGrowth <= (double)run.Fixtures["maxGrowth"]!,
            $"{name} allocated {run.BestBytes:N0} bytes, {byteGrowth:F1} times as much as at a quarter of its size ({run.BestQuarterBytes:N0} bytes): not linear");
        if ((string?)run.Fixture["error"] == "tooLarge")
        {
            Assert.Null(run.Result);
            return;
        }
        Assert.NotNull(run.Result);
        Assert.Equal((int)run.Fixture["blocks"]!, run.Result.Document["content"]!.AsArray().Count);
        Assert.Equal((int)run.Fixture["depth"]!, Depth(run.Result.Document));
        Assert.True(Depth(run.Result.Document) <= RichTextValidator.MaxDepth);
        Assert.Equal(run.Fixture["unsupported"]!.AsArray().Select(u => (string)u!), run.Result.Unsupported);
        Assert.True(run.Result.Issues.Count <= Html.MaxIssues);
        RichTextValidator.Validate("body", run.Result.Document);
    }

    private sealed record HtmlAdversarialRun(JsonObject Fixture, JsonObject Fixtures, HtmlResult? Result, double BestMilliseconds,
        double BestQuarterMilliseconds, long BestBytes, long BestQuarterBytes);

    private static HtmlAdversarialRun RunHtmlAdversarial(string name)
    {
        var fixtures = Load("html-input/adversarial", "cases");
        var fixture = fixtures["cases"]!.AsArray().Single(c => (string)c!["name"]! == name)!.AsObject();
        string Build(int divisor)
        {
            if (fixture["attributes"] is JsonValue attributes)
            {
                var count = Math.Max(1, (int)attributes / divisor);
                return "<p " + string.Concat(Enumerable.Range(0, count).Select(i => $"on{i}=\"x\" ")) + ">text</p>";
            }
            return string.Concat(fixture["parts"]!.AsArray().Select(p =>
                string.Concat(Enumerable.Repeat((string)p![0]!, Math.Max(1, (int)p[1]! / divisor)))));
        }
        var input = Build(1);
        var quarter = Build(4);
        Assert.True(input.Length <= Html.MaxLength, $"{name} is {input.Length} characters");
        var maxNodes = (int)(fixture["maxNodes"] ?? fixtures["maxNodes"])!;
        HtmlResult? result = null;
        (double Milliseconds, long Bytes) Time(string text, out HtmlResult? parsed)
        {
            GC.Collect();
            var noGc = GC.TryStartNoGCRegion(240_000_000);
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            try
            {
                parsed = Html.ToRichText(text, maxNodes);
            }
            catch (HtmlTooLargeException)
            {
                parsed = null;
            }
            var allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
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
            return (elapsed, allocated);
        }
        double best = double.MaxValue, bestQuarter = double.MaxValue;
        long bestBytes = long.MaxValue, bestQuarterBytes = long.MaxValue;
        for (var run = 0; run < 3; run++)
        {
            var full = Time(input, out result);
            best = Math.Min(best, full.Milliseconds);
            bestBytes = Math.Min(bestBytes, full.Bytes);
            var quartered = Time(quarter, out _);
            bestQuarter = Math.Min(bestQuarter, quartered.Milliseconds);
            bestQuarterBytes = Math.Min(bestQuarterBytes, quartered.Bytes);
        }
        return new HtmlAdversarialRun(fixture, fixtures, result, best, bestQuarter, bestBytes, bestQuarterBytes);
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
