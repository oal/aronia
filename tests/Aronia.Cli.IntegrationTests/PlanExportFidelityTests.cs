using System.Text;
using System.Text.Json.Nodes;
using Aronia.Testing;
using Example.Model;

namespace Aronia.Cli.IntegrationTests;

/// <summary>
/// <c>aronia export</c> says all of what an entry is (docs/spec/08-agents.md#plans): its own visibility, its place among its
/// siblings, its empty values, and, into a plan, the plan's <c>after</c> and <c>before</c> and the names it doesn't know.
/// </summary>
public sealed class PlanExportFidelityTests
{
    private const string Namespace = "7a1f4c2d-9b3e-4f8a-b6d5-0c1e2f3a4b5c";
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Id(string key) => Aronia.Plans.DeterministicId.Create(Guid.Parse(Namespace), key).ToString();

    private static string Plan(string steps, bool publish = true) =>
        $"version: 1\nnamespace: {Namespace}\nchangeset: {{ title: Fidelity }}\nsteps:\n{steps}publish: {(publish ? "true" : "false")}\n";

    private static string Page(string key, string rest = "", string parent = "front") =>
        $"  - create: landingPage\n    key: {key}\n    site: main\n{(key == parent ? "" : $"    parent: {{ $key: {parent} }}\n")}{rest}    fields: {{ slug: {key}, heading: {key} }}\n";

    private static readonly string Journal =
        "  - create: newsPage\n    key: news\n    site: main\n    parent: { $key: front }\n    fields: { slug: news, heading: News }\n"
        + "  - create: siteSettings\n    key: settings\n    site: main\n    fields: { newsPage: { $key: news } }\n";

    /// <summary>Runs a command, confirming it where it asks.</summary>
    private static async Task ConfirmedAsync(CliSession cli, params string[] args)
    {
        var first = await cli.RunAsync(args);
        if (first.Exit != 0)
        {
            (await cli.RunAsync([.. args, "--confirm", (string)first.Problem["details"]!["confirmToken"]!])).Ok();
        }
    }

    /// <summary>Changes a field and publishes it.</summary>
    private static async Task EditAsync(CliSession cli, string id, string field)
    {
        (await cli.RunAsync("set", id, field, "--shared")).Ok();
        await ConfirmedAsync(cli, "publish", id);
    }

    private static async Task<(CliSession Cli, string Folder)> SessionAsync(AroniaTestHost host)
    {
        var cli = new CliSession(host);
        await cli.LoginAsync();
        var folder = Directory.CreateDirectory(Path.Combine(cli.Home, "plan")).FullName;
        Directory.CreateDirectory(Path.Combine(folder, "files"));
        await File.WriteAllBytesAsync(Path.Combine(folder, "files", "dot.png"), Convert.FromBase64String(Png), Ct);
        return (cli, folder);
    }

    private static async Task<string> WriteAsync(string folder, string name, string text)
    {
        var path = Path.Combine(folder, name);
        await File.WriteAllTextAsync(path, text, Ct);
        return path;
    }

    /// <summary>Applies the plan and publishes what it left open.</summary>
    private static async Task ApplyAndPublishAsync(CliSession cli, string plan)
    {
        var applied = (await cli.RunAsync("apply", plan)).Ok();
        if ((bool?)applied.Data!["published"] == true || (string?)applied.Data["changeset"] is not { } changeset)
        {
            return;
        }
        var unconfirmed = await cli.RunAsync("cs", "publish", changeset);
        if (unconfirmed.Exit != 0)
        {
            (await cli.RunAsync("cs", "publish", changeset, "--confirm", (string)unconfirmed.Problem["details"]!["confirmToken"]!)).Ok();
        }
    }

    private static async Task NothingChangesAsync(CliSession cli, string plan)
    {
        var applied = (await cli.RunAsync("apply", plan)).Ok();
        Assert.All(applied.Data!["steps"]!.AsArray(), s => Assert.True((string?)s!["outcome"] == "unchanged", applied.Out));
        Assert.Null((string?)applied.Data["changeset"]);
    }

    private static async Task<JsonNode> GetAsync(CliSession cli, string id) => (await cli.RunAsync("get", id, "--full")).Ok().Data!;

