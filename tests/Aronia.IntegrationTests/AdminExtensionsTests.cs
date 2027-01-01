using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Aronia.Admin;
using Aronia.AspNetCore;
using Aronia.Hosting;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// The host side of admin extensions (docs/spec/13-admin.md#extensions, ADR 0047): registration, startup checks,
/// serving under /admin/static/ext/{name}/, the page config, and the import map's hash in the content security policy.
/// </summary>
public sealed class AdminExtensionsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Assembly Files => typeof(AdminExtensionsTests).Assembly;

    private static Task<AroniaTestHost> StartAsync(Action<AroniaBuilder>? configure = null, ILoggerProvider? logs = null) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>();
            if (logs is not null)
            {
                cms.Services.AddSingleton<ILoggerProvider>(logs);
            }
            configure?.Invoke(cms);
        });

    private static HttpClient Client(AroniaTestHost host) => new(host.CreateHandler()) { BaseAddress = new Uri("http://localhost/") };

    private static async Task<string> AdminConfigTextAsync(AroniaTestHost host)
    {
        using var client = Client(host);
        var html = await client.GetStringAsync("/admin/", Ct);
        var start = html.IndexOf("name=\"aronia-config\" content=\"", StringComparison.Ordinal) + "name=\"aronia-config\" content=\"".Length;
        return WebUtility.HtmlDecode(html[start..html.IndexOf('"', start)]);
    }

    private static async Task<JsonNode> AdminConfigAsync(AroniaTestHost host) => JsonNode.Parse(await AdminConfigTextAsync(host))!;

    private static AdminBundle SyntheticBundle(string? importMapContents)
    {
        var script = importMapContents is null ? "" : $"<script type=\"importmap\">{importMapContents}</script>";
        var index = $"<!doctype html><html><head>{script}<meta name=\"aronia-config\" content=\"{{}}\" /></head><body><div id=\"root\"></div></body></html>";
        return new AdminBundle { Index = index, ImportMapHash = AdminBundle.ImportMapHashOf(index), Assets = new Dictionary<string, EmbeddedFile>() };
    }

    private static async Task<string> RefusedAsync(Action<AroniaBuilder> register)
    {
        var refused = await Assert.ThrowsAsync<AroniaStartupException>(() =>
            AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
            {
                cms.AddSite<MainSite>().AddAdmin();
                register(cms);
            }));
        return refused.Message;
    }

    [Fact]
    public async Task The_page_config_has_no_extensions_without_any()
    {
        await using var host = await StartAsync(cms => cms.AddAdmin());
        var config = await AdminConfigAsync(host);
        Assert.False(config.AsObject().ContainsKey("extensions"));
    }

    [Fact]
    public async Task The_page_config_names_each_extension_with_its_base_script_styles_and_editors()
    {
        await using var host = await StartAsync(cms => cms
            .AddAdminExtension("opening-hours", x => x.Files(Files, "ext-ok").Editor("week"))
            .AddAdminExtension("plain", x => x.Files(Files, "ext-empty-styles"))
            .AddAdmin());
        var config = await AdminConfigAsync(host);
        var extensions = config["extensions"]!.AsObject();
        Assert.Equal(["opening-hours", "plain"], extensions.Select(e => e.Key));
        Assert.Equal(
            """{"api":1,"base":"/admin/static/ext/opening-hours/","script":"index-3f2a.js","styles":["index-9b1c.css"],"editors":["week"]}""",
            extensions["opening-hours"]!.ToJsonString());
        Assert.Equal(
            """{"api":1,"base":"/admin/static/ext/plain/","script":"index.js","styles":[],"editors":[]}""",
            extensions["plain"]!.ToJsonString());
    }

    [Fact]
    public async Task The_page_config_names_a_sections_titles_icon_and_operations()
    {
        await using var host = await StartAsync(cms => cms
            .AddAdminExtension("opening-hours", x => x
                .Files(Files, "ext-ok")
                .Section(s => s.Title("en", "Opening hours").Title("nb", "Åpningstider").Icon("clock").ShownFor("entries.find")))
            .AddAdmin());
        var config = await AdminConfigAsync(host);
        var extension = config["extensions"]!["opening-hours"]!;
        Assert.Equal(1, (int)extension["api"]!);
        Assert.Equal("/admin/static/ext/opening-hours/", (string)extension["base"]!);
        Assert.Equal("index-3f2a.js", (string)extension["script"]!);
        Assert.Equal("index-9b1c.css", (string)extension["styles"]![0]!);
        var section = extension["section"]!;
        Assert.Equal("Opening hours", (string)section["titles"]!["en"]!);
        Assert.Equal("Åpningstider", (string)section["titles"]!["nb"]!);
        Assert.Equal("clock", (string)section["icon"]!);
        Assert.Equal(["entries.find"], section["operations"]!.AsArray().Select(o => (string)o!));
    }

    [Fact]
    public async Task Every_invalid_section_registration_is_refused_at_startup_naming_the_extension_and_what_to_do()
    {
        var message = await RefusedAsync(cms => cms
            .AddAdminExtension("no-en-title", x => x.Files(Files, "ext-ok").Section(s => s.Title("nb", "Tittel").Icon("inbox").ShownFor("entries.find")))
            .AddAdminExtension("empty-en-title", x => x.Files(Files, "ext-ok").Section(s => s.Title("en", " ").Icon("inbox").ShownFor("entries.find")))
            .AddAdminExtension("unknown-language", x => x.Files(Files, "ext-ok").Section(s => s.Title("en", "Good").Title("xx", "Bad").Icon("inbox").ShownFor("entries.find")))
            .AddAdminExtension("unknown-icon", x => x.Files(Files, "ext-ok").Section(s => s.Title("en", "Good").Icon("no-such-icon").ShownFor("entries.find")))
            .AddAdminExtension("no-icon", x => x.Files(Files, "ext-ok").Section(s => s.Title("en", "Good").ShownFor("entries.find")))
            .AddAdminExtension("no-operation", x => x.Files(Files, "ext-ok").Section(s => s.Title("en", "Good").Icon("inbox")))
            .AddAdminExtension("unknown-operation", x => x.Files(Files, "ext-ok").Section(s => s.Title("en", "Good").Icon("inbox").ShownFor("no.such.operation")))
            .AddAdminExtension("two-sections", x => x.Files(Files, "ext-ok").Section(s => s.Title("en", "One").Icon("inbox").ShownFor("entries.find")).Section(s => s.Title("en", "Two").Icon("clock").ShownFor("entries.find"))));

        Assert.StartsWith("Aronia can't start:", message, StringComparison.Ordinal);
        Assert.Contains("The admin extension 'no-en-title' has a section without an English title", message, StringComparison.Ordinal);
        Assert.Contains("Title(\"en\", \"...\")", message, StringComparison.Ordinal);
        Assert.Contains("The admin extension 'empty-en-title' has an empty section title in 'en'", message, StringComparison.Ordinal);
        Assert.Contains("The admin extension 'unknown-language' has a section title in 'xx', which isn't a UI language", message, StringComparison.Ordinal);
        Assert.Contains("The admin extension 'unknown-icon' names the section icon 'no-such-icon', which isn't one of the admin's icons", message, StringComparison.Ordinal);
        Assert.Contains("The admin extension 'no-icon' has a section without an icon", message, StringComparison.Ordinal);
        Assert.Contains("The admin extension 'no-operation' has a section without an operation", message, StringComparison.Ordinal);
        Assert.Contains("The admin extension 'unknown-operation' names the section operation 'no.such.operation', which the host doesn't have", message, StringComparison.Ordinal);
        Assert.Contains("The admin extension 'two-sections' calls Section() more than once", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Every_admin_address_and_the_static_files_folder_are_reserved_section_names()
    {
        var fixture = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(CompleteModelTests.RepositoryRoot(), "tests", "fixtures", "admin-sections", "addresses.json"), Ct))!;
        var reserved = fixture["reserved"]!.AsArray().Select(n => (string)n!).ToArray();
        Assert.Equal(AdminExtensionRegistry.ReservedNames, reserved);
        foreach (var name in reserved)
        {
            var message = await RefusedAsync(cms => cms.AddAdminExtension(name, x => x.Files(Files, "ext-ok").Section(s => s.Title("en", "Hours").Icon("inbox").ShownFor("entries.find"))));
            Assert.Contains($"The admin extension '{name}' has the name of one of the admin's own addresses", message, StringComparison.Ordinal);
            Assert.Contains("Choose another name", message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_reserved_name_is_allowed_for_an_extension_without_a_section()
    {
        await using var host = await StartAsync(cms => cms.AddAdminExtension("settings", x => x.Files(Files, "ext-ok").Editor("week")).AddAdmin());
        var config = await AdminConfigAsync(host);
        var extension = config["extensions"]!["settings"]!;
        Assert.Equal("week", (string)extension["editors"]![0]!);
        Assert.False(extension.AsObject().ContainsKey("section"));
    }

    [Fact]
    public async Task Section_icon_names_match_the_shared_fixture()
    {
        var fixture = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(CompleteModelTests.RepositoryRoot(), "tests", "fixtures", "admin-sections", "icons.json"), Ct))!;
        var icons = fixture["icons"]!.AsArray().Select(n => (string)n!).ToArray();
        Assert.Equal(AdminSectionIcons.Names, icons);
    }

    [Fact]
    public async Task Extension_files_are_served_from_memory_with_the_admins_headers_brotli_etag_and_immutable_caching()
    {
        await using var host = await StartAsync(cms => cms.AddAdmin().AddAdminExtension("opening-hours", x => x.Files(Files, "ext-ok").Editor("week")));
        using var http = Client(host);
        const string script = "/admin/static/ext/opening-hours/index-3f2a.js";
        const string style = "/admin/static/ext/opening-hours/index-9b1c.css";
        const string chunk = "/admin/static/ext/opening-hours/chunks/extra-7c2d.js";

        using var page = await http.GetAsync("/admin/", Ct);
        var csp = page.Headers.GetValues("Content-Security-Policy").Single();
        using var asset = await http.GetAsync(script, Ct);
        Assert.Equal(HttpStatusCode.OK, asset.StatusCode);
        Assert.Equal("text/javascript", asset.Content.Headers.ContentType!.MediaType);
        Assert.Equal("utf-8", asset.Content.Headers.ContentType!.CharSet);
        Assert.Contains("public", asset.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
        Assert.Equal(TimeSpan.FromDays(365), asset.Headers.CacheControl.MaxAge);
        Assert.Contains("immutable", asset.Headers.CacheControl.ToString(), StringComparison.Ordinal);
        Assert.NotNull(asset.Headers.ETag);
        Assert.Equal(csp, asset.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("DENY", asset.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("nosniff", asset.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("no-referrer", asset.Headers.GetValues("Referrer-Policy").Single());
        Assert.Equal("same-origin", asset.Headers.GetValues("Cross-Origin-Opener-Policy").Single());
        var plain = await asset.Content.ReadAsByteArrayAsync(Ct);
        Assert.Contains("api.editor(\"week\"", Encoding.UTF8.GetString(plain), StringComparison.Ordinal);

        using (var again = new HttpRequestMessage(HttpMethod.Get, script))
        {
            again.Headers.IfNoneMatch.Add(asset.Headers.ETag!);
            Assert.Equal(HttpStatusCode.NotModified, (await http.SendAsync(again, Ct)).StatusCode);
        }

        using (var compressedRequest = new HttpRequestMessage(HttpMethod.Get, script))
        {
            compressedRequest.Headers.TryAddWithoutValidation("Accept-Encoding", "br");
            using var compressed = await http.SendAsync(compressedRequest, Ct);
            Assert.Equal(HttpStatusCode.OK, compressed.StatusCode);
            Assert.Equal(["br"], compressed.Content.Headers.ContentEncoding);
            Assert.Equal(["Accept-Encoding"], compressed.Headers.Vary);
            Assert.NotEqual(asset.Headers.ETag!.ToString(), compressed.Headers.ETag!.ToString());
            var body = await compressed.Content.ReadAsByteArrayAsync(Ct);
            await using var brotli = new BrotliStream(new MemoryStream(body), CompressionMode.Decompress);
            using var unpacked = new MemoryStream();
            await brotli.CopyToAsync(unpacked, Ct);
            Assert.Equal(plain, unpacked.ToArray());
        }

        using (var head = new HttpRequestMessage(HttpMethod.Head, script))
        {
            using var response = await http.SendAsync(head, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(plain.LongLength, response.Content.Headers.ContentLength);
            Assert.Empty(await response.Content.ReadAsByteArrayAsync(Ct));
        }

        using (var css = await http.GetAsync(style, Ct))
        {
            Assert.Equal(HttpStatusCode.OK, css.StatusCode);
            Assert.Equal("text/css", css.Content.Headers.ContentType!.MediaType);
            Assert.Contains(".opening-hours", await css.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }
        using (var nested = await http.GetAsync(chunk, Ct))
        {
            Assert.Equal(HttpStatusCode.OK, nested.StatusCode);
            Assert.Equal("text/javascript", nested.Content.Headers.ContentType!.MediaType);
        }

        // extension.json itself isn't served, and unknown names or files, another case, or a path with .. are 404s with no-store.
        foreach (var missing in new[]
        {
            "/admin/static/ext/opening-hours/extension.json",
            "/admin/static/ext/unknown/index-3f2a.js",
            "/admin/static/ext/opening-hours/missing.js",
            "/admin/static/ext/Opening-hours/index-3f2a.js",
            "/admin/static/ext/opening-hours/INDEX-3F2A.JS",
            "/admin/static/ext/opening-hours/",
            "/admin/static/ext/opening-hours/%2e%2e%2fextension.json",
            "/admin/static/ext/opening-hours/..%2f..%2findex.html",
            "/admin/static/ext/opening-hours/%2e%2e/%2e%2e/index.html",
            "/admin/static/ext/opening-hours/chunks/..%2f..%2fextension.json",
            "/admin/static/ext/opening-hours/%2e%2e%5cindex.html",
        })
        {
            using var response = await http.GetAsync(missing, Ct);
            Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{missing} answered {(int)response.StatusCode}");
            Assert.True(response.Headers.CacheControl!.NoStore, $"{missing} was not no-store");
            Assert.DoesNotContain("api.editor", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_policy_adds_only_the_import_maps_hash_and_never_unsafe_inline()
    {
        var without = AdminEndpoints.ContentSecurityPolicyFor([], []);
        Assert.Equal(AdminEndpoints.ContentSecurityPolicy, without);
        Assert.DoesNotContain("sha256-", without, StringComparison.Ordinal);
        Assert.DoesNotContain("unsafe-inline", without, StringComparison.Ordinal);

        const string contents = "{\"imports\":{\"react\":\"/admin/static/react.js\"}}";
        var index = $"<script type=\"importmap\">{contents}</script>";
        var hash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(contents)));
        Assert.Equal(hash, AdminBundle.ImportMapHashOf(index));
        Assert.Null(AdminBundle.ImportMapHashOf("<script type=\"module\" src=\"/admin/static/index.js\"></script>"));
        Assert.Null(AdminBundle.ImportMapHashOf("<!doctype html><html><head></head></html>"));

        var with = AdminEndpoints.ContentSecurityPolicyFor(["https://www.example.com"], ["https://preview.example.com"], AdminBundle.ImportMapHashOf(index));
        var expected = AdminEndpoints.ContentSecurityPolicy
            .Replace("script-src 'self'", $"script-src 'self' 'sha256-{hash}'", StringComparison.Ordinal)
            .Replace("img-src 'self' data:;", "img-src 'self' data: https://www.example.com;", StringComparison.Ordinal)
            + "; frame-src https://preview.example.com";
        Assert.Equal(expected, with);
        Assert.DoesNotContain("unsafe-inline", with, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_page_policy_and_headers_add_the_import_maps_hash_only_when_the_embedded_index_has_one()
    {
        const string contents = "{ \"imports\": { \"react\": \"/admin/static/react.js\" } }";
        var hash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(contents)));

        await using (var without = await StartAsync(cms =>
        {
            cms.Services.AddSingleton(SyntheticBundle(null));
            cms.AddAdmin();
        }))
        {
            using var http = Client(without);
            using var page = await http.GetAsync("/admin/", Ct);
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            var csp = page.Headers.GetValues("Content-Security-Policy").Single();
            Assert.Contains("script-src 'self';", csp, StringComparison.Ordinal);
            Assert.DoesNotContain("sha256-", csp, StringComparison.Ordinal);
            Assert.DoesNotContain("unsafe-inline", csp, StringComparison.Ordinal);
            AssertAdminHeaders(page);
        }

        await using (var with = await StartAsync(cms =>
        {
            cms.Services.AddSingleton(SyntheticBundle(contents));
            cms.AddAdmin();
        }))
        {
            using var http = Client(with);
            using var page = await http.GetAsync("/admin/", Ct);
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            var csp = page.Headers.GetValues("Content-Security-Policy").Single();
            Assert.Contains($"script-src 'self' 'sha256-{hash}';", csp, StringComparison.Ordinal);
            Assert.DoesNotContain("unsafe-inline", csp, StringComparison.Ordinal);
            AssertAdminHeaders(page);
        }
    }

    private static void AssertAdminHeaders(HttpResponseMessage page)
    {
        Assert.Equal("DENY", page.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("nosniff", page.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("no-referrer", page.Headers.GetValues("Referrer-Policy").Single());
        Assert.Equal("same-origin", page.Headers.GetValues("Cross-Origin-Opener-Policy").Single());
        Assert.True(page.Headers.CacheControl!.NoStore);
    }

    [Fact]
    public async Task Every_invalid_registration_is_refused_at_startup_naming_the_extension_and_what_to_do()
    {
        var message = await RefusedAsync(cms => cms
            .AddAdminExtension("dup", x => x.Files(Files, "ext-ok"))
            .AddAdminExtension("dup", x => x.Files(Files, "ext-ok"))
            .AddAdminExtension("dup-editor", x => x.Files(Files, "ext-ok").Editor("week").Editor("week"))
            .AddAdminExtension("no-files", x => x.Editor("week"))
            .AddAdminExtension("missing-prefix", x => x.Files(Files, "ext-nothing-here"))
            .AddAdminExtension("no-json", x => x.Files(Files, "ext-no-json"))
            .AddAdminExtension("bad-json", x => x.Files(Files, "ext-bad-json"))
            .AddAdminExtension("bad-types", x => x.Files(Files, "ext-bad-types"))
            .AddAdminExtension("missing-script", x => x.Files(Files, "ext-missing-script"))
            .AddAdminExtension("missing-style", x => x.Files(Files, "ext-missing-style"))
            .AddAdminExtension("traversal", x => x.Files(Files, "ext-traversal"))
            .AddAdminExtension("absolute", x => x.Files(Files, "ext-absolute"))
            .AddAdminExtension("Bad_Name", x => x.Files(Files, "ext-ok"))
            .AddAdminExtension("good", x => x.Files(Files, "ext-ok").Editor("week-days")));

        Assert.StartsWith("Aronia can't start:", message, StringComparison.Ordinal);
        Assert.Contains("The admin extension 'dup' is registered twice", message, StringComparison.Ordinal);
        Assert.Contains("AddAdminExtension()", message, StringComparison.Ordinal);
        Assert.Contains("The admin extension 'dup-editor' names the editor 'week' twice", message, StringComparison.Ordinal);
        Assert.Contains("The admin extension 'no-files' has no files", message, StringComparison.Ordinal);
        Assert.Contains("Call Files(assembly, prefix)", message, StringComparison.Ordinal);
        Assert.Contains("The admin extension 'missing-prefix' has no files", message, StringComparison.Ordinal);
        Assert.Contains("The admin extension 'no-json' has no extension.json", message, StringComparison.Ordinal);
        Assert.Contains("The admin extension 'bad-json' has a malformed extension.json", message, StringComparison.Ordinal);
        Assert.Contains("The admin extension 'bad-types' has a malformed extension.json", message, StringComparison.Ordinal);
        Assert.Contains("The admin extension 'missing-script' names the script 'missing-3f2a.js'", message, StringComparison.Ordinal);
        Assert.Contains("The admin extension 'missing-style' names the style 'missing-9b1c.css'", message, StringComparison.Ordinal);
        Assert.Contains("The admin extension 'traversal' names the script '../secret.js'", message, StringComparison.Ordinal);
        Assert.Contains("Use a relative path inside the build output", message, StringComparison.Ordinal);
        Assert.Contains("The admin extension 'absolute' names the script '/index.js'", message, StringComparison.Ordinal);
        Assert.Contains("The admin extension name 'Bad_Name' is not valid", message, StringComparison.Ordinal);
        Assert.Contains("The editor name 'week-days' of the admin extension 'good' is not valid", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_AddAdmin_a_registration_does_nothing()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>();
            // Invalid if AddAdmin() were present: no AddAdmin() means no validation, no files served and no warning.
            cms.AddAdminExtension("opening-hours", x => x.Files(Files, "ext-missing-script").Editor("week"));
        });
        using var http = Client(host);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/admin/static/ext/opening-hours/index.js", Ct)).StatusCode);
    }

    [Fact]
    public async Task An_extension_built_for_another_api_version_warns_at_startup_and_is_still_configured()
    {
        var logs = new CapturingLoggerProvider();
        await using var host = await StartAsync(cms => cms.AddAdmin().AddAdminExtension("opening-hours", x => x.Files(Files, "ext-api2").Editor("week")), logs);
        var warning = Assert.Single(logs.Entries, e => e.Category.Contains("AdminExtensionCheck", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("opening-hours", warning.Message, StringComparison.Ordinal);
        Assert.Contains("API version 2", warning.Message, StringComparison.Ordinal);
        Assert.Contains("supports version 1", warning.Message, StringComparison.Ordinal);
        Assert.Contains("built-in editors", warning.Message, StringComparison.Ordinal);

        var config = await AdminConfigAsync(host);
        Assert.Equal(2, (int)config["extensions"]!["opening-hours"]!["api"]!);
        Assert.Equal("/admin/static/ext/opening-hours/", (string?)config["extensions"]!["opening-hours"]!["base"]);

        using var http = Client(host);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/admin/static/ext/opening-hours/index.js", Ct)).StatusCode);
    }

    [Fact]
    public async Task A_models_editor_key_that_no_extension_provides_warns_once_listing_every_missing_key()
    {
        var logs = new CapturingLoggerProvider();
        await using (var host = await AroniaTestHost.StartAsync<EditorModel>(cms =>
        {
            cms.AddSite<MainSite>();
            cms.Services.AddSingleton<ILoggerProvider>(logs);
            cms.AddAdmin();
        }))
        {
            var warning = Assert.Single(logs.Entries, e => e.Category.Contains("AdminExtensionCheck", StringComparison.Ordinal));
            Assert.Equal(LogLevel.Warning, warning.Level);
            Assert.Contains("opening-hours/week", warning.Message, StringComparison.Ordinal);
            Assert.Contains("acme/robots", warning.Message, StringComparison.Ordinal);
            Assert.Contains("AddAdminExtension(name, ...)", warning.Message, StringComparison.Ordinal);
            Assert.Contains("Editor(editor)", warning.Message, StringComparison.Ordinal);
        }

        var clean = new CapturingLoggerProvider();
        await using (await AroniaTestHost.StartAsync<EditorModel>(cms =>
        {
            cms.AddSite<MainSite>();
            cms.Services.AddSingleton<ILoggerProvider>(clean);
            cms.AddAdmin()
                .AddAdminExtension("opening-hours", x => x.Files(Files, "ext-ok").Editor("week"))
                .AddAdminExtension("acme", x => x.Files(Files, "ext-ok").Editor("robots"));
        }))
        {
            Assert.DoesNotContain(clean.Entries, e => e.Category.Contains("AdminExtensionCheck", StringComparison.Ordinal));
        }
    }

    /// <summary>TestModel with a custom editor on an entry field and one on a nested plain object's field.</summary>
    private sealed class EditorModel : IContentModel
    {
        public static ContentModel Model { get; } = Build();

        private static ContentModel Build()
        {
            var source = TestModel.TestModel.Model;
            var manifest = JsonNode.Parse(source.ManifestJson)!.AsObject();
            var summary = manifest["types"]!.AsArray().OfType<JsonObject>()
                .Single(t => (string?)t["key"] == "article")!["fields"]!.AsArray().OfType<JsonObject>()
                .Single(f => (string?)f["key"] == "summary")!;
            summary["editor"] = "opening-hours/week";
            var robots = manifest["objects"]!.AsArray().OfType<JsonObject>()
                .Single(o => (string?)o["name"] == "SeoMeta")!["fields"]!.AsArray().OfType<JsonObject>()
                .Single(f => (string?)f["key"] == "robots")!;
            robots["editor"] = "acme/robots";
            var hash = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(manifest.ToJsonString() + "admin-extension-editor")));
            manifest["hash"] = hash;
            return new ContentModel(manifest.ToJsonString(), hash, source.Types, source.Sites);
        }
    }
}
