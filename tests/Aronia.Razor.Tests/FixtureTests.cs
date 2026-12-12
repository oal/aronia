using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Net;
using Aronia.Content;

namespace Aronia.Razor.Tests;

/// <summary>The rules that are written in TypeScript too, on the fixtures both run (tests/fixtures).</summary>
public sealed class FixtureTests
{
    internal static JsonObject Fixture(string path) => JsonNode.Parse(File.ReadAllText(Path.Combine(Root(), "tests", "fixtures", path)))!.AsObject();

    internal static string Root()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Aronia.slnx")))
            {
                return dir.FullName;
            }
        }
        throw new InvalidOperationException("Can't find the repository root (Aronia.slnx).");
    }

    private static Func<string, string?> Headers(JsonObject headers) => name => (string?)headers.FirstOrDefault(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;

    private static string[] Strings(JsonNode? list) => [.. list!.AsArray().Select(s => (string)s!)];

    /// <summary>A site with a host per locale where the case has origins.</summary>
    private static SiteAddress Address(JsonNode origins) => new(null, [], true)
    {
        PerLocale = origins.AsObject().Count > 0,
        Locales = origins.AsObject().ToDictionary(o => o.Key, o => new LocaleAddress((string)o.Value!, [])),
    };

    [Fact]
    public void Preview()
    {
        var cases = Fixture("preview/cases.json");
        Assert.Equal((string?)cases["bootstrapScript"]!["secure"], PreviewRules.BootstrapScript(secure: true));
        Assert.Equal((string?)cases["bootstrapScript"]!["insecure"], PreviewRules.BootstrapScript(secure: false));
        Each("origins", c => Assert.Equal((string?)c["origin"], PreviewRules.NormalizeOrigin((string?)c["value"])));
        Each("redirectPaths", c => Assert.Equal((string?)c["path"], PreviewRules.SafeRedirectPath((string?)c["value"])));
        Each("requests", c =>
        {
            var (url, header, cookies) = (new Uri((string)c["url"]!), Headers(c["headers"]!.AsObject()), (string?)c["headers"]!["Cookie"]);
            var slot = PreviewRules.RequestedSlot(url, header);
            Assert.Equal((string?)c["slot"], slot);
            Assert.Equal((string?)c["locale"], PreviewRules.RequestedLocale(url, header));
            Assert.Equal((string?)c["slotRead"], PreviewRules.SlotFrom(cookies, slot, PreviewRules.ReadsSelector(header)));
            Assert.Equal((string?)c["token"], PreviewRules.TokenFrom(cookies, slot, PreviewRules.ReadsSelector(header)));
        });
        Each("posts", c => Assert.Equal((bool)c["sameOrigin"]!, PreviewRules.IsSameOriginPost(new Uri((string)c["url"]!), Headers(c["headers"]!.AsObject()))));
        Each("enter", c =>
        {
            var form = c["form"]!;
            var (location, set) = PreviewRules.Enter((string?)c["cookies"], (string)form["token"]!, (string?)form["path"], (string?)form["admin"], (string?)form["slot"], (string?)form["locale"],
                (string?)c["hostAdmin"], (DateTimeOffset?)c["expiresAt"], (bool)c["secure"]!);
            Assert.Equal((string?)c["location"], location);
            Assert.Equal(Strings(c["setCookies"]), set);
        });
        Each("exit", c =>
        {
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery((string?)c["query"]);
            var (location, set) = PreviewRules.Exit(query.TryGetValue("path", out var path) ? path[0] : null, query.TryGetValue("slot", out var slot) ? slot[0] : null, (bool)c["secure"]!);
            Assert.Equal((string?)c["location"], location);
            Assert.Equal(Strings(c["setCookies"]), set);
        });
        Each("redirects", c => Assert.Equal((string?)c["to"], HostRules.RedirectTo(new Aronia.Reading.ResolvedRedirect((string)c["location"]!, 301, (string?)c["redirectLocale"]), (string?)c["locale"],
            (bool)c["preview"]!, Address(c["origins"]!))));

        void Each(string name, Action<JsonObject> check)
        {
            var list = cases[name]!.AsArray();
            Assert.NotEmpty(list);
            foreach (var c in list)
            {
                try
                {
                    check(c!.AsObject());
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    Assert.Fail($"{name}: {c!.ToJsonString()}\n{e.Message}");
                }
            }
        }
    }

    [Fact]
    public void Images()
    {
        foreach (var c in Fixture("images/cases.json")["cases"]!.AsArray())
        {
            var (file, options) = (c!["file"]!, c["options"]!);
            var preset = options["preset"] as JsonObject;
            var picture = ImageRules.Of(new AssetFile
            {
                Url = (string?)file["url"], MediaType = (string?)file["mediaType"], Width = (int?)file["width"], Height = (int?)file["height"], Alt = (string?)file["alt"],
                FocalPoint = file["focalPoint"] is JsonObject point ? new FocalPoint((double)point["x"]!, (double)point["y"]!) : null,
            }, new ImageRules.Options
            {
                Sizes = (string?)options["sizes"] ?? "100vw", Widths = [.. options["widths"]!.AsArray().Select(w => (int)w!)], Alt = (string?)options["alt"], Priority = (bool?)options["priority"] ?? false,
                Preset = preset is null ? null : new ImageRules.Preset((string)preset["name"]!, (int?)preset["width"], (int?)preset["height"], Strings(preset["formats"])),
            });
            Assert.True(JsonNode.DeepEquals(c["picture"], picture is null ? null : Json(picture)), $"{c["name"]}:\n{c["picture"]}\n\nC#:\n{(picture is null ? null : Json(picture))}");
        }

        static JsonObject Json(ImageRules.Picture picture)
        {
            var img = new JsonObject { ["alt"] = picture.Alt, ["loading"] = picture.Loading, ["decoding"] = "async", ["src"] = picture.Src };
            Add("width", picture.Width);
            Add("height", picture.Height);
            Add("fetchpriority", picture.FetchPriority);
            Add("objectPosition", picture.ObjectPosition);
            Add("srcset", picture.SrcSet);
            Add("sizes", picture.Sizes);
            return new JsonObject
            {
                ["transformable"] = picture.SrcSet is not null,
                ["sources"] = new JsonArray([.. picture.Sources.Select(s => new JsonObject { ["type"] = s.Type, ["srcset"] = s.SrcSet, ["sizes"] = picture.Sizes })]),
                ["img"] = img,
            };
            void Add(string name, JsonNode? value)
            {
                if (value is not null)
                {
                    img[name] = value;
                }
            }
        }
    }

    [Fact]
    public void The_head_and_the_sitemap()
    {
        var cases = Fixture("seo/cases.json");
        var site = Address(cases["site"]!["origins"]!);
        foreach (var c in cases["pages"]!.AsArray())
        {
            var (sys, route) = (c!["entry"]!["sys"]!, c["route"]!);
            var urls = new SeoRules.PageUrls((string)c["entry"]!["locale"]!, (string?)sys["url"], (string?)sys["locale"], sys["alternates"]!.AsObject().ToDictionary(a => a.Key, a => (string)a.Value!));
            var address = (bool)c["origins"]! ? site : new SiteAddress(null, [], true);
            Assert.Equal((string?)c["canonical"], SeoRules.Canonical(urls, (string)route["path"]!, (string?)route["canonical"], (string?)route["canonicalLocale"], address));
            Assert.Equal(c["alternates"]!.AsArray().Select(a => new AlternateLink((string)a!["hreflang"]!, (string)a["href"]!)), SeoRules.Alternates(urls, address, (string?)c["xDefault"]));
        }
        Assert.All(cases["links"]!.AsArray(), c => Assert.Equal((string?)c!["to"], SeoRules.LinkTo((string?)c["url"], (string?)c["locale"], (string?)c["from"], site)));
        var routes = cases["routes"]!.AsArray().Select(r => new SeoRules.Route((string)r!["path"]!, (string)r["locale"]!, (string)r["lastModified"]!,
            r["alternates"]!.AsObject().ToDictionary(a => a.Key, a => (string)a.Value!))).ToList();
        Assert.Equal((string?)cases["sitemap"], SeoRules.Sitemap(routes, l => site.OriginOf(l)!));
        Assert.Equal((string?)cases["sitemapNb"], SeoRules.Sitemap(routes, l => site.OriginOf(l)!, "nb"));
        Assert.Equal((string?)cases["robots"]!["indexable"], SeoRules.Robots(true, "https://example.com/sitemap.xml"));
        Assert.Equal((string?)cases["robots"]!["not"], SeoRules.Robots(false, "https://example.com/sitemap.xml"));
    }

    [Fact]
    public void Stega_marks_stay_in_the_text_of_the_body_only()
    {
        var m = Stega.Mark("", "0198c1d2-0000-7000-8000-000000000001:en:heading");
        m = m.Length > 0 ? m : Stega.Mark("x", "0198c1d2-0000-7000-8000-000000000001:en:heading")[1..];
        Assert.NotEmpty(m);
        Assert.Equal($"<html><head><title>a</title></head><body class=\"b\"><p title='c>'>d{m}</p><!--e--><script>f<g</script><textarea>h</textarea> 1 < 2{m} <a href=\"i\">j{m}</a></body></html>",
            Markup.WithMarksInTextOnly($"<html><head><title>a{m}</title></head><body class=\"b{m}\"><p title='c{m}>'>d{m}</p><!--e{m}--><script>f<g{m}</script><textarea>h{m}</textarea> 1 < 2{m} <a href=\"i{m}\">j{m}</a></body></html>"));
        Assert.Equal("no body", Markup.WithMarksInTextOnly("no body" + m));
        // Cut off in the middle of anything, it ends.
        foreach (var cut in new[] { "<body><", "<body><p a=\"", "<body><!--", "<body><script>" })
        {
            Assert.Equal(cut, Markup.WithMarksInTextOnly(cut));
        }
    }

    /// <summary>HTML with its characters written out and its void elements unclosed, as both renderers mean it.</summary>
    internal static string Plain(string html) => WebUtility.HtmlDecode(Regex.Replace(html, " ?/>", ">"));
}