    private static string Visibility(JsonNode entry) => entry["sys"]!["visibility"]!.ToJsonString();

    private static async Task<List<string>> ChildrenAsync(AroniaTestHost host, string parent)
    {
        var tree = JsonNode.Parse(await host.Authoring.GetStringAsync($"sites/main/tree?root={parent}&depth=1&limit=200", Ct))!;
        return [.. tree["items"]!.AsArray().Where(i => (int)i!["depth"]! == 1).Select(i => (string)i!["id"]!)];
    }

    /// <summary>Posts a write, confirming it with its dry run's token where it asks.</summary>
    private static async Task PostAsync(AroniaTestHost host, string path, JsonObject body)
    {
        HttpContent Body() => new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var dry = await host.Authoring.PostAsync(path + "?dryRun=true", Body(), Ct);
        Assert.True(dry.IsSuccessStatusCode, await dry.Content.ReadAsStringAsync(Ct));
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = Body() };
        if (dry.Headers.TryGetValues("Aronia-Confirm-Token", out var token))
        {
            request.Headers.Add("Aronia-Confirm-Token", token);
        }
        using var response = await host.Authoring.SendAsync(request, Ct);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    private static string Seed() => Plan(
        "  - create: author\n    key: kari\n    visibility: [signedIn]\n    fields: { name: Kari }\n"
        + "  - create: image\n    key: pic\n    visibility: [members]\n    fields: { blob: { $blob: \"@files/dot.png\" }, alt: A dot }\n"
        + Page("front")
        + Page("aaa", "    visibility: [members]\n")
        + Page("bbb")
        + "  - set: { $key: front }\n    locale: nb\n    fields: { slug: forside, heading: Forside }\n"
        + "  - set: { $key: bbb }\n    locale: nb\n    fields: { slug: bbb-nb, heading: Be }\n");

    [Fact]
    public async Task An_export_recreates_visibility_order_and_drafts_and_changes_nothing_where_it_came_from()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (from, folder) = await SessionAsync(source);
        using var fromSession = from;
        (await from.RunAsync("apply", await WriteAsync(folder, "seed.yaml", Seed()))).Ok();
        // A page never published, placed between two that are, a drafted change to a published one, and a visibility change
        // only a changeset has.
        var drafted = (await from.RunAsync("create", "landingPage", "slug=ccc", "heading=Drafted", "--site", "main", "--parent", Id("front"), "--shared")).Ok().Data!;
        var draftedId = (string)(drafted["entry"]?["id"] ?? drafted["id"])!;
        await PostAsync(source, $"entries/{draftedId}/move", new JsonObject { ["after"] = Id("aaa") });
        (await from.RunAsync("set", Id("bbb"), "summary=Drafted only", "--shared")).Ok();
        var other = (await from.RunAsync("op", "changesets.create", "title=Elsewhere")).Ok().Data!;
        await PostAsync(source, $"entries/{Id("bbb")}/visibility", new JsonObject { ["visibility"] = new JsonArray("signedIn"), ["changeset"] = (string)(other["changeset"] ?? other["id"])! });
        var order = new[] { Id("aaa"), draftedId, Id("bbb") };
        Assert.Equal(order, await ChildrenAsync(source, Id("front")));

        var output = Path.Combine(from.Home, "export");
        (await from.RunAsync("export", "-o", output)).Ok();
        var plan = Path.Combine(output, "plan.yaml");
        var yaml = await File.ReadAllTextAsync(plan, Ct);
        Assert.Equal(3, yaml.Split("visibility:").Length - 1);

        var (to, _) = await SessionAsync(target);
        using var toSession = to;
        await ApplyAndPublishAsync(to, plan);
        foreach (var id in new[] { Id("kari"), Id("pic"), Id("front"), Id("aaa"), Id("bbb"), draftedId })
        {
            var original = await GetAsync(from, id);
            var copy = await GetAsync(to, id);
            Assert.Equal(original["fields"]!.ToJsonString(), copy["fields"]!.ToJsonString());
            Assert.Equal(Visibility(original), Visibility(copy));
        }
        Assert.Equal("Be", (string?)(await to.RunAsync("get", Id("bbb"), "--locale", "nb")).Ok().Data!["fields"]!["heading"]);
        Assert.Equal(order, await ChildrenAsync(target, Id("front")));

