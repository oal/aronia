using System.Text;
using System.Text.Json.Nodes;
using Aronia.Testing;
using Example.Model;

namespace Aronia.Cli.IntegrationTests;

/// <summary>
/// The rule export --into writes fields back by (docs/spec/08-agents.md#plans): one writer's key names a field (through
/// <c>RenamedFrom</c>) and a path inside it, and writes it in its locale (the site's default when the step names none, or
/// the invariant part). A table of small cases checks the exported plan against applying it, and the five faults found
/// beside it are each a test of their own.
/// </summary>
public sealed class PlanWritersTests
{
    private const string Namespace = "7a1f4c2d-9b3e-4f8a-b6d5-0c1e2f3a4b5c";
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";
    private const string Png2 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Id(string key) => Aronia.Plans.DeterministicId.Create(Guid.Parse(Namespace), key).ToString();

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));

    private static string AssetId(byte[] bytes) => Id("asset:" + Sha(bytes));

    private static string Plan(string steps) =>
        $"version: 1\nnamespace: {Namespace}\nchangeset: {{ title: Writers }}\npublish: true\nsteps:\n{steps}";

    private static readonly string PageAndSettings =
        "  - create: landingPage\n    key: front\n    site: main\n    fields: { slug: front, heading: front }\n"
        + "  - create: newsPage\n    key: news\n    site: main\n    parent: { $key: front }\n    fields: { slug: news, heading: News }\n"
        + "  - create: siteSettings\n    key: settings\n    site: main\n    fields: { newsPage: { $key: news } }\n";

    private static string Article(string fields) =>
        $"  - create: article\n    key: one\n    site: main\n    fields: {{ slug: one, heading: One, publishedOn: 2026-01-02, {fields} }}\n";

    private sealed class RenamedRuleModel : IContentModel
    {
        private const string Hash = "sha256:renamedrules00000000000000000000";

        public static ContentModel Model { get; } = Make();

        private static ContentModel Make()
        {
            var manifest = JsonNode.Parse(ExampleModel.ManifestJson)!.AsObject();
            var types = manifest["types"]!.AsArray();
            var articleSeo = types.Single(t => (string)t!["key"]! == "article")!["fields"]!.AsArray().OfType<JsonObject>()
                .Single(f => (string?)f["key"] == "seo");
            var landing = types.Single(t => (string)t!["key"]! == "landingPage")!["fields"]!.AsArray();
            landing.OfType<JsonObject>().Single(f => (string?)f["key"] == "summary")!["renamedFrom"] = new JsonArray("oldSummary");
            var seo = (JsonObject)articleSeo.DeepClone();
            seo["renamedFrom"] = new JsonArray("oldSeo");
            landing.Add(seo);
            manifest["hash"] = Hash;
            return new ContentModel(manifest.ToJsonString(), Hash, ExampleModel.Model.Types, ExampleModel.Model.Sites);
        }
    }

    private sealed class ComputedRuleModel : IContentModel
    {
        private const string Hash = "sha256:computedrules0000000000000000000";

        public static ContentModel Model { get; } = Make();

        private static ContentModel Make()
        {
            var manifest = JsonNode.Parse(ExampleModel.ManifestJson)!.AsObject();
            var landing = manifest["types"]!.AsArray().Single(t => (string?)t!["key"]! == "landingPage")!.AsObject();
            landing["fields"]!.AsArray().OfType<JsonObject>().Single(f => (string?)f["key"] == "summary")!["renamedFrom"] = new JsonArray("oldSummary");
            var computed = landing["computed"] as JsonArray ?? new JsonArray();
            computed.Add(new JsonObject { ["key"] = "oldSummary", ["kind"] = "text", ["format"] = null, ["nullable"] = false });
            landing["computed"] = computed;
            manifest["hash"] = Hash;
            return new ContentModel(manifest.ToJsonString(), Hash, ExampleModel.Model.Types, ExampleModel.Model.Sites);
        }
    }

    private sealed class DefaultLocaleRuleModel : IContentModel
    {
        private const string Hash = "sha256:defaultlocale0000000000000000000";

        public static ContentModel Model { get; } = Make();

        private static ContentModel Make()
        {
            var manifest = JsonNode.Parse(ExampleModel.ManifestJson)!.AsObject();
            var site = manifest["sites"]!.AsArray().Single(s => (string?)s!["id"] == "docs")!;
            site["locales"] = new JsonArray("nb", "en");
            site["defaultLocale"] = "nb";
            manifest["hash"] = Hash;
            return new ContentModel(manifest.ToJsonString(), Hash, ExampleModel.Model.Types, ExampleModel.Model.Sites);
        }
    }

    private static Task<AroniaTestHost> StartAsync(string model) => model switch
    {
        "renamed" => SampleHost.StartAsync<RenamedRuleModel>(),
        "computed" => SampleHost.StartAsync<ComputedRuleModel>(),
        "defaultLocale" => SampleHost.StartAsync<DefaultLocaleRuleModel>(),
        _ => SampleHost.StartAsync(),
    };

    private static async Task<(CliSession Cli, string Folder)> SessionAsync(AroniaTestHost host)
    {
        var cli = new CliSession(host);
        await cli.LoginAsync();
        var folder = Directory.CreateDirectory(Path.Combine(cli.Home, "plan")).FullName;
        Directory.CreateDirectory(Path.Combine(folder, "files"));
        await File.WriteAllBytesAsync(Path.Combine(folder, "files", "dot.png"), Convert.FromBase64String(Png), Ct);
        return (cli, folder);
    }

    private static async Task ConfirmedAsync(CliSession cli, params string[] args)
    {
        var first = await cli.RunAsync(args);
        if (first.Exit != 0)
        {
            (await cli.RunAsync([.. args, "--confirm", (string)first.Problem["details"]!["confirmToken"]!])).Ok();
        }
    }

    private static async Task<string> WriteAsync(string folder, string text)
    {
        var path = Path.Combine(folder, "plan.yaml");
        await File.WriteAllTextAsync(path, text, Ct);
        return path;
    }

    private static async Task<JsonObject> ReadPlanAsync(string path) =>
        Aronia.Cli.Plans.Yaml.Parse(await File.ReadAllTextAsync(path, Ct), path)!.AsObject();

    private static async Task<JsonObject> FieldsAsync(CliSession cli, string id, string? locale)
    {
        var args = locale is null ? new[] { "get", id, "--full" } : ["get", id, "--locale", locale, "--full"];
        return (JsonObject)(await cli.RunAsync(args)).Ok().Data!["fields"]!;
    }

    private static async Task<Dictionary<string, string>> ContentAsync(CliSession cli, string id)
    {
        var full = (await cli.RunAsync("get", id, "--full")).Ok().Data!;
        var locales = full["sys"]?["locales"]?.AsArray().Select(l => (string?)l).Where(l => l is not null).Select(l => l!).ToList() ?? [];
        var content = new Dictionary<string, string>(StringComparer.Ordinal);
        if (locales.Count == 0)
        {
            content[""] = (await FieldsAsync(cli, id, null)).ToJsonString();
            return content;
        }
        foreach (var locale in locales)
        {
            content[locale] = (await FieldsAsync(cli, id, locale)).ToJsonString();
        }
        return content;
    }

    private static async Task EditAsync(CliSession cli, string id, string? locale, JsonObject set)
    {
        var input = new JsonObject { ["entry"] = id, ["set"] = set.DeepClone() };
        if (locale is not null)
        {
            input["locale"] = locale;
        }
        (await cli.RunAsync("op", "entries.update", "--input", input.ToJsonString())).Ok();
        await ConfirmedAsync(cli, "publish", id);
    }

    private static async Task ApplyToSourceAsync(AroniaTestHost host, string plan, string id)
    {
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var before = await ContentAsync(cli, id);
        (await cli.RunAsync("apply", plan)).Ok();
        Assert.Equal(before, await ContentAsync(cli, id));
    }

    private static async Task AssertTargetAsync(AroniaTestHost sourceHost, AroniaTestHost targetHost, string folder, string plan, string id)
    {
        using var from = new CliSession(sourceHost);
        using var to = new CliSession(targetHost);
        await from.LoginAsync();
        await to.LoginAsync();
        var expected = await ContentAsync(from, id);
        File.Copy(Path.Combine(folder, "files", "dot.png"), Path.Combine(Directory.CreateDirectory(Path.Combine(to.Home, "plan", "files")).FullName, "dot.png"), overwrite: true);
        File.Copy(plan, Path.Combine(to.Home, "plan", "plan.yaml"), overwrite: true);
        (await to.RunAsync("apply", Path.Combine(to.Home, "plan", "plan.yaml"))).Ok();
        Assert.Equal(expected, await ContentAsync(to, id));
    }

    public static IEnumerable<object[]> RuleCases()
    {
        yield return
        [
            "whole", "sample",
            Plan("  - create: landingPage\n    key: one\n    site: main\n    fields: { slug: one, heading: One, summary: Hello }\n"),
            """{"set":{"summary":"Changed"}}"""
        ];
        yield return
        [
            "path", "sample",
            Plan(PageAndSettings + Article("""seo.title: Path""")),
            """{"set":{"seo":{"title":"Edited","description":null,"noIndex":false}}}"""
        ];
        yield return
        [
            "path-then-whole", "sample",
            Plan(PageAndSettings + Article("""seo: { title: A, description: D, noIndex: false }""")
                + "  - set: { $key: one }\n    locale: en\n    fields: { seo.title: B }\n"
                + "  - set: { $key: one }\n    locale: en\n    fields: { seo: { title: E, description: F, noIndex: false } }\n"),
            """{"locale":"en","set":{"seo":{"title":"G","description":"F","noIndex":false}}}"""
        ];
        yield return
        [
            "whole-then-path", "sample",
            Plan(PageAndSettings + Article("""seo: { title: A, description: D, noIndex: false }""")
                + "  - set: { $key: one }\n    locale: en\n    fields: { seo.title: B }\n"),
            """{"locale":"en","set":{"seo":{"title":"C","description":"D","noIndex":false}}}"""
        ];
        yield return
        [
            "renamed", "renamed",
            Plan("  - create: landingPage\n    key: one\n    site: main\n    fields: { slug: one, heading: One, oldSummary: Old }\n"),
            """{"locale":"en","set":{"summary":"New"}}"""
        ];
        yield return
        [
            "computed-old-key", "computed",
            Plan("  - create: landingPage\n    key: one\n    site: main\n    fields: { slug: one, heading: One, oldSummary: Old }\n"),
            """{"locale":"en","set":{"summary":"New"}}"""
        ];
        yield return
        [
            "renamed-path", "renamed",
            Plan("  - create: landingPage\n    key: one\n    site: main\n    fields: { slug: one, heading: One, oldSeo: { title: A, description: D, noIndex: false } }\n"
                + "  - set: { $key: one }\n    locale: en\n    fields: { oldSeo.title: B }\n"),
            """{"locale":"en","set":{"seo":{"title":"C","description":"D","noIndex":false}}}"""
        ];
        yield return
        [
            "not-localized-in-another-locale", "sample",
            Plan("  - create: author\n    key: one\n    fields: { name: Story, bio: Hello }\n"
                + "  - set: { $key: one }\n    locale: nb\n    fields: { bio: Norsk, name: Guide }\n"),
            """{"set":{"name":"Opinion"}}"""
        ];
        yield return
        [
            "no-locale-with-another-create-locale", "sample",
            Plan("  - create: landingPage\n    key: one\n    site: main\n    locale: nb\n    fields: { slug: nb, heading: Nb }\n"
                + "  - set: { $key: one }\n    fields: { slug: en, heading: En, summary: Hello }\n"),
            """{"locale":"en","set":{"summary":"Changed"}}"""
        ];
        yield return
        [
            "another-sites-default-locale", "defaultLocale",
            Plan("  - create: landingPage\n    key: one\n    site: docs\n    locale: en\n    fields: { slug: en, heading: En }\n"
                + "  - set: { $key: one }\n    fields: { slug: nb, heading: Nb, summary: Hello }\n"),
            """{"locale":"nb","set":{"summary":"Changed"}}"""
        ];
        yield return
        [
            "duplicate-steps", "sample",
            Plan("  - create: landingPage\n    key: one\n    site: main\n    fields: { slug: one, heading: One, summary: First }\n"
                + "  - set: { $key: one }\n    locale: en\n    fields: { summary: Second }\n"
                + "  - set: { $key: one }\n    locale: en\n    fields: { summary: Third }\n"),
            """{"locale":"en","set":{"summary":"Edited"}}"""
        ];
    }

    [Theory]
    [MemberData(nameof(RuleCases))]
    public async Task The_writers_rule_agrees_with_applying_the_plan(string name, string model, string planText, string editJson)
    {
        await using var source = await StartAsync(model);
        await using var target = await StartAsync(model);
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, planText);
        (await cli.RunAsync("apply", plan)).Ok();
        var unchanged = await File.ReadAllTextAsync(plan, Ct);
        (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.True(unchanged == await File.ReadAllTextAsync(plan, Ct), $"{name}: an unchanged export changed the plan\n{await File.ReadAllTextAsync(plan, Ct)}");
        await ApplyToSourceAsync(source, plan, Id("one"));

        var edit = JsonNode.Parse(editJson)!.AsObject();
        await EditAsync(cli, Id("one"), (string?)edit["locale"], (JsonObject)edit["set"]!);
        (await cli.RunAsync("export", "--into", plan)).Ok();
        var edited = await File.ReadAllTextAsync(plan, Ct);
        await AssertTargetAsync(source, target, folder, plan, Id("one"));
        await ApplyToSourceAsync(source, plan, Id("one"));
        (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.True(edited == await File.ReadAllTextAsync(plan, Ct), $"{name}: a second export changed the plan\n{await File.ReadAllTextAsync(plan, Ct)}");
    }

    [Fact]
    public async Task A_non_localized_field_in_another_locales_set_step_is_written_there()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, Plan(
            "  - create: author\n    key: one\n    fields: { name: Story, bio: Hello }\n"
            + "  - set: { $key: one }\n    locale: nb\n    fields: { bio: Norsk, name: Guide }\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        var unchanged = await File.ReadAllTextAsync(plan, Ct);
        (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.Equal(unchanged, await File.ReadAllTextAsync(plan, Ct));

        await EditAsync(cli, Id("one"), null, new JsonObject { ["name"] = "Opinion" });
        (await cli.RunAsync("export", "--into", plan)).Ok();

        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var create = steps.Single(s => s["create"] is not null);
        Assert.Equal("Story", (string?)create["fields"]!["name"]);
        var set = steps.Single(s => s["set"] is not null);
        Assert.Equal("Opinion", (string?)set["fields"]!["name"]);
        await AssertTargetAsync(source, target, folder, plan, Id("one"));
        await ApplyToSourceAsync(source, plan, Id("one"));
    }

    [Fact]
    public async Task A_dotted_path_and_its_whole_field_are_never_written_side_by_side_in_one_step()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, Plan(PageAndSettings + Article(
            "seo: { title: A, description: D, noIndex: false }, \"seo.title\": B")));
        (await cli.RunAsync("apply", plan)).Ok();
        var unchanged = await File.ReadAllTextAsync(plan, Ct);
        (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.Equal(unchanged, await File.ReadAllTextAsync(plan, Ct));

        await EditAsync(cli, Id("one"), null, new JsonObject { ["seo"] = new JsonObject { ["title"] = "C", ["description"] = "D", ["noIndex"] = false } });
        (await cli.RunAsync("export", "--into", plan)).Ok();

        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var article = steps.Single(s => (string?)s["create"] == "article" && (string?)s["key"] == "one");
        var fields = article["fields"]!.AsObject();
        Assert.True(fields.ContainsKey("seo"));
        Assert.False(fields.ContainsKey("seo.title"));
        Assert.Equal("C", (string?)fields["seo"]!["title"]);
        Assert.Equal("D", (string?)fields["seo"]!["description"]);
        await AssertTargetAsync(source, target, folder, plan, Id("one"));
        await ApplyToSourceAsync(source, plan, Id("one"));
    }

    [Fact]
    public async Task A_dotted_path_writer_in_another_step_becomes_the_whole_field_when_the_site_differs()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, Plan(PageAndSettings + Article(
            "seo: { title: A, description: D, noIndex: false }")
            + "  - set: { $key: one }\n    locale: en\n    fields: { seo.title: B }\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        await EditAsync(cli, Id("one"), "en", new JsonObject { ["seo"] = new JsonObject { ["title"] = "C", ["description"] = "D", ["noIndex"] = false } });
        (await cli.RunAsync("export", "--into", plan)).Ok();

        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var create = steps.Single(s => (string?)s["create"] == "article" && (string?)s["key"] == "one");
        Assert.Equal("A", (string?)create["fields"]!["seo"]!["title"]);
        var set = steps.Single(s => s["set"] is JsonObject target && (string?)target["$key"] == "one" && (string?)s["locale"] == "en");
        Assert.True(set["fields"]!.AsObject().ContainsKey("seo"));
        Assert.False(set["fields"]!.AsObject().ContainsKey("seo.title"));
        Assert.Equal("C", (string?)set["fields"]!["seo"]!["title"]);
        await AssertTargetAsync(source, target, folder, plan, Id("one"));
        await ApplyToSourceAsync(source, plan, Id("one"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_image_whose_blob_was_cleared_gets_a_step_with_a_null_blob(bool published)
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, Plan(PageAndSettings + Article("""hero: { $asset: "@files/dot.png", alt: Dot }""")));
        (await cli.RunAsync("apply", plan)).Ok();
        var asset = AssetId(Convert.FromBase64String(Png));
        (await cli.RunAsync("op", "entries.update", "--input",
            new JsonObject { ["entry"] = asset, ["set"] = new JsonObject { ["blob"] = null } }.ToJsonString())).Ok();
        if (published)
        {
            await ConfirmedAsync(cli, "publish", asset);
        }

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var image = steps.Single(s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
        Assert.True(image["fields"]!.AsObject().ContainsKey("blob"), image.ToJsonString());
        Assert.Null(image["fields"]!["blob"]);
        Assert.DoesNotContain(steps.SelectMany(s => WalkTest(s["fields"])), n => n is JsonObject o && o.ContainsKey("$asset"));
        await AssertTargetAsync(source, target, folder, plan, asset);
        await ApplyToSourceAsync(source, plan, asset);
    }

    private sealed class HidingFields(HttpMessageHandler inner, string asset, params string[] fields) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath.EndsWith($"/entries/{asset}", StringComparison.OrdinalIgnoreCase) == true
                && response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "application/json")
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                if (JsonNode.Parse(body) is JsonObject json && json["fields"] is JsonObject jsonFields)
                {
                    foreach (var field in fields)
                    {
                        jsonFields.Remove(field);
                    }
                    response.Content = new StringContent(json.ToJsonString(), Encoding.UTF8, "application/json");
                }
            }
            return response;
        }
    }

    [Fact]
    public async Task A_withheld_blob_leaves_the_plans_value_alone_even_in_the_images_own_step()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, Plan(PageAndSettings + Article("""hero: { $asset: "@files/dot.png", alt: Dot }""")));
        (await cli.RunAsync("apply", plan)).Ok();
        var asset = AssetId(Convert.FromBase64String(Png));
        var before = await File.ReadAllTextAsync(plan, Ct);
        cli.WrapHandler = inner => new HidingFields(inner, asset, "blob");
        (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));

        // A localized field in a locale no $asset value names gives the image a step of its own; the blob stays the plan's.
        (await cli.RunAsync("op", "entries.update", "--input",
            new JsonObject { ["entry"] = asset, ["locale"] = "nb", ["set"] = new JsonObject { ["caption"] = "Norsk" } }.ToJsonString())).Ok();
        await ConfirmedAsync(cli, "publish", asset);
        var exported = (await cli.RunAsync("export", "--into", plan)).Ok();
        var image = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
        Assert.Equal("@files/dot.png", (string?)image["fields"]!["blob"]!["$blob"]);
        Assert.Contains(exported.Envelope["meta"]!["warnings"]!.AsArray().Select(w => (string)w!), w => w.Contains("blob", StringComparison.Ordinal) && w.Contains(asset, StringComparison.Ordinal));
        cli.WrapHandler = null;
        await AssertTargetAsync(source, target, folder, plan, asset);
    }

    [Fact]
    public async Task A_sha256_blob_without_a_name_stays_as_written()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var sha = Sha(Convert.FromBase64String(Png));
        var plan = await WriteAsync(folder, Plan(PageAndSettings + Article("""hero: { $asset: "@files/dot.png", alt: Dot }""")
            + $"  - set: {AssetId(Convert.FromBase64String(Png))}\n    fields: {{ blob: {{ sha256: \"{sha}\" }} }}\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        var before = await File.ReadAllTextAsync(plan, Ct);
        (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));
        var set = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().Single(s => s["set"] is not null);
        Assert.True(set["fields"]!["blob"]!.AsObject().ContainsKey("sha256"));
        Assert.False(set["fields"]!["blob"]!.AsObject().ContainsKey("name"));
        await AssertTargetAsync(source, target, folder, plan, AssetId(Convert.FromBase64String(Png)));
    }

    [Fact]
    public async Task An_entry_created_in_nb_with_a_set_step_without_a_locale_exports_where_applying_takes_it()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, Plan(
            "  - create: landingPage\n    key: one\n    site: main\n    locale: nb\n    fields: { slug: nb, heading: Nb }\n"
            + "  - set: { $key: one }\n    fields: { slug: en, heading: En, summary: Hello }\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        var unchanged = await File.ReadAllTextAsync(plan, Ct);
        (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.Equal(unchanged, await File.ReadAllTextAsync(plan, Ct));
        await ApplyToSourceAsync(source, plan, Id("one"));
        await EditAsync(cli, Id("one"), "en", new JsonObject { ["summary"] = "Changed" });
        (await cli.RunAsync("export", "--into", plan)).Ok();
        await AssertTargetAsync(source, target, folder, plan, Id("one"));
        await ApplyToSourceAsync(source, plan, Id("one"));
    }

    [Fact]
    public async Task A_set_step_with_only_visibility_gets_no_fields()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = await WriteAsync(folder, Plan(
            "  - create: author\n    key: one\n    fields: { name: One, bio: Hei }\n"
            + "  - set: { $key: one }\n    visibility: [members]\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        var before = await File.ReadAllTextAsync(plan, Ct);
        (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));
        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var set = steps.Single(s => s["set"] is not null);
        Assert.False(set.ContainsKey("fields"), set.ToJsonString());
        var create = steps.Single(s => s["create"] is not null);
        Assert.False(create.ContainsKey("visibility"), create.ToJsonString());
        Assert.Equal("[\"members\"]", set["visibility"]!.ToJsonString());
        (await cli.RunAsync("apply", plan)).Ok();
        Assert.Equal("[\"members\"]", (await cli.RunAsync("get", Id("one"), "--full")).Ok().Data!["sys"]!["visibility"]!.ToJsonString());
    }

    private static IEnumerable<JsonNode> WalkTest(JsonNode? node)
    {
        var pending = new Stack<JsonNode?>([node]);
        while (pending.TryPop(out var current))
        {
            if (current is JsonObject obj)
            {
                yield return obj;
                foreach (var (_, child) in obj)
                {
                    pending.Push(child);
                }
            }
            else if (current is JsonArray array)
            {
                foreach (var child in array)
                {
                    pending.Push(child);
                }
            }
        }
    }
}
