using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Aronia.Razor.Tests.Site;
using Aronia.Schema;
using static Aronia.Razor.Tests.SiteHost;

namespace Aronia.Razor.Tests;

/// <summary>How templates are found, and pictures from the model's presets.</summary>
public sealed class TemplateMapTests
{
    [Fact]
    public async Task Templates_are_found_by_what_they_inherit_and_again_after_a_hot_reload()
    {
        await using var host = await SiteHost.StartAsync();
        var registry = host.Services.GetRequiredService<SchemaRegistry>();
        var options = new RazorSiteOptions(typeof(App));
        var found = host.Services.GetRequiredService<TemplateMap>().Current;
        Assert.Equal(typeof(HomePage), found.Templates[typeof(Home)]);
        Assert.Equal(typeof(PlainPage), found.Templates[typeof(Plain)]);
        Assert.Equal(typeof(QuoteView), found.Views[typeof(Quote)]);
        Assert.Equal((typeof(NotFoundPage), typeof(ErrorPage)), (found.NotFound, found.Error));
        Assert.False(found.Templates.ContainsKey(typeof(Orphan)));

        var map = new TemplateMap(options, registry, NullLogger<TemplateMap>.Instance);
        var before = map.Current;
        Assert.Same(before, map.Current);
        TemplateReload.UpdateApplication([typeof(HomePage)]);
        Assert.NotSame(before, map.Current);
        Assert.Equal(typeof(HomePage), map.Current.Templates[typeof(Home)]);
    }

    [Fact]
    public async Task A_picture_asks_only_for_what_the_host_renders()
    {
        await using var host = await SiteHost.StartAsync().SeededAsync();
        using var pixels = NetVips.Image.Black(1200, 800, 3);
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(pixels.Cast(NetVips.Enums.BandFormat.Uchar).JpegsaveBuffer());
        file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        form.Add(file, "file", "Jam jar.jpg");
        var uploaded = await host.Authoring.PostAsync(new Uri("uploads", UriKind.Relative), form, TestContext.Current.CancellationToken);
        var sha = (string)JsonNode.Parse(await uploaded.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!["blob"]!["sha256"]!;
        await host.SeedAsync($$"""{ "create": "image", "key": "jar", "locale": "en", "fields": { "blob": { "sha256": "{{sha}}", "focalPoint": { "x": 0.25, "y": 0.75 } }, "alt": "A \"jar\"" } }""",
            """{ "set": { "$key": "jam" }, "locale": "en", "fields": { "hero": { "$key": "jar" } } }""");

        var page = (await host.GetAsync("/en/jam")).Text;
        var img = Regex.Match(page, "<img [^>]+>").Value;
        Assert.Contains("class=\"hero\" alt=\"A &quot;jar&quot;\" width=\"640\" height=\"360\" loading=\"eager\" decoding=\"async\" fetchpriority=\"high\" style=\"object-position:25% 75%\"", img, StringComparison.Ordinal);
        Assert.Contains("sizes=\"50vw\"", img, StringComparison.Ordinal);
        // Every URL of it is one the host answers without a signature, in the type it says.
        var sources = Regex.Matches(page, "<source type=\"([^\"]+)\" srcset=\"([^\"]+)\"").Select(m => (Type: m.Groups[1].Value, Set: m.Groups[2].Value)).ToList();
        Assert.Equal(["image/webp"], sources.Select(s => s.Type));
        foreach (var (type, set) in sources.Append(("image/jpeg", Regex.Match(img, "srcset=\"([^\"]+)\"").Groups[1].Value)))
        {
            foreach (var url in set.Split(", ").Select(u => WebUtility.HtmlDecode(u.Split(' ')[0])))
            {
                var image = await host.GetAsync(url);
                Assert.Equal((HttpStatusCode.OK, type), (image.Status, image.Header("Content-Type")));
            }
        }
    }
}