        // Back where it came from, only what has a shared draft is proposed (a changeset doesn't see shared drafts), and
        // nothing the host holds changes.
        var ids = new[] { Id("kari"), Id("pic"), Id("front"), Id("aaa"), Id("bbb"), draftedId };
        var held = new List<string>();
        foreach (var id in ids)
        {
            held.Add((await GetAsync(from, id)).ToJsonString());
        }
        var back = (await from.RunAsync("apply", plan)).Ok();
        Assert.Equal(new[] { draftedId, Id("bbb") }.Order(StringComparer.Ordinal), back.Data!["steps"]!.AsArray()
            .Where(s => (string?)s!["outcome"] != "unchanged").Select(s => (string)s!["entry"]!).Order(StringComparer.Ordinal));
        for (var i = 0; i < ids.Length; i++)
        {
            Assert.Equal(held[i], (await GetAsync(from, ids[i])).ToJsonString());
        }
        Assert.Equal(order, await ChildrenAsync(source, Id("front")));
    }

    [Fact]
    public async Task An_export_into_a_plan_says_the_visibility_the_entry_has_now()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Seed());
        (await cli.RunAsync("apply", plan)).Ok();
        (await cli.RunAsync("export", "--into", plan)).Ok();
        var yaml = await File.ReadAllTextAsync(plan, Ct);
        Assert.Equal(3, yaml.Split("visibility:").Length - 1);
        await NothingChangesAsync(cli, plan);

        // Changed elsewhere: one narrowed, one made public again, one that the plan said nothing of.
        await PostAsync(source, $"entries/{Id("bbb")}/visibility", new JsonObject { ["visibility"] = new JsonArray("signedIn") });
        await PostAsync(source, $"entries/{Id("aaa")}/visibility", new JsonObject { ["visibility"] = new JsonArray("public") });
        (await cli.RunAsync("export", "--into", plan)).Ok();
        yaml = await File.ReadAllTextAsync(plan, Ct);
        Assert.Contains("visibility: [public]", yaml, StringComparison.Ordinal);
        await NothingChangesAsync(cli, plan);

        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        (await to.RunAsync("apply", plan)).Ok();
        foreach (var key in new[] { "kari", "pic", "front", "aaa", "bbb" })
        {
            Assert.Equal(Visibility(await GetAsync(cli, Id(key))), Visibility(await GetAsync(to, Id(key))));
        }
    }

    [Fact]
    public async Task An_asset_the_plan_names_with_its_file_keeps_its_visibility_in_a_step_of_its_own()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + "  - create: article\n    key: art\n    site: main\n    fields: { slug: art, heading: Art, publishedOn: 2026-01-02, hero: { $asset: \"@files/dot.png\", alt: A dot } }\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        var asset = (string)(await GetAsync(cli, Id("art")))["fields"]!["hero"]!["id"]!;
        await PostAsync(source, $"entries/{asset}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") });

        (await cli.RunAsync("export", "--into", plan)).Ok();
        var yaml = await File.ReadAllTextAsync(plan, Ct);
        Assert.Contains("$asset", yaml, StringComparison.Ordinal);
        Assert.Contains("visibility: [members]", yaml, StringComparison.Ordinal);
        await NothingChangesAsync(cli, plan);
        (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.Equal(yaml, await File.ReadAllTextAsync(plan, Ct));

        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        File.Copy(plan, Path.Combine(toFolder, "plan.yaml"));
        (await to.RunAsync("apply", Path.Combine(toFolder, "plan.yaml"))).Ok();
        Assert.Equal("[\"members\"]", Visibility(await GetAsync(to, asset)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_asset_the_plan_names_with_its_file_gets_its_visibility_when_it_is_the_one_exported(bool said)
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var steps = "  - create: article\n    key: art\n    site: main\n    fields: { slug: art, heading: Art, publishedOn: 2026-01-02, hero: { $asset: \"@files/dot.png\", alt: A dot } }\n";
        var plan = await WriteAsync(folder, "plan.yaml", Plan(Page("front") + Journal + steps));
        (await cli.RunAsync("apply", plan)).Ok();
        var asset = (string)(await GetAsync(cli, Id("art")))["fields"]!["hero"]!["id"]!;
        var written = Plan(Page("front") + Journal + steps + (said ? $"  - set: {asset}\n    visibility: [public]\n" : ""));
        await PostAsync(host, $"entries/{asset}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") });

        foreach (var selection in new string[][] { [asset], ["--type", "image"] })
        {
            await File.WriteAllTextAsync(plan, written, Ct);
            (await cli.RunAsync(["export", .. selection, "--into", plan])).Ok();
            var yaml = await File.ReadAllTextAsync(plan, Ct);
            Assert.Contains("visibility: [members]", yaml, StringComparison.Ordinal);
            Assert.DoesNotContain("[public]", yaml, StringComparison.Ordinal);
            await NothingChangesAsync(cli, plan);
        }

        // An article that no longer has the image takes the step about it along.
        await PostAsync(host, $"entries/{asset}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") });
        (await cli.RunAsync("op", "entries.update", "--input", $"{{\"entry\":\"{Id("art")}\",\"unset\":[\"hero\"]}}")).Ok();
        (await cli.RunAsync("export", Id("art"), asset, "--into", plan)).Ok();
        Assert.DoesNotContain(asset, await File.ReadAllTextAsync(plan, Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_deleted_asset_an_entry_still_refers_to_keeps_what_the_plan_says_of_it()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + "  - create: article\n    key: art\n    site: main\n    fields: { slug: art, heading: Art, publishedOn: 2026-01-02, hero: { $asset: \"@files/dot.png\", alt: A dot } }\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        var asset = (string)(await GetAsync(cli, Id("art")))["fields"]!["hero"]!["id"]!;
        await PostAsync(host, $"entries/{asset}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") });
        (await cli.RunAsync("export", "--into", plan)).Ok();
        await ConfirmedAsync(cli, "delete", asset);

        var export = (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Contains($"no asset {asset}", export.Out + export.Error, StringComparison.Ordinal);
        var yaml = await File.ReadAllTextAsync(plan, Ct);
        Assert.Contains("$asset", yaml, StringComparison.Ordinal);
        Assert.Contains("visibility: [members]", yaml, StringComparison.Ordinal);
    }

    [Theory]
    // A create step of its own for the asset the article's $asset makes: with a set step, with its own visibility, and with an outdated one.
    [InlineData("", "  - set: ASSET\n    visibility: [members]\n", false)]
    [InlineData("    visibility: [members]\n", "", false)]
    [InlineData("    visibility: [public]\n", "", false)]
    [InlineData("", "", false)]
    [InlineData("    visibility: [members]\n", "", true)]
    [InlineData("", "  - set: ASSET\n    visibility: [members]\n", true)]
    public async Task An_asset_with_a_create_step_and_a_file_value_stays_as_restricted_as_it_is(string created, string set, bool deleted)
    {
        await using var host = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var article = "  - create: article\n    key: art\n    site: main\n    fields: { slug: art, heading: Art, publishedOn: 2026-01-02, hero: { $asset: \"@files/dot.png\", alt: A dot } }\n";
        var plan = await WriteAsync(folder, "plan.yaml", Plan(Page("front") + Journal + article));
        (await cli.RunAsync("apply", plan)).Ok();
        var asset = (string)(await GetAsync(cli, Id("art")))["fields"]!["hero"]!["id"]!;
        await PostAsync(host, $"entries/{asset}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") });
        await File.WriteAllTextAsync(plan, Plan(
            $"  - create: image\n    id: {asset}\n{created}    fields: {{ blob: {{ $blob: \"@files/dot.png\" }}, alt: A dot }}\n" + Page("front") + Journal + article + set.Replace("ASSET", asset, StringComparison.Ordinal)), Ct);
        if (deleted)
        {
            await ConfirmedAsync(cli, "delete", asset);
        }

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        File.Copy(plan, Path.Combine(toFolder, "plan.yaml"));
        (await to.RunAsync("apply", Path.Combine(toFolder, "plan.yaml"))).Ok();
        Assert.Equal("[\"members\"]", Visibility(await GetAsync(to, asset)));
        var yaml = await File.ReadAllTextAsync(plan, Ct);
        (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.Equal(yaml, await File.ReadAllTextAsync(plan, Ct));
    }

    [Theory]
    [InlineData("    visibility: [members]\n    fields: { alt: Other }\n")]
    [InlineData("    locale: en\n    visibility: [members]\n")]
    [InlineData("    visibility: [members]\n")]
    public async Task A_step_about_an_asset_goes_with_a_warning_when_nothing_makes_or_names_it(string rest)
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        string Article(string key, string hero) =>
            $"  - create: article\n    key: {key}\n    site: main\n    fields: {{ slug: {key}, heading: Art, publishedOn: 2026-01-02{hero} }}\n";
        const string file = ", hero: { $asset: \"@files/dot.png\", alt: A dot }";
        var plan = await WriteAsync(folder, "plan.yaml", Plan(Page("front") + Journal + Article("art", file) + Article("two", "")));
        (await cli.RunAsync("apply", plan)).Ok();
        var asset = (string)(await GetAsync(cli, Id("art")))["fields"]!["hero"]!["id"]!;
        await PostAsync(host, $"entries/{asset}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") });
        (await cli.RunAsync("op", "entries.update", "--input", $"{{\"entry\":\"{Id("art")}\",\"unset\":[\"hero\"]}}")).Ok();
        string About(string two) => Plan(Page("front") + Journal + Article("art", file) + Article("two", two) + $"  - set: {asset}\n{rest}");

        await File.WriteAllTextAsync(plan, About(""), Ct);
        var export = (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.Contains($"names the asset {asset}", export.Out, StringComparison.Ordinal);
        Assert.DoesNotContain(asset, await File.ReadAllTextAsync(plan, Ct), StringComparison.Ordinal);

        // An article that isn't exported names it by its id: the step stays.
        await File.WriteAllTextAsync(plan, About($", hero: {asset}"), Ct);
        (await cli.RunAsync("export", Id("art"), "--into", plan)).Ok();
        Assert.Contains("visibility: [members]", await File.ReadAllTextAsync(plan, Ct), StringComparison.Ordinal);
    }

    /// <summary>The sample model whose image type refers to another image: its poster.</summary>
    private sealed class PosterModel : IContentModel
    {
        private const string Hash = "sha256:imagewithaposter000000000000";

        public static ContentModel Model { get; } = Make();

        private static ContentModel Make()
        {
            var manifest = JsonNode.Parse(ExampleModel.ManifestJson)!.AsObject();
            var fields = manifest["types"]!.AsArray().Single(t => (string)t!["key"]! == "image")!["fields"]!.AsArray();
            fields.Add(new JsonObject
            {
                ["key"] = "poster", ["kind"] = "asset", ["format"] = null, ["required"] = false, ["nullable"] = true, ["localized"] = false,
                ["default"] = null, ["constraints"] = new JsonObject(), ["builtIn"] = false, ["targets"] = new JsonArray("image"),
            });
            manifest["hash"] = Hash;
            return new ContentModel(manifest.ToJsonString(), Hash, ExampleModel.Model.Types, ExampleModel.Model.Sites);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_asset_a_step_about_another_asset_makes_keeps_its_visibility(bool said)
    {
        await using var host = await SampleHost.StartAsync<PosterModel>();
        await using var target = await SampleHost.StartAsync<PosterModel>();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        byte[] two = [.. Convert.FromBase64String(Png), 0];
        await File.WriteAllBytesAsync(Path.Combine(folder, "files", "two.png"), two, Ct);
        var (first, second) = (AssetId(Convert.FromBase64String(Png)), AssetId(two));
        var steps = Page("front") + Journal
            + "  - create: article\n    key: art\n    site: main\n    fields: { slug: art, heading: Art, publishedOn: 2026-01-02, hero: { $asset: \"@files/dot.png\", alt: A dot } }\n"
            + $"  - set: {first}\n    fields: {{ poster: {{ $asset: \"@files/two.png\", alt: Two }} }}\n";
        var plan = await WriteAsync(folder, "plan.yaml", Plan(steps));
        await ApplyAndPublishAsync(cli, plan);
        await PostAsync(host, $"entries/{second}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") });
        await File.WriteAllTextAsync(plan, Plan(steps + (said ? $"  - set: {second}\n    visibility: [members]\n" : "")), Ct);

        var export = (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.DoesNotContain("any more", export.Out, StringComparison.Ordinal);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await File.WriteAllBytesAsync(Path.Combine(toFolder, "files", "two.png"), two, Ct);
        File.Copy(plan, Path.Combine(toFolder, "plan.yaml"));
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal("[\"members\"]", Visibility(await GetAsync(to, second)));
    }

    private static string Sha(byte[] file) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(file));

    private static string AssetId(byte[] file) => Id("asset:" + Sha(file));

    [Theory]
    [InlineData("\"{0}\"", false)]
    [InlineData("{{ sha256: \"{0}\" }}", false)]
    [InlineData("\"{0}\"", true)]
    [InlineData("{{ sha256: \"{0}\" }}", true)]
    public async Task An_asset_a_step_makes_by_its_files_hash_keeps_its_visibility(string value, bool upper)
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var file = Convert.FromBase64String(Png);
        var (sha, asset) = (upper ? Sha(file).ToUpperInvariant() : Sha(file), AssetId(file));
        string Article(string key, string of) =>
            $"  - create: article\n    key: {key}\n    site: main\n    fields: {{ slug: {key}, heading: Art, publishedOn: 2026-01-02, hero: {{ $asset: {of}, alt: A dot }} }}\n";
        var before = Plan(Page("front") + Journal + Article("art", "\"@files/dot.png\"") + Article("two", string.Format(System.Globalization.CultureInfo.InvariantCulture, value, sha)));
        var plan = await WriteAsync(folder, "plan.yaml", before);
        (await cli.RunAsync("apply", plan)).Ok();
        await PostAsync(host, $"entries/{asset}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") });
        (await cli.RunAsync("op", "entries.update", "--input", $"{{\"entry\":\"{Id("art")}\",\"unset\":[\"hero\"]}}")).Ok();

        var export = (await cli.RunAsync("export", Id("art"), asset, "--into", plan)).Ok();

        Assert.DoesNotContain("any more", export.Out, StringComparison.Ordinal);
        Assert.Contains("visibility: [members]", await File.ReadAllTextAsync(plan, Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_a_restricted_assets_file_comes_from_the_Authoring_API()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: image\n    key: open\n    fields: { blob: { $blob: \"@files/dot.png\" }, alt: Open }\n"
            + "  - create: image\n    key: closed\n    visibility: [members]\n    fields: { blob: { $blob: \"@files/dot.png\" }, alt: Closed }\n"));
        await ApplyAndPublishAsync(cli, plan);
        cli.Requests.Clear();

        (await cli.RunAsync("export", "--type", "image", "-o", Path.Combine(folder, "out", "plan.yaml"))).Ok();

        var requests = cli.Requests.ToList();
        Assert.True(requests.Count(r => r.Contains($"/api/query/v1/assets/{Id("open")}/", StringComparison.Ordinal)) == 1, string.Join('\n', requests));
        Assert.True(requests.Count(r => r.Contains("/uploads/", StringComparison.Ordinal)) == 1, string.Join('\n', requests));
        Assert.DoesNotContain(requests, r => r.Contains($"/assets/{Id("closed")}/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_export_into_a_plan_keeps_after_and_before_while_they_are_true()
    {
        await using var source = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front")
            + Page("aaa", "    before: { $key: ccc }\n")
            + Page("bbb", "    after: { $key: front }\n").Replace("    after: { $key: front }\n", "    after: { $key: aaa }\n", StringComparison.Ordinal)
            + Page("ccc", "    after: { $key: bbb }\n")));
        (await cli.RunAsync("apply", plan)).Ok();
        var made = await ChildrenAsync(source, Id("front"));
        await EditAsync(cli, Id("aaa"), "summary=Changed");
        await EditAsync(cli, Id("bbb"), "summary=Changed");
        await EditAsync(cli, Id("ccc"), "summary=Changed");
        (await cli.RunAsync("export", "--into", plan)).Ok();
        await KeptAsync(source, cli, plan, made);

        // ccc goes first: what the plan said of aaa and ccc is no longer so.
        await ConfirmedAsync(cli, "op", "entries.move", $"entry={Id("ccc")}", $"before={Id("aaa")}");
        (await cli.RunAsync("export", "--into", plan)).Ok();
        var yaml = await File.ReadAllTextAsync(plan, Ct);
        Assert.Contains("after: { $key: aaa }", yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("before: { $key: ccc }", yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("after: { $key: bbb }", yaml, StringComparison.Ordinal);
        await KeptAsync(source, cli, plan, await ChildrenAsync(source, Id("front")));
    }

    /// <summary>The plan changes nothing where it came from, and makes the same order in an empty database.</summary>
    private static async Task KeptAsync(AroniaTestHost source, CliSession cli, string plan, List<string> order)
    {
        await NothingChangesAsync(cli, plan);
        Assert.Equal(order, await ChildrenAsync(source, Id("front")));
        await using var target = await SampleHost.StartAsync();
        var (to, _) = await SessionAsync(target);
        using var session = to;
        await ApplyAndPublishAsync(to, plan);
        Assert.Equal(order, await ChildrenAsync(target, Id("front")));
    }

    [Fact]
    public async Task An_export_into_a_plan_keeps_the_names_it_does_not_know_or_says_which_it_lost()
    {
        await using var source = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var clean = Plan(
            "  - create: author\n    key: kari\n    fields: { name: Kari }\n"
            + Page("front") + Journal
            + Page("aaa")
            + "  - set: { $key: front }\n    locale: nb\n    fields: { slug: forside, heading: Forside }\n"
            + "  - set: { $key: aaa }\n    locale: nb\n    fields: { slug: a-nb, heading: A }\n");
        var file = await WriteAsync(folder, "plan.yaml", clean);
        (await cli.RunAsync("apply", file)).Ok();
        await EditAsync(cli, Id("aaa"), "summary=Changed");

        // Kept: in a step, in a parent, in a field's reference and in the set step that stays. Lost: in set steps that go.
        await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: author\n    key: kari\n    fields: { name: Kari }\n"
            + Page("front")
            + "  - create: newsPage\n    key: news\n    site: main\n    parent: { $key: front }\n    fields: { slug: news, heading: News }\n"
            + "  - create: siteSettings\n    key: settings\n    site: main\n    fields: { newsPage: { $key: news, extra: 5 } }\n"
            + "  - create: landingPage\n    key: aaa\n    colour: red\n    site: main\n    parent: { $key: front, near: x }\n    fields: { slug: aaa, heading: aaa }\n"
            + "  - set: { $key: aaa }\n    fields: { heading: aaa }\n    folded: 1\n"
            + "  - set: { $key: front }\n    locale: nb\n    fields: { slug: forside, heading: Forside }\n"
            + "  - set: { $key: aaa, deep: 2 }\n    locale: nb\n    fields: { slug: a-nb, heading: A }\n    stays: 3\n"
            + "  - set: { $key: aaa }\n    locale: nb\n    fields: { heading: A }\n    second: 4\n"));
        var exported = (await cli.RunAsync("export", "--into", file)).Ok();
        var yaml = await File.ReadAllTextAsync(file, Ct);
        foreach (var kept in new[] { "colour: red", "near: x", "deep: 2", "stays: 3", "extra: 5" })
        {
            Assert.Contains(kept, yaml, StringComparison.Ordinal);
        }
        var warning = Assert.Single(exported.Envelope["meta"]!["warnings"]!.AsArray().Select(w => (string)w!), w => w.Contains("this CLI doesn't know", StringComparison.Ordinal));
        Assert.Contains("/steps/5/folded", warning, StringComparison.Ordinal);
        Assert.Contains("/steps/8/second", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("colour", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("near", warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_samples_seed_exported_into_itself_changes_nothing()
    {
        await using var source = await SampleHost.StartAsync();
        using var cli = new CliSession(source, Repo.PathOf("samples"));
        await cli.LoginAsync();
        (await cli.RunAsync("seed")).Ok();
        var folder = Directory.CreateDirectory(Path.Combine(cli.Home, "seed")).FullName;
        foreach (var file in Directory.EnumerateFiles(Repo.PathOf("samples", "seed"), "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(folder, Path.GetRelativePath(Repo.PathOf("samples", "seed"), file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
        var plan = Path.Combine(folder, "plan.yaml");
        (await cli.RunAsync("export", "--into", plan)).Ok();
        await NothingChangesAsync(cli, plan);
    }
}
