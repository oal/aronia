using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using Aronia.Testing;

namespace Aronia.Razor.Tests;

/// <summary><see cref="RichTextView"/> writes what <c>toHtml</c> does (tests/fixtures/richtext, which packages/richtext runs too).</summary>
public sealed class RichTextFixtureTests
{
    private static async Task<string> RenderAsync(AroniaTestHost host, string site, string? locale, JsonObject document, Action<Dictionary<string, object?>>? more = null)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var reader = await scope.ServiceProvider.GetRequiredService<Aronia.Reading.SiteReaders>().OpenAsync(new() { Site = site, Locale = locale });
        scope.ServiceProvider.GetRequiredService<SiteRequest>()
            .Open(new DefaultHttpContext(), reader, scope.ServiceProvider.GetRequiredService<Aronia.AspNetCore.SiteOrigins>().AddressOf(site), null, offOrigin: false);
        await using var renderer = new HtmlRenderer(scope.ServiceProvider, NullLoggerFactory.Instance);
        var parameters = new Dictionary<string, object?> { [nameof(RichTextView.Value)] = RichText.FromJson(document) };
        more?.Invoke(parameters);
        return await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<RichTextView>(ParameterView.FromDictionary(parameters))).ToHtmlString());
    }

    [Fact]
    public async Task Writes_the_same_markup_and_takes_overrides()
    {
        await using var host = await SiteHost.StartAsync();
        var valid = Directory.EnumerateFiles(Path.Combine(FixtureTests.Root(), "tests/fixtures/richtext/valid"), "*.json").ToList();
        Assert.NotEmpty(valid);
        foreach (var file in valid)
        {
            var fixture = JsonNode.Parse(await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken))!;
            Same(fixture["html"], await RenderAsync(host, "main", "en", fixture["doc"]!.AsObject()));
        }
        foreach (var c in FixtureTests.Fixture("richtext/html/read.json")["cases"]!.AsArray())
        {
            Same(c!["html"], await RenderAsync(host, c["links"] is null ? "main" : "hosts", (string?)c["links"]?["locale"] ?? "en", c["doc"]!.AsObject()));
        }

        var document = JsonNode.Parse("""
            { "type": "doc", "content": [ { "type": "blockquote", "content": [ { "type": "codeBlock", "attrs": { "language": "cs" }, "content": [ { "type": "text", "text": "a < b" } ] } ] },
              { "type": "paragraph", "content": [ { "type": "text", "text": "x", "marks": [ { "type": "bold" }, { "type": "link", "attrs": { "kind": "external", "href": "https://example.com", "newTab": true } } ] } ] } ] }
            """)!.AsObject();
        var html = await RenderAsync(host, "main", "en", document, p =>
        {
            p[nameof(RichTextView.Node)] = (RenderFragment<RichTextNode>)(node => b =>
            {
                if (node.Type == "codeBlock")
                {
                    b.AddMarkupContent(0, $"<figure>{node.Language}:{node.PlainText.Length}</figure>");
                }
                else
                {
                    b.AddContent(1, node.Default);
                }
            });
            p[nameof(RichTextView.Mark)] = (RenderFragment<RichTextMark>)(mark => b =>
            {
                if (mark.Type == "link")
                {
                    b.OpenElement(0, "a");
                    b.AddAttribute(1, "href", mark.Href);
                    b.AddAttribute(2, "rel", "external");
                    b.AddAttribute(3, "data-new-tab", mark.NewTab ? "yes" : null);
                    b.AddContent(4, mark.Content);
                    b.CloseElement();
                }
                else
                {
                    b.AddContent(4, mark.Default);
                }
            });
            p[nameof(RichTextView.Class)] = "text";
        });
        Assert.Equal("""<div class="text"><blockquote><figure>cs:5</figure></blockquote><p><strong><a href="https://example.com" rel="external" data-new-tab="yes">x</a></strong></p></div>""", html);

        // A block's HTML text is what its elements render as, which is how one with overrides is rendered: byte for byte, in every fixture and here.
        var awkward = JsonNode.Parse("""
            { "type": "doc", "content": [
              { "type": "paragraph", "content": [ { "type": "text", "text": "<b>&amp; \"quoted\" 'single' + å ø 漢字 🫙 \u00a0\u200b\u0007\t\n back\\slash" }, { "type": "hardBreak" }, { "type": "text" }, { "type": "text", "text": null }, { "type": "text", "text": "" }, null, "x" ] },
              { "type": "paragraph" }, { "type": "paragraph", "content": null }, { "type": "horizontalRule" }, { "type": "unknown", "content": [ { "type": "text", "text": "gone" } ] }, null, {},
              { "type": "heading", "attrs": { "level": 2, "id": "a\"b&c" }, "content": [ { "type": "text", "text": "H" } ] }, { "type": "heading", "attrs": { "level": 3, "id": "" } },
              { "type": "heading", "attrs": { "level": 7 }, "content": [ { "type": "text", "text": "no such level" } ] }, { "type": "heading", "attrs": { "level": "1" } }, { "type": "heading" },
              { "type": "bulletList", "content": [ { "type": "listItem", "content": [ { "type": "paragraph", "content": [ { "type": "text", "text": "1" } ] }, { "type": "orderedList", "attrs": { "start": 4 }, "content": [ { "type": "listItem" }, null ] } ] } ] },
              { "type": "orderedList", "attrs": { "start": 1 }, "content": [ { "type": "listItem", "content": [] } ] }, { "type": "orderedList", "attrs": { "start": -2 } }, { "type": "bulletList" },
              { "type": "codeBlock", "attrs": { "language": "c++ \"x\"" }, "content": [ { "type": "text", "text": "if (a < b && c)\n\t\"d\"" }, { "type": "text", "text": " 🫙" } ] }, { "type": "codeBlock", "attrs": { "language": "" } }, { "type": "codeBlock" },
              { "type": "table", "content": [ { "type": "tableRow", "content": [ { "type": "tableHeader", "attrs": { "colspan": 2, "rowspan": 1 }, "content": [ { "type": "paragraph" } ] }, { "type": "tableCell", "attrs": { "rowspan": 3, "colspan": null } }, null ] }, null, { "type": "tableRow" } ] },
              { "type": "paragraph", "content": [
                { "type": "text", "text": "all", "marks": [ { "type": "bold" }, { "type": "italic" }, { "type": "underline" }, { "type": "strike" }, { "type": "code" }, { "type": "subscript" }, { "type": "superscript" }, { "type": "unknown" }, null, {} ] },
                { "type": "text", "text": "none", "marks": [] }, { "type": "text", "marks": [ { "type": "bold" } ] },
                { "type": "text", "text": "out", "marks": [ { "type": "link", "attrs": { "kind": "external", "href": "https://example.com/?a=1&b=\"2\"+å", "title": "T \"<&", "newTab": true } }, { "type": "bold" } ] },
                { "type": "text", "text": "same tab", "marks": [ { "type": "link", "attrs": { "kind": "external", "href": "/a b", "title": "", "newTab": false } } ] },
                { "type": "text", "text": "unsafe", "marks": [ { "type": "italic" }, { "type": "link", "attrs": { "kind": "external", "href": "javascript:alert(1)" } }, { "type": "bold" } ] },
                { "type": "text", "text": "nowhere", "marks": [ { "type": "link", "attrs": { "kind": "external" } }, { "type": "link" }, { "type": "link", "attrs": { "kind": "internal", "ref": { "id": "x" } } }, { "type": "link", "attrs": { "kind": "internal", "ref": { "id": "x", "sys": { "url": "/en/old", "locale": "en" } }, "url": null } } ] },
                { "type": "text", "text": "inside", "marks": [ { "type": "link", "attrs": { "kind": "internal", "ref": { "id": "x", "sys": { "url": "/en/x", "locale": "nb" } } } } ] },
                { "type": "text", "text": "resolved", "marks": [ { "type": "link", "attrs": { "kind": "internal", "ref": { "id": "x", "sys": { "url": "/en/x", "locale": "en" } }, "url": "/en/x?q=1&r=2#a" } } ] } ] },
              { "type": "blockquote", "content": [ { "type": "paragraph", "content": [ { "type": "text", "text": "before" } ] }, { "type": "component", "attrs": { "componentType": "quote", "fields": {} } }, { "type": "paragraph" } ] },
              { "type": "component" }, { "type": "blockquote" }
            ] }
            """)!.AsObject();
        foreach (var doc in valid.Select(file => JsonNode.Parse(File.ReadAllText(file))!["doc"]!.AsObject()).Append(awkward))
        {
            foreach (var site in new[] { "main", "hosts" })
            {
                var elements = await RenderAsync(host, site, "en", doc, p => p[nameof(RichTextView.Node)] = (RenderFragment<RichTextNode>)(node => node.Default));
                Assert.Equal(elements, await RenderAsync(host, site, "en", doc));
            }
        }
        Assert.Contains("<blockquote><p>before</p><p></p></blockquote>", await RenderAsync(host, "main", "en", awkward), StringComparison.Ordinal);

        static void Same(JsonNode? expected, string actual) => Assert.Equal(FixtureTests.Plain((string)expected!), FixtureTests.Plain(actual));
    }
}
