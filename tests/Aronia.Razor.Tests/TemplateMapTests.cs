using System.Net;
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

        var map = new TemplateMap(options, registry, [], NullLogger<TemplateMap>.Instance);
        var before = map.Current;
        Assert.Same(before, map.Current);
        TemplateReload.UpdateApplication([typeof(HomePage)]);
        Assert.NotSame(before, map.Current);
        Assert.Equal(typeof(HomePage), map.Current.Templates[typeof(Home)]);
    }

    [Fact]
    public async Task A_share_image_is_in_the_head_on_the_sites_origin()
    {
        await using var host = await SiteHost.StartAsync().SeededAsync();
        Assert.DoesNotContain("og:image", (await host.GetAsync("/en/jam")).Text, StringComparison.Ordinal);
        await host.PictureAsync("jam");

        var page = (await host.GetAsync("/en/jam")).Text;
        var tags = Regex.Matches(page[..page.IndexOf("</head>", StringComparison.Ordinal)], "<meta (?:property=\"og:image[^>]*|name=\"twitter:[^>]*)>").Select(m => m.Value.TrimEnd('>', '/', ' ')).ToList();
        var url = Regex.Match(tags[0], "content=\"([^\"]+)\"").Groups[1].Value;
        Assert.Equal([$"<meta property=\"og:image\" content=\"{url}\"", "<meta property=\"og:image:alt\" content=\"A &quot;jar&quot;\"", "<meta property=\"og:image:width\" content=\"640\"",
            "<meta property=\"og:image:height\" content=\"360\"", "<meta name=\"twitter:card\" content=\"summary_large_image\""], tags);
        Assert.Matches("^https://www\\.example\\.com/.+&amp;preset=card&amp;fmt=jpeg$", url);
        var image = await host.GetAsync(WebUtility.HtmlDecode(url));
        Assert.Equal((HttpStatusCode.OK, "image/jpeg"), (image.Status, image.Header("Content-Type")));

        // Without an origin there is no address to give: no tags, rather than a path no reader of them can follow.
        await using var nowhere = await SiteHost.StartAsync(configuration: []).SeededAsync();
        await nowhere.PictureAsync("jam");
        var unplaced = (await nowhere.GetAsync("/en/jam")).Text;
        Assert.Contains("<img ", unplaced, StringComparison.Ordinal);
        Assert.DoesNotContain("og:image", unplaced, StringComparison.Ordinal);
        Assert.DoesNotContain("twitter:card", unplaced, StringComparison.Ordinal);

        // With Aronia:Media:BaseUrl the asset URL is already absolute on that host, and the head keeps it as it is.
        await using var media = await SiteHost.StartAsync(configuration: new Dictionary<string, string?>(Public) { ["Aronia:Media:BaseUrl"] = "https://media.example.com" }).SeededAsync();
        await media.PictureAsync("jam");
        var mediaPage = (await media.GetAsync("/en/jam")).Text;
        var mediaUrl = Regex.Match(mediaPage[..mediaPage.IndexOf("</head>", StringComparison.Ordinal)], "property=\"og:image\" content=\"([^\"]+)\"").Groups[1].Value;
        Assert.Matches("^https://media\\.example\\.com/api/query/v1/assets/.+&amp;preset=card&amp;fmt=jpeg$", mediaUrl);
    }

    [Fact]
    public async Task A_page_head_writes_open_graph_tags_and_falls_back_to_the_sites_default_image()
    {
        await using var host = await SiteHost.StartAsync(site =>
        {
            site.SiteName = "Jams";
            site.DefaultShareImage = new ShareImage("/default.jpg", "A jar", 1200, 630);
        }).SeededAsync();
        var page = (await host.GetAsync("/en/jam")).Text;
        var head = page[..page.IndexOf("</head>", StringComparison.Ordinal)];
        Assert.Contains("<meta property=\"og:title\" content=\"Jam\"", head, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:description\" content=\"Boil it.\"", head, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:type\" content=\"article\"", head, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:url\" content=\"https://www.example.com/en/jam\"", head, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:site_name\" content=\"Jams\"", head, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:image\" content=\"https://www.example.com/default.jpg\"", head, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:image:alt\" content=\"A jar\"", head, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:image:width\" content=\"1200\"", head, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:image:height\" content=\"630\"", head, StringComparison.Ordinal);
        Assert.Contains("<meta name=\"twitter:card\" content=\"summary_large_image\"", head, StringComparison.Ordinal);

        // The page's own share image wins over the site's default one.
        await host.PictureAsync("jam");
        var withPicture = (await host.GetAsync("/en/jam")).Text;
        var own = Regex.Match(withPicture, "property=\"og:image\" content=\"([^\"]+)\"").Groups[1].Value;
        Assert.Matches("^https://www\\.example\\.com/.+&amp;preset=card&amp;fmt=jpeg$", own);
        Assert.DoesNotContain("default.jpg", withPicture, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:image:alt\" content=\"A &quot;jar&quot;\"", withPicture, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_picture_asks_only_for_what_the_host_renders()
    {
        await using var host = await SiteHost.StartAsync().SeededAsync();
        await host.PictureAsync("jam");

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
