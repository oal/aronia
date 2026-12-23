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

        static void Same(JsonNode? expected, string actual) => Assert.Equal(FixtureTests.Plain((string)expected!), FixtureTests.Plain(actual));
    }
}
