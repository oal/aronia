using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Aronia.Admin;
using Aronia.Mcp;

namespace Aronia.IntegrationTests;

/// <summary>M8-C: the host serves the review and approval UI at /admin (AddAdmin()): the embedded bundle, the SPA's pages, hardening.</summary>
public sealed partial class RemoteMcpTests
{
    [Fact]
    public async Task The_host_serves_the_review_ui_at_admin_with_hashed_immutable_assets_and_the_auth_pages_hardening()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Sites:main:PreviewUrl"] = "https://www.example.com/preview#token={token}" }, configure: c => c.AddMcp().AddAdmin());
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = setup.Host.Address };

        using (var bare = await http.GetAsync("/admin", Ct))
        {
            Assert.Equal(HttpStatusCode.Found, bare.StatusCode);
            Assert.Equal("/admin/", bare.Headers.Location!.OriginalString);
        }

        using (var root = await http.GetAsync("/admin/", Ct))
        {
            Assert.True(root.StatusCode == HttpStatusCode.OK, $"/admin/ answered {(int)root.StatusCode}");
        }

        // Every page of the UI's router is the index page (the approval URLs the CLI and MCP give open here).
        using var page = await http.GetAsync($"/admin/changesets/{Guid.NewGuid()}", Ct);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("text/html", page.Content.Headers.ContentType!.MediaType);
        var csp = page.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("script-src 'self'", csp, StringComparison.Ordinal);
        Assert.Contains("; media-src 'self'; connect-src 'self';", csp, StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'none'", csp, StringComparison.Ordinal);
        // M13-B: the preview pane frames the site's preview origin, and nothing else.
        Assert.EndsWith("; frame-src https://www.example.com", csp, StringComparison.Ordinal);
        Assert.DoesNotContain("unsafe-inline", csp, StringComparison.Ordinal);
        Assert.Equal("DENY", page.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("nosniff", page.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.True(page.Headers.CacheControl!.NoStore);
        var html = await page.Content.ReadAsStringAsync(Ct);
        // Each site's preview address comes from sites.list, not the page.
        Assert.DoesNotContain("&quot;previewUrl&quot;", html, StringComparison.Ordinal);
        // The shipped UI languages, from the core's one list (the page picks among them).
        Assert.Contains("&quot;languages&quot;:[&quot;en&quot;,&quot;nb&quot;,&quot;da&quot;,&quot;sv&quot;,&quot;de&quot;,&quot;fr&quot;]", html, StringComparison.Ordinal);
        // No inline style either: React Aria's pressable rule is in the stylesheet, and the page marks it present.
        Assert.DoesNotMatch("<style[\\s>]", html);
        Assert.Contains("id=\"react-aria-pressable-style\"", html, StringComparison.Ordinal);
        // One script without a src: the import map extensions share the admin's modules through (ADR 0047), which the policy
        // names by its hash.
        var inline = Assert.Single(Regex.Matches(html, "<script(?![^>]*\\ssrc=)([^>]*)>(.*?)</script>", RegexOptions.Singleline));
        Assert.Equal(" type=\"importmap\"", inline.Groups[1].Value);
        var importMapHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(inline.Groups[2].Value)));
        Assert.Contains($"script-src 'self' 'sha256-{importMapHash}';", csp, StringComparison.Ordinal);
        var script = Regex.Match(html, "src=\"(/admin/static/[^\"]+\\.js)\"").Groups[1].Value;
        var style = Regex.Match(html, "href=\"(/admin/static/[^\"]+\\.css)\"").Groups[1].Value;
        Assert.NotEmpty(script);
        Assert.NotEmpty(style);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"/admin/settings/passkeys", Ct)).StatusCode);
        // The media library's address is a page of the router, not the bundle's files (M14-B).
        using (var library = await http.GetAsync("/admin/assets?view=list", Ct))
        {
            Assert.Equal(HttpStatusCode.OK, library.StatusCode);
            Assert.Contains("<div id=\"root\">", await library.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        // Hashed files: cached for a year, immutable, with an ETag.
        using var asset = await http.GetAsync(script, Ct);
        Assert.Equal(HttpStatusCode.OK, asset.StatusCode);
        Assert.Equal("text/javascript", asset.Content.Headers.ContentType!.MediaType);
        Assert.Contains("immutable", asset.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
        Assert.Equal(TimeSpan.FromDays(365), asset.Headers.CacheControl.MaxAge);
        using (var again = new HttpRequestMessage(HttpMethod.Get, script))
        {
            again.Headers.IfNoneMatch.Add(asset.Headers.ETag!);
            Assert.Equal(HttpStatusCode.NotModified, (await http.SendAsync(again, Ct)).StatusCode);
        }
        // Text goes compressed to those who accept Brotli, under an ETag of its own; a font has one form.
        foreach (var text in new[] { script, style })
        {
            await CompressedWithBrotliAsync(http, text);
        }
        using var css = await http.GetAsync(style, Ct);
        Assert.Equal("text/css", css.Content.Headers.ContentType!.MediaType);
        // Figtree comes with the bundle (M16-A): the stylesheet names its hashed files, served as fonts (font-src 'self').
        var fonts = Regex.Matches(await css.Content.ReadAsStringAsync(Ct), "url\\(\"?(/admin/static/[^\")]+\\.woff2)").Select(m => m.Groups[1].Value).Distinct().ToList();
        Assert.Equal(2, fonts.Count);
        foreach (var font in fonts)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, font) { Headers = { { "Accept-Encoding", "br" } } };
            using var file = await http.SendAsync(request, Ct);
            Assert.Equal(HttpStatusCode.OK, file.StatusCode);
            Assert.Equal("font/woff2", file.Content.Headers.ContentType!.MediaType);
            Assert.Empty(file.Content.Headers.ContentEncoding);
            Assert.Empty(file.Headers.Vary);
        }
        Assert.Contains("font-src 'self'", csp, StringComparison.Ordinal);
        // A missing file is a 404, never the index page.
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/admin/static/missing.js", Ct)).StatusCode);
    }

    /// <summary>An embedded text file in both its forms: plain, and with Brotli for a request that accepts it.</summary>
    private static async Task CompressedWithBrotliAsync(HttpClient http, string path)
    {
        async Task<HttpResponseMessage> SendAsync(string? accept, string? ifNoneMatch = null, HttpMethod? method = null)
        {
            using var request = new HttpRequestMessage(method ?? HttpMethod.Get, path);
            if (accept is not null)
            {
                request.Headers.TryAddWithoutValidation("Accept-Encoding", accept);
            }
            if (ifNoneMatch is not null)
            {
                request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
            }
            return await http.SendAsync(request, Ct);
        }
        using var plain = await SendAsync(null);
        var bytes = await plain.Content.ReadAsByteArrayAsync(Ct);
        var etag = plain.Headers.ETag!.ToString();
        Assert.Empty(plain.Content.Headers.ContentEncoding);
        Assert.Equal(["Accept-Encoding"], plain.Headers.Vary);
        foreach (var accept in new[] { "gzip, deflate", "br;q=0", "gzip, br;q=0.0", "brotli" })
        {
            using var refused = await SendAsync(accept);
            Assert.Empty(refused.Content.Headers.ContentEncoding);
            Assert.Equal(etag, refused.Headers.ETag!.ToString());
            Assert.Equal(bytes, await refused.Content.ReadAsByteArrayAsync(Ct));
        }

        using var compressed = await SendAsync("gzip, deflate, br;q=0.8, zstd");
        var body = await compressed.Content.ReadAsByteArrayAsync(Ct);
        var brotliTag = compressed.Headers.ETag!.ToString();
        Assert.Equal(["br"], compressed.Content.Headers.ContentEncoding);
        Assert.Equal(["Accept-Encoding"], compressed.Headers.Vary);
        Assert.Equal(plain.Content.Headers.ContentType, compressed.Content.Headers.ContentType);
        Assert.Equal(plain.Headers.CacheControl, compressed.Headers.CacheControl);
        Assert.NotEqual(etag, brotliTag);
        Assert.True(body.Length < bytes.Length / 2, $"{path}: {bytes.Length} bytes, {body.Length} with Brotli");
        using var unpacked = new MemoryStream();
        await using (var brotli = new BrotliStream(new MemoryStream(body), CompressionMode.Decompress))
        {
            await brotli.CopyToAsync(unpacked, Ct);
        }
        Assert.Equal(bytes, unpacked.ToArray());

        foreach (var (accept, own, other, length) in new[] { ((string?)null, etag, brotliTag, bytes.Length), ("br", brotliTag, etag, body.Length) })
        {
            using var head = await SendAsync(accept, method: HttpMethod.Head);
            Assert.Equal((HttpStatusCode.OK, own, (long?)length), (head.StatusCode, head.Headers.ETag!.ToString(), head.Content.Headers.ContentLength));
            Assert.Empty(await head.Content.ReadAsByteArrayAsync(Ct));
            // Only the form the request would get counts, alone or among others, and weakened by a proxy too.
            foreach (var known in new[] { own, $"{other}, {own}", "W/" + own })
            {
                using var same = await SendAsync(accept, known);
                Assert.Equal((HttpStatusCode.NotModified, own), (same.StatusCode, same.Headers.ETag!.ToString()));
                Assert.Equal(["Accept-Encoding"], same.Headers.Vary);
            }
            using var changed = await SendAsync(accept, other);
            Assert.Equal((HttpStatusCode.OK, own), (changed.StatusCode, changed.Headers.ETag!.ToString()));
        }
    }

    [Fact]
    public async Task Without_a_session_the_ui_asks_for_a_token_and_is_sent_to_sign_in_back_to_the_page()
    {
        // A site without an origin or a preview address has no preview: the page frames nothing.
        await using var setup = await StartAsync(extra: new() { ["Aronia:Sites:main:PreviewUrl"] = "" }, configure: c => c.AddMcp().AddAdmin());
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = setup.Host.Address };
        using (var page = await http.GetAsync("/admin/", Ct))
        {
            var csp = page.Headers.GetValues("Content-Security-Policy").Single();
            Assert.DoesNotContain("frame-src", csp, StringComparison.Ordinal);
            // No origin either: images from the admin's own origin and data: URLs only, media from its own origin only.
            Assert.Contains("img-src 'self' data:; media-src 'self'; connect-src 'self';", csp, StringComparison.Ordinal);
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, "/auth/session/token");
        request.Headers.Add("Origin", setup.Host.Address!.GetLeftPart(UriPartial.Authority));
        using var token = await http.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, token.StatusCode);
        Assert.Contains("/auth/signin", await token.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_preview_check_names_the_admins_origin_configured_or_else_the_issuers()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Admin:Origin"] = "https://cms.example.com/" }, configure: c => c.AddMcp().AddAdmin());
        var created = (await setup.Host.Authoring.PostJson("preview-tokens", new System.Text.Json.Nodes.JsonObject { ["site"] = "main", ["shared"] = true })).Expect(HttpStatusCode.Created).Json;
        var session = (await setup.Host.Query.GetJson("preview", PreviewTests.With((string)created["secret"]!))).Expect(HttpStatusCode.OK);
        Assert.Equal("https://cms.example.com", (string?)session.Json["adminOrigin"]);
    }

    [Fact]
    public async Task Origins_are_scheme_punycode_host_and_port_without_user_info()
    {
        // M14-A: what a browser puts in event.origin and matches CSP sources against: no user info, the host in ASCII, the
        // port only when it isn't the scheme's default.
        await using var setup = await StartAsync(extra: new()
        {
            ["Aronia:Admin:Origin"] = "https://editor:secret@Bücher.Example.com:443/admin/",
            ["Aronia:Sites:main:PreviewUrl"] = "https://Vorschau.Bücher.Example.com:8443/__aronia/preview?path=/#token={token}",
            ["Aronia:Sites:main:Origin"] = "https://Bibliothek.Bücher.Example.com:443",
        }, configure: c => c.AddMcp().AddAdmin());
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = setup.Host.Address };
        using var page = await http.GetAsync("/admin/", Ct);
        var csp = page.Headers.GetValues("Content-Security-Policy").Single();
        Assert.EndsWith("; frame-src https://vorschau.xn--bcher-kva.example.com:8443", csp, StringComparison.Ordinal);
        // The site's origin, where its favicon is (its mark), the same way; media stays on the admin's own origin.
        Assert.Contains("img-src 'self' data: https://bibliothek.xn--bcher-kva.example.com; media-src 'self';", csp, StringComparison.Ordinal);
        var created = (await setup.Host.Authoring.PostJson("preview-tokens", new System.Text.Json.Nodes.JsonObject { ["site"] = "main", ["shared"] = true })).Expect(HttpStatusCode.Created).Json;
        var session = (await setup.Host.Query.GetJson("preview", PreviewTests.With((string)created["secret"]!))).Expect(HttpStatusCode.OK);
        Assert.Equal("https://xn--bcher-kva.example.com", (string?)session.Json["adminOrigin"]);
    }
}
