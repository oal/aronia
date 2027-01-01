using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Net;
using Aronia.Content;
using Aronia.Media;
using Aronia.Media.NetVips;
using Aronia.Reading;
using Aronia.Schema;
using NetVips;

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
    public void CacheLimits()
    {
        var fixture = Fixture("cache/cases.json");
        foreach (var c in fixture["limits"]!.AsArray())
        {
            var cacheControl = (string)c!["cacheControl"]!;
            var sent = c["limitSeconds"] is { } limit ? CacheLimitRules.Apply(cacheControl, CacheLimitRules.Seconds(TimeSpan.FromSeconds(Math.Min((double)limit, TimeSpan.MaxValue.TotalSeconds / 2)))) : cacheControl;
            Assert.True((string)c["expected"]! == sent, $"{c["name"]}: {sent}");
        }
        // The fixture's lifetimes are TypeScript's alone (its lifetimesNote says why).
        Assert.Equal(1, CacheLimitRules.Seconds(TimeSpan.FromSeconds(1.9)));
        Assert.Equal(int.MaxValue, CacheLimitRules.Seconds(TimeSpan.MaxValue));
        Assert.Equal(0, CacheLimitRules.Seconds(Timeout.InfiniteTimeSpan));
    }

    [Fact]
    public void Security()
    {
        var fixture = Fixture("security/cases.json");
        foreach (var c in fixture["policies"]!.AsArray())
        {
            IReadOnlyList<string> Of(string name) => c!["allow"]![name] is { } list ? Strings(list) : [];
            var allow = new ContentSecurity
            {
                Scripts = Of("scripts"), Styles = Of("styles"), Images = Of("images"), Media = Of("media"), Fonts = Of("fonts"), Connect = Of("connect"), Frames = Of("frames"), Forms = Of("forms"),
            };
            Assert.Equal((string?)c!["policy"], SiteHeaders.Policy(allow, (bool)c["development"]!));
        }
        foreach (var source in Strings(fixture["refusedSources"]))
        {
            Assert.Throws<InvalidOperationException>(() => SiteHeaders.Policy(new ContentSecurity { Scripts = [source] }, development: false));
            Assert.Throws<InvalidOperationException>(() => SiteHeaders.Checked([source]));
        }
        foreach (var c in fixture["headers"]!.AsArray())
        {
            var headers = new Microsoft.AspNetCore.Http.HeaderDictionary();
            foreach (var (name, value) in c!["headers"]!.AsObject())
            {
                headers[name] = (string?)value;
            }
            SiteHeaders.Write(headers, ((string?)headers["Content-Type"])!.StartsWith("text/html", StringComparison.Ordinal), (string?)c["policy"], c["frameAncestors"] is { } others ? Strings(others) : [], (string?)c["adminOrigin"]);
            foreach (var (name, value) in c["sent"]!.AsObject())
            {
                Assert.True((string?)value == (string?)headers[name], $"{c["name"]}: {name}: {headers[name]}");
            }
        }
    }

    [Fact]
    public void Addresses()
    {
        var fixture = Fixture("addresses/cases.json");
        var entry = new EditScope(Guid.Parse((string)fixture["entry"]!["id"]!), (string)fixture["entry"]!["locale"]!, "");
        var cases = fixture["cases"]!.AsArray();
        Assert.NotEmpty(cases);
        foreach (var c in cases)
        {
            var scope = entry;
            foreach (var place in c!["in"]!.AsArray())
            {
                // A list and rich text give the component's key, a field's only component none, as ComponentList, RichTextView and ComponentItem do.
                var key = (string)place!["holds"]! == "one" ? null : (string?)place["key"];
                var shared = (string?)place["sys"]?["ref"] is { } id ? Guid.Parse(id) : (Guid?)null;
                scope = ViewOf.ScopeOf(scope, (string)place["field"]!, key, shared, (string?)place["sys"]?["locale"])!;
            }
            Assert.True((string?)c["address"] == scope.Address((string)c["field"]!), $"{c["name"]}: {scope.Address((string)c["field"]!)}");
        }
    }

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
        // Two addresses that .NET throws on (a browser sends neither).
        foreach (var malformed in new[] { "\\\\\u202E", "https://\u200E\u200E\u200E\u2066/" })
        {
            var url = new Uri("https://www.example.com/en");
            Assert.Null(PreviewRules.NormalizeOrigin(malformed));
            Assert.Null(PreviewRules.RequestedSlot(url, Headers(new JsonObject { ["Referer"] = malformed })));
            Assert.False(PreviewRules.IsSameOriginPost(url, Headers(new JsonObject { ["Origin"] = malformed })));
        }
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
            if (!PreviewRules.MayExit((string?)c["fetchSite"]))
            {
                Assert.Null(c["location"]);
                return;
            }
            var (location, set) = PreviewRules.Exit(query.TryGetValue("path", out var path) ? path[0] : null, query.TryGetValue("slot", out var slot) ? slot[0] : null, (bool)c["secure"]!);
            Assert.Equal((string?)c["location"], location);
            Assert.Equal(Strings(c["setCookies"]), set);
        });
        Each("redirects", c => Assert.Equal((string?)c["to"], HostRules.RedirectTo(new ResolvedRedirect((string)c["location"]!, 301, (string?)c["redirectLocale"]), (string?)c["locale"],
            (bool)c["preview"]!, Address(c["origins"]!))));
        Each("addressLocales", c =>
        {
            var siteJson = c["site"]!;
            var strategy = (string)siteJson["urlStrategy"]! switch
            {
                "singleLocale" => UrlStrategy.SingleLocale,
                "localePrefix" => UrlStrategy.LocalePrefix,
                "localePrefixExceptDefault" => UrlStrategy.LocalePrefixExceptDefault,
                "hostPerLocale" => UrlStrategy.HostPerLocale,
                var other => throw new InvalidOperationException($"Unknown urlStrategy {other}."),
            };
            var definition = new SiteDefinition("main", Strings(siteJson["locales"]), strategy);
            var address = Address(siteJson["origins"]!);
            var url = new Uri((string)c["url"]!);
            var path = (string)c["path"]!;
            var preview = (bool)c["preview"]!;
            string? locale;
            if (strategy == UrlStrategy.HostPerLocale)
            {
                var previewLocale = preview ? PreviewRules.RequestedLocale(url, Headers(c["headers"]!.AsObject())) : null;
                SiteMatch? match = null;
                foreach (var (name, origin) in siteJson["origins"]!.AsObject())
                {
                    var configured = new Uri((string)origin!);
                    if (string.Equals(configured.Host, url.Host, StringComparison.OrdinalIgnoreCase) && configured.Port == url.Port)
                    {
                        match = new SiteMatch(definition, false, name);
                        break;
                    }
                }
                var target = HostRules.Target(definition, address, match, url, previewLocale, preview);
                locale = preview || (target.Redirect is null && !target.Unknown && !target.OffOrigin) ? target.Locale : null;
            }
            else
            {
                locale = definition.LocaleOfPath(path);
            }
            Assert.Equal((string?)c["locale"], locale);
        });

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
            var picture = ImageRules.Of(AssetFile(file), new ImageRules.Options
            {
                Sizes = (string?)options["sizes"] ?? "100vw", Widths = [.. options["widths"]!.AsArray().Select(w => (int)w!)], Alt = (string?)options["alt"], Priority = (bool?)options["priority"] ?? false,
                Preset = Preset(options["preset"]),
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
    public void Share_images()
    {
        var cases = Fixture("images/cases.json")["shareImages"]!.AsArray();
        Assert.NotEmpty(cases);
        foreach (var c in cases)
        {
            // The client's cases are of the host's default widths, which it knows by heart.
            var image = ImageRules.Share(AssetFile(c!["file"]!), Preset(c["preset"]), new MediaOptions().Widths);
            var expected = c["image"] is { } i ? new ShareImage((string)i["url"]!, (string?)i["alt"], (int?)i["width"], (int?)i["height"]) : null;
            Assert.True(expected == image, $"{c["name"]}:\n{expected}\n\nC#:\n{image}");
        }
        // The host's own widths, as Picture asks for them.
        Assert.Equal(new ShareImage("/a.jpg?w=900&fmt=jpeg", null, 900, 600), ImageRules.Share(new AssetFile { Url = "/a.jpg", MediaType = "image/jpeg", Width = 2400, Height = 1600 }, null, [900, 1600, 320]));
    }

    /// <summary>
    /// The size in a tag is the file's: every size a case names for a preset or a share image is what the host renders there, and
    /// each <c>srcset</c> candidate's file is as wide as it says, wider than the one before, and in the same shape.
    /// </summary>
    [Fact]
    public void Image_sizes_are_what_the_host_renders()
    {
        var directory = Directory.CreateTempSubdirectory("aronia-sizes-");
        try
        {
            var (fixture, processor, options) = (Fixture("images/cases.json"), new NetVipsImageProcessor(), new MediaOptions());
            var rendered = 0;
            var cases = fixture["shareImages"]!.AsArray().Select(c => (Name: (string)c!["name"]!, File: c["file"]!, Preset: c["preset"], Size: c["image"], Candidates: Array.Empty<(int Bucket, int Width)>()))
                .Concat(fixture["cases"]!.AsArray().Select(c => (Name: (string)c!["name"]!, File: c["file"]!, Preset: c["options"]!["preset"], Size: c["picture"]?["img"],
                    Candidates: ((string?)c["picture"]?["img"]?["srcset"])?.Split(", ").Select(s => (BucketOf(s)!.Value, int.Parse(s.Split(' ')[1].TrimEnd('w'), CultureInfo.InvariantCulture))).ToArray() ?? [])));
            foreach (var (name, file, preset, size, candidates) in cases)
            {
                var bucket = (string?)size?["url"] is { } url ? BucketOf(url) : null;
                if ((preset is null && bucket is null && candidates.Length == 0) || size is null || (int?)file["width"] is not (> 0 and { } width) || (int?)file["height"] is not (> 0 and { } height))
                {
                    continue;
                }
                var path = Path.Combine(directory.FullName, $"{width}x{height}.png");
                if (!File.Exists(path))
                {
                    using var source = Image.Black(width, height, bands: 3);
                    source.Pngsave(path);
                }
                var manifest = preset is null ? null : new ManifestPreset { Name = (string)preset["name"]!, Width = (int?)preset["width"], Height = (int?)preset["height"], Fit = (string?)preset["fit"] };
                (int Width, int Height) Render(int? w)
                {
                    using var image = Image.NewFromBuffer(processor.Render(path, new ImageTransform(w, null, null, "jpeg", null, 1, null, manifest?.Name).Resolve(options, manifest, null, "image/png")));
                    return (image.Width, image.Height);
                }
                var (shownWidth, shownHeight) = ((int)size["width"]!, (int)size["height"]!);
                // Without a preset the tag has the image's own size, and only the candidates are renders.
                Assert.True((preset is null && bucket is null) || (shownWidth, shownHeight) == Render(bucket), $"{name}: the tag says {shownWidth}x{shownHeight}, the host renders {Render(bucket)}");
                var widest = 0;
                foreach (var (w, says) in candidates)
                {
                    var candidate = Render(w);
                    var ratio = (double)shownHeight / shownWidth;
                    Assert.True(candidate.Width == says && says > widest && (Math.Abs(candidate.Height - (says * ratio)) <= 1 || Math.Abs(says - (candidate.Height / ratio)) <= 1),
                        $"{name} at {w}: {candidate}, the srcset says {says}, shown at {shownWidth}x{shownHeight}");
                    widest = says;
                }
                rendered++;
            }
            Assert.True(rendered >= 40, $"{rendered} cases rendered");
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        static int? BucketOf(string url) => Regex.Match(url, "[?&]w=([0-9]+)") is { Success: true } m ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : null;
    }

    private static AssetFile AssetFile(JsonNode file) => new()
    {
        Url = (string?)file["url"], MediaType = (string?)file["mediaType"], Width = (int?)file["width"], Height = (int?)file["height"], Alt = (string?)file["alt"],
        Decorative = (bool?)file["decorative"] ?? false,
        FocalPoint = file["focalPoint"] is JsonObject point ? new FocalPoint((double)point["x"]!, (double)point["y"]!) : null,
    };

    /// <summary>A case's preset; one without formats has the model's default ones, as <see cref="ImageRules.Named"/> gives them.</summary>
    private static ImageRules.Preset? Preset(JsonNode? preset) => preset is null ? null
        : new((string)preset["name"]!, (int?)preset["width"], (int?)preset["height"], (string?)preset["fit"], preset["formats"] is { } formats ? Strings(formats) : ["webp", "jpeg"]);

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
            var (canonical, canonicalLocale) = ((string?)route["canonical"], (string?)route["canonicalLocale"]);
            var own = SeoRules.Canonical(urls, (string)route["path"]!, canonical, canonicalLocale, address);
            Assert.Equal((string?)c["canonical"], SeoRules.Given((string?)c["given"], own, address.OriginOf(SeoRules.CanonicalLocale(urls, canonical, canonicalLocale))));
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
    public void Open_graph_tags()
    {
        static ShareImage? Image(JsonNode? node) => node is null ? null
            : new ShareImage((string)node["url"]!, (string?)node["alt"], (int?)node["width"], (int?)node["height"]);
        foreach (var c in Fixture("seo/cases.json")["openGraph"]!.AsArray())
        {
            var head = c!["head"]!;
            var actual = SeoRules.OpenGraph(new SeoRules.OpenGraphHead(
                (string?)head["title"], (string?)head["description"], (string?)head["type"], (string?)head["url"], (string?)head["siteName"],
                (string?)head["shareTitle"], Image(head["image"]), Image(head["defaultImage"]), (string?)head["origin"]));
            var expected = c["expected"]!.AsArray().Select(t => t!["property"] is { } property
                ? new SeoRules.MetaTag((string)property!, (string)t["content"]!, true)
                : new SeoRules.MetaTag((string)t["name"]!, (string)t["content"]!, false)).ToList();
            Assert.True(expected.SequenceEqual(actual), $"{c["name"]}: {string.Join(", ", actual)}");
        }
    }

    [Fact]
    public void Structured_data()
    {
        var cases = Fixture("jsonld/cases.json");
        foreach (var c in cases["cases"]!.AsArray())
        {
            var (name, options) = ((string)c!["name"]!, c["options"]!);
            var (page, address) = Resolved(c);
            var asked = new JsonArray();
            var own = Canonical(page, address);
            var graph = JsonLdGraph.Build(page, own, address, new JsonLdOptions
            {
                CanonicalUrl = SeoRules.Given((string?)options["canonical"], own, address.OriginOf(page.CanonicalLocale ?? page.Page.Locale)), Title = (string?)options["title"], Description = (string?)options["description"], SiteName = (string?)options["siteName"], Organization = options["organization"] as JsonObject,
                Nodes = context =>
                {
                    foreach (var pair in c["absolute"]?.AsArray() ?? [])
                    {
                        asked.Add(new JsonArray((string?)pair![0], context.Absolute((string?)pair[0])));
                    }
                    return (c["pieces"]?.AsArray() ?? []).Select(p => p as JsonObject);
                },
                ComponentNodes = (c["componentPieces"]?.AsArray() ?? []).SelectMany(part => Views(part)).Select(part => (Func<JsonLdContext, IEnumerable<JsonObject?>>)(_ => Component(part))),
            });
            Assert.True(JsonNode.DeepEquals(c["graph"], graph?["@graph"]), $"{name}:\n{c["graph"]}\n\nC#:\n{graph?["@graph"]}");
            Assert.True(JsonNode.DeepEquals(c["absolute"] ?? new JsonArray(), asked), $"{name}: {asked}");
        }
        foreach (var value in Strings(cases["text"]))
        {
            var graph = new JsonObject { ["@context"] = "https://schema.org", ["@graph"] = new JsonArray(new JsonObject { ["@type"] = "Thing", ["name"] = value }) };
            var text = JsonLdGraph.Text(graph);
            Assert.DoesNotMatch("[<>&\\u2028\\u2029]", text);
            Assert.True(JsonNode.DeepEquals(graph, JsonNode.Parse(text)), text);
        }

        // The organization is named to templates by the id the site gave it, and a time is written as the Query API writes one.
        var (first, site) = Resolved(cases["cases"]![0]!);
        var nodes = JsonLdGraph.Build(first, Canonical(first, site), site, new JsonLdOptions
        {
            Organization = new JsonObject { ["@type"] = "Organization", ["@id"] = "https://example.org/#us", ["name"] = "Example" },
            Nodes = context => [new() { ["@type"] = "Article", ["dateModified"] = first.Page.PublishedAt, ["wordCount"] = double.NaN, ["publisher"] = new JsonObject { ["@id"] = context.Ids.Organization } }],
        })!["@graph"]!.AsArray();
        Assert.Equal("https://example.org/#us", (string?)nodes[^1]!["publisher"]!["@id"]);
        Assert.Equal("2027-03-04T08:00:00Z", (string?)nodes[^1]!["dateModified"]);
        Assert.Null(nodes[^1]!["wordCount"]);

        // Relative URLs in the organization are made absolute on the page's origin; the options' object is not changed.
        var given = new JsonObject
        {
            ["@type"] = "Organization",
            ["name"] = "Example AS",
            ["url"] = "/about",
            ["logo"] = "brand/logo.png",
            ["image"] = "/brand/image.jpg",
        };
        var organizationGraph = JsonLdGraph.Build(first, Canonical(first, site), site, new JsonLdOptions { Organization = given })!["@graph"]!.AsArray();
        Assert.Equal(("https://www.example.com/about", "https://www.example.com/brand/logo.png", "https://www.example.com/brand/image.jpg"), ((string?)organizationGraph[0]!["url"], (string?)organizationGraph[0]!["logo"], (string?)organizationGraph[0]!["image"]));
        Assert.Equal(("/about", "brand/logo.png", "/brand/image.jpg"), ((string?)given["url"], (string?)given["logo"], (string?)given["image"]));

        static string Canonical(ResolvedPage page, SiteAddress address) =>
            SeoRules.Canonical(new SeoRules.PageUrls(page.Page.Locale, page.Page.Url, page.Page.UrlLocale, page.Page.Alternates), page.Path, page.Canonical, page.CanonicalLocale, address);

        // A component view's result: one node, several (with nulls), or none.
        static IEnumerable<JsonObject?> Component(JsonNode? part) => part switch
        {
            JsonArray list => list.Select(node => node as JsonObject),
            JsonObject node => [node],
            _ => [null],
        };

        // A component view's piece and its nested views', in document order: the view's own, then each child's, then the next sibling's.
        static IEnumerable<JsonNode?> Views(JsonNode? part)
        {
            if (part is JsonObject view && !view.ContainsKey("@type") && view.ContainsKey("nodes") && view["children"] is JsonArray children)
            {
                yield return view["nodes"];
                foreach (var child in children)
                {
                    foreach (var nested in Views(child))
                    {
                        yield return nested;
                    }
                }
                yield break;
            }
            yield return part;
        }

        // A resolved page from what the Query API returned; a baseUrl is this front end's site on that origin.
        static (ResolvedPage, SiteAddress) Resolved(JsonNode c)
        {
            var (entry, route, options) = ((JsonObject)c["page"]!["entry"]!.DeepClone(), c["page"]!["route"]!, c["options"]!);
            entry["id"] = Guid.Empty.ToString();
            var crumbs = c["page"]!["breadcrumbs"]!.AsArray().Select(b => new Breadcrumb(Guid.Empty, (string)b!["type"]!, (string?)b["sys"]!["title"], (string?)b["sys"]!["url"], (string?)b["sys"]!["locale"]));
            var page = new ResolvedPage(new EntryRead<IPage>(entry, null!), (string)route["path"]!, (string)route["locale"]!, [.. crumbs]) { Canonical = (string?)route["canonical"], CanonicalLocale = (string?)route["canonicalLocale"] };
            return (page, options["baseUrl"] is { } own ? new SiteAddress((string)own!, [], true) : Address(options["site"]!["origins"]!));
        }
    }

    public static TheoryData<string> MarkupCases() => [.. Fixture("stega/markup.json")["cases"]!.AsArray().Where(c => c!["keep"] is null).Select(c => (string)c!["name"]!)];

    /// <summary>Marks left in a page's text and the attributes the overlay reads only, as <c>withMarksInTextOnly</c> leaves them.</summary>
    [Theory]
    [MemberData(nameof(MarkupCases))]
    public void Stega_marks_stay_in_text_only(string name)
    {
        var fixture = Fixture("stega/markup.json");
        var c = fixture["cases"]!.AsArray().Single(c => (string)c!["name"]! == name)!;
        var m = Stega.Encode((string)fixture["address"]!);
        Assert.Equal(((string)c["clean"]!).Replace("{m}", m, StringComparison.Ordinal), Markup.WithMarksInTextOnly(((string)c["html"]!).Replace("{m}", m, StringComparison.Ordinal)));
    }

    /// <summary>HTML with its characters written out and its void elements unclosed, as both renderers mean it.</summary>
    internal static string Plain(string html) => WebUtility.HtmlDecode(Regex.Replace(html, " ?/>", ">"));
}
