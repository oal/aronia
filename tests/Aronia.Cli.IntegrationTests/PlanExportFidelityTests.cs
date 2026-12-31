using System.Text;
using System.Text.Json.Nodes;
using Aronia.Cli.Plans;
using Aronia.Testing;
using Example.Model;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.Cli.IntegrationTests;

/// <summary>
/// <c>aronia export</c> says all of what an entry is (docs/spec/08-agents.md#plans): its own visibility, its place among its
/// siblings, its empty values, and, into a plan, the plan's <c>after</c> and <c>before</c> and the names it doesn't know.
/// </summary>
public sealed class PlanExportFidelityTests
{
    private const string Namespace = "7a1f4c2d-9b3e-4f8a-b6d5-0c1e2f3a4b5c";
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";
    private const string Png2 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC";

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

    private static async Task<JsonObject> ReadPlanAsync(string path) =>
        Yaml.Parse(await File.ReadAllTextAsync(path, Ct), path)!.AsObject();

    private static async Task MoveAsync(CliSession cli, string entry, string? parent = null, string? after = null, string? before = null)
    {
        var args = new List<string> { "op", "entries.move", $"entry={entry}" };
        if (parent is not null)
        {
            args.Add($"parent={parent}");
        }
        if (after is not null)
        {
            args.Add($"after={after}");
        }
        if (before is not null)
        {
            args.Add($"before={before}");
        }
        await ConfirmedAsync(cli, [.. args]);
    }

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

    /// <summary>A host from before <c>entries.getMany</c>, as its catalog shows it.</summary>
    private sealed class OlderHost(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (request.RequestUri!.AbsolutePath.EndsWith("/operations", StringComparison.Ordinal))
            {
                var text = await response.Content.ReadAsStringAsync(cancellationToken);
                response.Content = new StringContent(text.Replace("entries.getMany", "entries.unknown", StringComparison.Ordinal), Encoding.UTF8, "application/json");
            }
            return response;
        }
    }

    private static async Task<Dictionary<string, string>> FilesAsync(string folder)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
        {
            files[Path.GetRelativePath(folder, file)] = Convert.ToHexString(await File.ReadAllBytesAsync(file, Ct));
        }
        return files;
    }

    private const string Site = "", Backdated = "--published-at", FollowedRefs = "refs";

    [Theory]
    [InlineData(Site)]
    [InlineData(Backdated)]
    [InlineData(FollowedRefs)]
    public async Task Reading_many_entries_at_once_exports_what_reading_them_one_by_one_does(string kind)
    {
        await using var host = await SampleHost.StartAsync();
        var (many, _) = await SessionAsync(host);
        using var manySession = many;
        await ApplyAndPublishAsync(many, Repo.PathOf("samples", "seed", "plan.yaml"));
        static string Id(string key) => Aronia.Plans.DeterministicId.Create(Guid.Parse("3d7c1f0e-5b2a-4c8d-9e6f-a1b2c3d4e5f6"), key).ToString();
        // Written in nb alone, never published; and a drafted change over what is published.
        (await many.RunAsync("create", "article", "slug=norsk", "heading=Norsk", "publishedOn=2026-01-02", $"author={Id("ingrid")}", "--site", "main", "--locale", "nb", "--shared")).Ok();
        (await many.RunAsync("set", Id("workshop"), "summary=Drafted only", "--shared")).Ok();
        using var one = new CliSession(host) { WrapHandler = inner => new OlderHost(inner) };
        await one.LoginAsync();
        string[] args = kind switch
        {
            Backdated => ["export", Backdated],
            // An id and a path of the same page, what they refer to, and their parents.
            FollowedRefs => ["export", Id("workshop"), (string)(await GetAsync(many, Id("workshop")))["sys"]!["url"]!, Id("autumn-layering"), "--with-refs"],
            _ => ["export"],
        };
        many.Requests.Clear();
        one.Requests.Clear();

        (await many.RunAsync([.. args, "-o", Path.Combine(many.Home, "out")])).Ok();
        (await one.RunAsync([.. args, "-o", Path.Combine(one.Home, "out")])).Ok();

        var expected = await FilesAsync(Path.Combine(one.Home, "out"));
        Assert.True(expected.Count > 1);
        Assert.Equal(expected, await FilesAsync(Path.Combine(many.Home, "out")));
        static bool Reads(string request) => request.StartsWith("GET /api/authoring/v1/entries/", StringComparison.Ordinal);
        Assert.Equal(kind == FollowedRefs ? 1 : 0, many.Requests.Count(Reads));
        Assert.Contains(many.Requests, r => r.EndsWith("entries/get-many", StringComparison.Ordinal));
        Assert.True(one.Requests.Count(Reads) > 1);
        Assert.DoesNotContain(one.Requests, r => r.EndsWith("entries/get-many", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_entry_that_is_not_there_is_said_as_entries_get_says_it()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        await ApplyAndPublishAsync(cli, await WriteAsync(folder, "seed.yaml", Seed()));
        var missing = Guid.NewGuid().ToString();
        var export = await cli.RunAsync("export", Id("front"), missing, "-o", Path.Combine(cli.Home, "out"));
        var get = await cli.RunAsync("get", missing);
        Assert.Equal((get.Exit, (string?)get.Problem["detail"], (string?)get.Problem["reason"]), (export.Exit, (string?)export.Problem["detail"], (string?)export.Problem["reason"]));
        Assert.Equal("entry", (string?)export.Problem["reason"]);
    }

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

        // An article that no longer has the image: the image is exported as its own entry, with its visibility.
        await PostAsync(host, $"entries/{asset}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") });
        (await cli.RunAsync("op", "entries.update", "--input", $"{{\"entry\":\"{Id("art")}\",\"unset\":[\"hero\"]}}")).Ok();
        (await cli.RunAsync("export", Id("art"), asset, "--into", plan)).Ok();
        var after = await ReadPlanAsync(plan);
        Assert.Contains(after["steps"]!.AsArray().OfType<JsonObject>(), s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
        Assert.Contains("visibility: [members]", await File.ReadAllTextAsync(plan, Ct), StringComparison.Ordinal);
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
    public async Task A_step_about_an_asset_names_it_so_it_keeps_making_it(string rest)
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
        var export = (await cli.RunAsync("export", Id("art"), "--into", plan)).Ok();
        Assert.DoesNotContain($"names the asset {asset}", export.Out, StringComparison.Ordinal);
        Assert.Contains((await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>(), s => (string?)s["create"] == "image" && (string?)s["id"] == asset);

        // An article that isn't exported names it by its id: both the step and the image stay.
        await File.WriteAllTextAsync(plan, About($", hero: {asset}"), Ct);
        (await cli.RunAsync("export", Id("art"), "--into", plan)).Ok();
        Assert.Contains("visibility: [members]", await File.ReadAllTextAsync(plan, Ct), StringComparison.Ordinal);
        Assert.Contains((await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>(), s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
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
        foreach (var kept in new[] { "colour: red", "near: x", "folded: 1", "deep: 2", "stays: 3", "second: 4", "extra: 5" })
        {
            Assert.Contains(kept, yaml, StringComparison.Ordinal);
        }
        Assert.DoesNotContain(exported.Envelope["meta"]?["warnings"]?.AsArray().Select(w => (string)w!) ?? [], w => w.Contains("this CLI doesn't know", StringComparison.Ordinal));
    }

    private static string Article(string key, string hero) =>
        $"  - create: article\n    key: {key}\n    site: main\n    fields: {{ slug: {key}, heading: {key}, publishedOn: 2026-01-02, hero: {hero} }}\n";

    /// <summary>The sample model whose article holds a list of images, a second asset field and a banner with an image.</summary>
    private sealed class GalleryModel : IContentModel
    {
        public static ContentModel Model { get; } = Make("sha256:gallerywithassets00000000000", withExtraList: true);

        // The same without the quote's JSON list field, so Markdown can express a quote component holding an image.
        public static ContentModel WithoutExtraList { get; } = Make("sha256:gallerywithoutlists0000000000", withExtraList: false);

        private static ContentModel Make(string hash, bool withExtraList)
        {
            var manifest = JsonNode.Parse(ExampleModel.ManifestJson)!.AsObject();
            var types = manifest["types"]!.AsArray();
            var article = types.Single(t => (string)t!["key"]! == "article")!;
            var fields = article["fields"]!.AsArray();
            fields.Add(new JsonObject
            {
                ["key"] = "gallery", ["kind"] = "refs", ["format"] = null, ["required"] = false, ["nullable"] = false, ["localized"] = false,
                ["default"] = new JsonArray(), ["constraints"] = new JsonObject { ["maxItems"] = 5 }, ["builtIn"] = false, ["targets"] = new JsonArray("image"),
            });
            fields.Add(new JsonObject
            {
                ["key"] = "other", ["kind"] = "asset", ["format"] = null, ["required"] = false, ["nullable"] = true, ["localized"] = false,
                ["default"] = null, ["constraints"] = new JsonObject(), ["builtIn"] = false, ["targets"] = new JsonArray("image"),
            });
            var hero = types.Single(t => (string)t!["key"]! == "hero")!;
            hero["fields"]!.AsArray().Add(new JsonObject
            {
                ["key"] = "art", ["kind"] = "asset", ["format"] = null, ["required"] = false, ["nullable"] = true, ["localized"] = false,
                ["default"] = null, ["constraints"] = new JsonObject(), ["builtIn"] = false, ["targets"] = new JsonArray("image"),
            });
            hero["fields"]!.AsArray().Add(new JsonObject
            {
                ["key"] = "blocks", ["kind"] = "components", ["format"] = null, ["required"] = false, ["nullable"] = false, ["localized"] = false,
                ["default"] = new JsonArray(), ["constraints"] = new JsonObject(), ["builtIn"] = false, ["components"] = new JsonArray("quote"),
            });
            var quote = types.Single(t => (string)t!["key"]! == "quote")!;
            quote["fields"]!.AsArray().Add(new JsonObject
            {
                ["key"] = "art", ["kind"] = "asset", ["format"] = null, ["required"] = false, ["nullable"] = true, ["localized"] = false,
                ["default"] = null, ["constraints"] = new JsonObject(), ["builtIn"] = false, ["targets"] = new JsonArray("image"),
            });
            if (withExtraList)
            {
                quote["fields"]!.AsArray().Add(new JsonObject
                {
                    ["key"] = "extraList", ["kind"] = "json", ["format"] = null, ["required"] = false, ["nullable"] = false, ["localized"] = false,
                    ["default"] = new JsonArray(), ["constraints"] = new JsonObject(), ["builtIn"] = false,
                });
            }
            manifest["hash"] = hash;
            return new ContentModel(manifest.ToJsonString(), hash, ExampleModel.Model.Types, ExampleModel.Model.Sites);
        }
    }

    private sealed class MarkdownGalleryModel : IContentModel
    {
        public static ContentModel Model { get; } = GalleryModel.WithoutExtraList;
    }

    /// <summary>The sample model with a rich-text field on its quote component, so a keyless item can hold Markdown.</summary>
    private sealed class RichNoteModel : IContentModel
    {
        private const string Hash = "sha256:galleryrichnote000000000000";

        public static ContentModel Model { get; } = Make();

        private static ContentModel Make()
        {
            var manifest = JsonNode.Parse(ExampleModel.ManifestJson)!.AsObject();
            var quote = manifest["types"]!.AsArray().Single(t => (string)t!["key"]! == "quote")!;
            quote["fields"]!.AsArray().Add(new JsonObject
            {
                ["key"] = "note", ["kind"] = "richText", ["format"] = null, ["required"] = false, ["nullable"] = false, ["localized"] = false,
                ["default"] = new JsonObject
                {
                    ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 }, ["content"] = new JsonArray(),
                },
                ["constraints"] = new JsonObject(), ["builtIn"] = false,
            });
            manifest["hash"] = Hash;
            return new ContentModel(manifest.ToJsonString(), Hash, ExampleModel.Model.Types, ExampleModel.Model.Sites);
        }
    }

    [Fact]
    public async Task Each_asset_value_in_a_plan_stays_as_its_own_step_wrote_it()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var sha = Sha(Convert.FromBase64String(Png));
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + Article("one", """{ $asset: "@files/dot.png", alt: One }""")
            + Article("two", """{ $asset: "@files/dot.png", alt: Two }""")
            + Article("three", $$"""{ $asset: { sha256: "{{sha}}", name: "dot.png" }, alt: Three }""")
            + Article("four", $$"""{ $asset: "{{sha}}", alt: Four }""")));
        (await cli.RunAsync("apply", plan)).Ok();

        (await cli.RunAsync("export", "--into", plan)).Ok();
        var exported = await ReadPlanAsync(plan);
        var steps = exported["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var one = steps.Single(s => (string?)s["create"] == "article" && (string?)s["key"] == "one");
        var two = steps.Single(s => (string?)s["create"] == "article" && (string?)s["key"] == "two");
        var three = steps.Single(s => (string?)s["create"] == "article" && (string?)s["key"] == "three");
        var four = steps.Single(s => (string?)s["create"] == "article" && (string?)s["key"] == "four");
        Assert.Equal("One", (string?)one["fields"]!["hero"]!["alt"]);
        Assert.Equal("@files/dot.png", (string?)one["fields"]!["hero"]!["$asset"]);
        Assert.Equal("Two", (string?)two["fields"]!["hero"]!["alt"]);
        Assert.Equal("@files/dot.png", (string?)two["fields"]!["hero"]!["$asset"]);
        Assert.Equal("Three", (string?)three["fields"]!["hero"]!["alt"]);
        Assert.Equal(sha, (string?)three["fields"]!["hero"]!["$asset"]!["sha256"]);
        Assert.Equal("dot.png", (string?)three["fields"]!["hero"]!["$asset"]!["name"]);
        Assert.Equal("Four", (string?)four["fields"]!["hero"]!["alt"]);
        Assert.Equal(sha, (string?)four["fields"]!["hero"]!["$asset"]);

        var first = await File.ReadAllTextAsync(plan, Ct);
        (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.Equal(first, await File.ReadAllTextAsync(plan, Ct));
        var assetId = DeterministicIds.Create(Guid.Parse(Namespace), "asset:" + sha).ToString();
        var ids = new[] { Id("one"), Id("two"), Id("three"), Id("four"), assetId };
        var before = new List<string>();
        foreach (var id in ids)
        {
            before.Add((await GetAsync(cli, id))["fields"]!.ToJsonString());
        }
        (await cli.RunAsync("apply", plan)).Ok();
        for (var i = 0; i < ids.Length; i++)
        {
            Assert.Equal(before[i], (await GetAsync(cli, ids[i]))["fields"]!.ToJsonString());
        }
    }

    [Fact]
    public async Task An_asset_in_lists_and_components_keeps_each_value_and_a_moved_use_gets_the_first()
    {
        await using var host = await SampleHost.StartAsync<GalleryModel>();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        static JsonObject ArticleStep(string key, string hero, JsonArray? gallery, JsonArray? sections)
        {
            var fields = new JsonObject
            {
                ["slug"] = key, ["heading"] = key, ["publishedOn"] = "2026-01-02",
                ["hero"] = new JsonObject { ["$asset"] = "@files/dot.png", ["alt"] = hero },
            };
            if (gallery is not null)
            {
                fields["gallery"] = gallery;
            }
            if (sections is not null)
            {
                fields["sections"] = sections;
            }
            return new JsonObject { ["create"] = "article", ["key"] = key, ["site"] = "main", ["fields"] = fields };
        }
        var gallery = new JsonArray(
            new JsonObject { ["$asset"] = "@files/dot.png", ["alt"] = "G1" },
            new JsonObject { ["$asset"] = "@files/dot.png", ["alt"] = "G2" });
        var sections = new JsonArray(
            new JsonObject
            {
                ["type"] = "hero", ["key"] = "h1",
                ["fields"] = new JsonObject { ["headline"] = "H1", ["art"] = new JsonObject { ["$asset"] = "@files/dot.png", ["alt"] = "C1" } },
            },
            new JsonObject
            {
                ["type"] = "hero", ["key"] = "h2",
                ["fields"] = new JsonObject { ["headline"] = "H2", ["art"] = new JsonObject { ["$asset"] = "@files/dot.png", ["alt"] = "C2" } },
            });
        var steps = new JsonArray(
            new JsonObject
            {
                ["create"] = "landingPage", ["key"] = "front", ["site"] = "main",
                ["fields"] = new JsonObject { ["slug"] = "front", ["heading"] = "front" },
            },
            new JsonObject
            {
                ["create"] = "newsPage", ["key"] = "news", ["site"] = "main", ["parent"] = new JsonObject { ["$key"] = "front" },
                ["fields"] = new JsonObject { ["slug"] = "news", ["heading"] = "News" },
            },
            new JsonObject
            {
                ["create"] = "siteSettings", ["key"] = "settings", ["site"] = "main",
                ["fields"] = new JsonObject { ["newsPage"] = new JsonObject { ["$key"] = "news" } },
            },
            ArticleStep("one", "One", null, null),
            ArticleStep("two", "Two", null, null),
            ArticleStep("three", "Three", gallery, sections));
        var file = Path.Combine(folder, "plan.json");
        await File.WriteAllTextAsync(file, new JsonObject
        {
            ["version"] = 1, ["namespace"] = Namespace, ["changeset"] = new JsonObject { ["title"] = "Gallery" }, ["steps"] = steps, ["publish"] = true,
        }.ToJsonString(), Ct);
        (await cli.RunAsync("apply", file)).Ok();

        var asset = (string)(await GetAsync(cli, Id("one")))["fields"]!["hero"]!["id"]!;
        (await cli.RunAsync("op", "entries.update", "--input",
            new JsonObject { ["entry"] = Id("one"), ["unset"] = new JsonArray("hero"), ["set"] = new JsonObject { ["other"] = asset } }.ToJsonString())).Ok();

        (await cli.RunAsync("export", "--into", file)).Ok();
        var exported = JsonNode.Parse(await File.ReadAllTextAsync(file, Ct))!.AsObject();
        var byKey = exported["steps"]!.AsArray().OfType<JsonObject>().Where(s => (string?)s["create"] == "article")
            .ToDictionary(s => (string)s["key"]!, s => s);
        Assert.Equal("One", (string?)byKey["one"]["fields"]!["other"]!["alt"]);
        Assert.Equal("@files/dot.png", (string?)byKey["one"]["fields"]!["other"]!["$asset"]);
        Assert.Equal("Two", (string?)byKey["two"]["fields"]!["hero"]!["alt"]);
        Assert.Equal("Three", (string?)byKey["three"]["fields"]!["hero"]!["alt"]);
        Assert.Equal(["G1", "G2"], byKey["three"]["fields"]!["gallery"]!.AsArray().Select(i => (string)i!["alt"]!).ToArray());
        Assert.All(byKey["three"]["fields"]!["gallery"]!.AsArray(), i => Assert.Equal("@files/dot.png", (string?)i!["$asset"]));
        Assert.Equal(["C1", "C2"], byKey["three"]["fields"]!["sections"]!.AsArray().Select(i => (string)i!["fields"]!["art"]!["alt"]!).ToArray());
        Assert.All(byKey["three"]["fields"]!["sections"]!.AsArray(), i => Assert.Equal("@files/dot.png", (string?)i!["fields"]!["art"]!["$asset"]));
        var first = await File.ReadAllTextAsync(file, Ct);
        (await cli.RunAsync("export", "--into", file)).Ok();
        Assert.Equal(first, await File.ReadAllTextAsync(file, Ct));
        var ids = new[] { Id("one"), Id("two"), Id("three"), asset };
        var before = new List<string>();
        foreach (var id in ids)
        {
            before.Add((await GetAsync(cli, id))["fields"]!.ToJsonString());
        }
        (await cli.RunAsync("apply", file)).Ok();
        for (var i = 0; i < ids.Length; i++)
        {
            Assert.Equal(before[i], (await GetAsync(cli, ids[i]))["fields"]!.ToJsonString());
        }
    }

    public static IEnumerable<object[]> AssetItemCases()
    {
        foreach (var shape in new[] { "componentList", "richText", "nested" })
        {
            foreach (var keys in new[] { true, false })
            {
                foreach (var action in new[] { "reorder", "insertFirst", "insertMiddle", "removeFirst" })
                {
                    yield return [shape, keys, action];
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(AssetItemCases))]
    public async Task An_asset_value_in_an_item_follows_that_item(string shape, bool keys, string action)
    {
        await using var host = await SampleHost.StartAsync<GalleryModel>();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var assetId = AssetId(Convert.FromBase64String(Png));
        static JsonObject Asset(string alt) => new() { ["$asset"] = "@files/dot.png", ["alt"] = alt };
        JsonObject Hero(string key, string headline, JsonObject? art = null, JsonArray? blocks = null)
        {
            var fields = new JsonObject { ["headline"] = headline };
            if (art is not null)
            {
                fields["art"] = art;
            }
            if (blocks is not null)
            {
                fields["blocks"] = blocks;
            }
            var item = new JsonObject { ["type"] = "hero", ["fields"] = fields };
            if (keys)
            {
                item["key"] = key;
            }
            return item;
        }
        JsonObject QuoteItem(string key, string text, JsonObject art)
        {
            var item = new JsonObject
            {
                ["type"] = "quote",
                ["fields"] = new JsonObject { ["text"] = text, ["art"] = art, ["extraList"] = new JsonArray("x") },
            };
            if (keys)
            {
                item["key"] = key;
            }
            return item;
        }
        JsonObject RichQuote(string key, string text, JsonObject art)
        {
            var attrs = new JsonObject
            {
                ["componentType"] = "quote",
                ["fields"] = new JsonObject { ["text"] = text, ["art"] = art, ["extraList"] = new JsonArray("x") },
            };
            if (keys)
            {
                attrs["key"] = key;
            }
            return new JsonObject { ["type"] = "component", ["attrs"] = attrs };
        }
        var fields = new JsonObject
        {
            ["slug"] = "art",
            ["heading"] = "Art",
            ["publishedOn"] = "2026-01-02",
        };
        if (shape == "componentList")
        {
            fields["sections"] = new JsonArray(Hero("h1", "H1", Asset("C1")), Hero("h2", "H2", Asset("C2")));
        }
        else if (shape == "richText")
        {
            fields["body"] = new JsonObject
            {
                ["type"] = "doc",
                ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
                ["content"] = new JsonArray(RichQuote("q1", "Q1", Asset("R1")), RichQuote("q2", "Q2", Asset("R2"))),
            };
        }
        else
        {
            fields["sections"] = new JsonArray(
                Hero("h1", "H1", blocks: new JsonArray(QuoteItem("q1", "T1", Asset("B1")), QuoteItem("q2", "T2", Asset("B2")))),
                Hero("h2", "H2"));
        }
        // After the field under test, so applying the exported plan always ends with this asset value.
        fields["hero"] = Asset("Last");
        var plan = Path.Combine(folder, "plan.json");
        await File.WriteAllTextAsync(plan, new JsonObject
        {
            ["version"] = 1,
            ["namespace"] = Namespace,
            ["changeset"] = new JsonObject { ["title"] = "Items" },
            ["publish"] = true,
            ["steps"] = new JsonArray(
                new JsonObject
                {
                    ["create"] = "landingPage", ["key"] = "front", ["site"] = "main",
                    ["fields"] = new JsonObject { ["slug"] = "front", ["heading"] = "front" },
                },
                new JsonObject
                {
                    ["create"] = "newsPage", ["key"] = "news", ["site"] = "main", ["parent"] = new JsonObject { ["$key"] = "front" },
                    ["fields"] = new JsonObject { ["slug"] = "news", ["heading"] = "News" },
                },
                new JsonObject
                {
                    ["create"] = "siteSettings", ["key"] = "settings", ["site"] = "main",
                    ["fields"] = new JsonObject { ["newsPage"] = new JsonObject { ["$key"] = "news" } },
                },
                new JsonObject { ["create"] = "article", ["key"] = "art", ["site"] = "main", ["fields"] = fields }),
        }.ToJsonString(), Ct);
        (await cli.RunAsync("apply", plan)).Ok();

        var read = (await GetAsync(cli, Id("art")))["fields"]!;
        JsonArray Mutate(JsonArray old, JsonObject created)
        {
            return action switch
            {
                "reorder" => new JsonArray(old[1]!.DeepClone(), old[0]!.DeepClone()),
                "insertFirst" => new JsonArray(created.DeepClone(), old[0]!.DeepClone(), old[1]!.DeepClone()),
                "insertMiddle" => new JsonArray(old[0]!.DeepClone(), created.DeepClone(), old[1]!.DeepClone()),
                _ => new JsonArray(old[1]!.DeepClone()),
            };
        }
        JsonObject NewHero()
        {
            var item = new JsonObject
            {
                ["type"] = "hero",
                ["fields"] = new JsonObject { ["headline"] = "New", ["art"] = assetId },
            };
            if (keys)
            {
                item["key"] = "h-new";
            }
            return item;
        }
        JsonObject NewQuoteItem()
        {
            var item = new JsonObject
            {
                ["type"] = "quote",
                ["fields"] = new JsonObject { ["text"] = "New", ["art"] = assetId, ["extraList"] = new JsonArray("x") },
            };
            if (keys)
            {
                item["key"] = "q-new";
            }
            return item;
        }
        JsonObject NewRichQuote()
        {
            var attrs = new JsonObject
            {
                ["componentType"] = "quote",
                ["fields"] = new JsonObject { ["text"] = "New", ["art"] = assetId, ["extraList"] = new JsonArray("x") },
            };
            if (keys)
            {
                attrs["key"] = "q-new";
            }
            return new JsonObject { ["type"] = "component", ["attrs"] = attrs };
        }
        JsonObject write;
        if (shape == "componentList")
        {
            write = new JsonObject { ["sections"] = Mutate((JsonArray)read["sections"]!.DeepClone(), NewHero()) };
        }
        else if (shape == "richText")
        {
            var body = (JsonObject)read["body"]!.DeepClone();
            body["content"] = Mutate((JsonArray)body["content"]!.DeepClone(), NewRichQuote());
            write = new JsonObject { ["body"] = body };
        }
        else
        {
            var sections = (JsonArray)read["sections"]!.DeepClone();
            var h1 = sections.OfType<JsonObject>().Single(c => (string?)c["fields"]!["headline"] == "H1");
            var blocks = (JsonArray)h1["fields"]!["blocks"]!.DeepClone();
            h1["fields"]!["blocks"] = Mutate(blocks, NewQuoteItem());
            write = new JsonObject { ["sections"] = sections };
        }
        (await cli.RunAsync("op", "entries.update", "--input", new JsonObject { ["entry"] = Id("art"), ["set"] = write }.ToJsonString())).Ok();

        (await cli.RunAsync("export", "--into", plan)).Ok();
        var exported = JsonNode.Parse(await File.ReadAllTextAsync(plan, Ct))!.AsObject();
        var exportedFields = exported["steps"]!.AsArray().OfType<JsonObject>()
            .Single(s => (string?)s["create"] == "article" && (string?)s["key"] == "art")["fields"]!;
        string[] Alts(JsonNode document) => shape switch
        {
            "componentList" => [.. document["sections"]!.AsArray().Select(c => (string)c!["fields"]!["art"]!["alt"]!)],
            "richText" => [.. document["body"]!["content"]!.AsArray().OfType<JsonObject>().Where(n => (string?)n["type"] == "component")
                .Select(c => (string)c["attrs"]!["fields"]!["art"]!["alt"]!)],
            _ => [.. document["sections"]!.AsArray().OfType<JsonObject>().Single(c => (string?)c["fields"]!["headline"] == "H1")["fields"]!["blocks"]!.AsArray()
                .Select(c => (string)c!["fields"]!["art"]!["alt"]!)],
        };
        var (first, second) = shape switch { "componentList" => ("C1", "C2"), "richText" => ("R1", "R2"), _ => ("B1", "B2") };
        var expected = action switch
        {
            "reorder" => new[] { second, first },
            "removeFirst" => new[] { second },
            _ => new[] { first, first, second },
        };
        Assert.Equal(expected, Alts(exportedFields));

        var beforeArticle = (await GetAsync(cli, Id("art")))["fields"]!.ToJsonString();
        var beforeAsset = (await GetAsync(cli, assetId))["fields"]!.ToJsonString();
        (await cli.RunAsync("apply", plan)).Ok();
        Assert.Equal(beforeArticle, (await GetAsync(cli, Id("art")))["fields"]!.ToJsonString());
        Assert.Equal(beforeAsset, (await GetAsync(cli, assetId))["fields"]!.ToJsonString());
    }

    [Fact]
    public async Task A_rich_text_written_as_Markdown_stays_Markdown_with_the_asset_id()
    {
        await using var host = await SampleHost.StartAsync<MarkdownGalleryModel>();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = Path.Combine(folder, "plan.json");
        await File.WriteAllTextAsync(plan, new JsonObject
        {
            ["version"] = 1,
            ["namespace"] = Namespace,
            ["changeset"] = new JsonObject { ["title"] = "Markdown" },
            ["publish"] = true,
            ["steps"] = new JsonArray(
                new JsonObject
                {
                    ["create"] = "landingPage", ["key"] = "front", ["site"] = "main",
                    ["fields"] = new JsonObject { ["slug"] = "front", ["heading"] = "front" },
                },
                new JsonObject
                {
                    ["create"] = "newsPage", ["key"] = "news", ["site"] = "main", ["parent"] = new JsonObject { ["$key"] = "front" },
                    ["fields"] = new JsonObject { ["slug"] = "news", ["heading"] = "News" },
                },
                new JsonObject
                {
                    ["create"] = "siteSettings", ["key"] = "settings", ["site"] = "main",
                    ["fields"] = new JsonObject { ["newsPage"] = new JsonObject { ["$key"] = "news" } },
                },
                new JsonObject
                {
                    ["create"] = "article", ["key"] = "art", ["site"] = "main",
                    ["fields"] = new JsonObject
                    {
                        ["slug"] = "art", ["heading"] = "Art", ["publishedOn"] = "2026-01-02",
                        ["body"] = new JsonObject { ["$markdown"] = ":::quote{#q1 text=Q1 attribution=By}\n:::\n\n:::quote{#q2 text=Q2 attribution=By}\n:::\n" },
                        ["other"] = new JsonObject { ["$asset"] = "@files/dot.png", ["alt"] = "First" },
                        ["hero"] = new JsonObject { ["$asset"] = "@files/dot.png", ["alt"] = "Base" },
                    },
                }),
        }.ToJsonString(), Ct);
        (await cli.RunAsync("apply", plan)).Ok();
        var entry = await GetAsync(cli, Id("art"));
        var assetId = (string)entry["fields"]!["hero"]!["id"]!;
        var body = (JsonObject)entry["fields"]!["body"]!.DeepClone();
        foreach (var component in body["content"]!.AsArray().OfType<JsonObject>())
        {
            component["attrs"]!["fields"]!["art"] = assetId;
        }
        (await cli.RunAsync("op", "entries.update", "--input", new JsonObject { ["entry"] = Id("art"), ["set"] = new JsonObject { ["body"] = body } }.ToJsonString())).Ok();

        (await cli.RunAsync("export", "--into", plan)).Ok();
        var exported = JsonNode.Parse(await File.ReadAllTextAsync(plan, Ct))!.AsObject();
        var exportedFields = exported["steps"]!.AsArray().OfType<JsonObject>()
            .Single(s => (string?)s["create"] == "article" && (string?)s["key"] == "art")["fields"]!;
        var markdown = (string?)exportedFields["body"]!["$markdown"];
        Assert.NotNull(markdown);
        Assert.Contains($"art={assetId}", markdown, StringComparison.Ordinal);
        Assert.Contains("text=Q1", markdown, StringComparison.Ordinal);
        Assert.Contains("text=Q2", markdown, StringComparison.Ordinal);
        Assert.Equal("First", (string?)exportedFields["other"]!["alt"]);
        Assert.Equal("Base", (string?)exportedFields["hero"]!["alt"]);
        var beforeArticle = (await GetAsync(cli, Id("art")))["fields"]!.ToJsonString();
        var beforeAsset = (await GetAsync(cli, assetId))["fields"]!.ToJsonString();
        (await cli.RunAsync("apply", plan)).Ok();
        Assert.Equal(beforeArticle, (await GetAsync(cli, Id("art")))["fields"]!.ToJsonString());
        Assert.Equal(beforeAsset, (await GetAsync(cli, assetId))["fields"]!.ToJsonString());
    }

    [Fact]
    public async Task Keyless_sections_that_differ_only_in_a_planned_asset_keep_each_ones_value()
    {
        await using var host = await SampleHost.StartAsync<GalleryModel>();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        await File.WriteAllBytesAsync(Path.Combine(folder, "files", "two.png"), Convert.FromBase64String(Png2), Ct);
        var plan = Path.Combine(folder, "plan.json");
        await File.WriteAllTextAsync(plan, new JsonObject
        {
            ["version"] = 1,
            ["namespace"] = Namespace,
            ["changeset"] = new JsonObject { ["title"] = "Assets" },
            ["publish"] = true,
            ["steps"] = new JsonArray(
                new JsonObject { ["create"] = "landingPage", ["key"] = "front", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "front", ["heading"] = "front" } },
                new JsonObject
                {
                    ["create"] = "newsPage", ["key"] = "news", ["site"] = "main", ["parent"] = new JsonObject { ["$key"] = "front" },
                    ["fields"] = new JsonObject { ["slug"] = "news", ["heading"] = "News" },
                },
                new JsonObject
                {
                    ["create"] = "siteSettings", ["key"] = "settings", ["site"] = "main",
                    ["fields"] = new JsonObject { ["newsPage"] = new JsonObject { ["$key"] = "news" } },
                },
                new JsonObject
                {
                    ["create"] = "article", ["key"] = "art", ["site"] = "main",
                    ["fields"] = new JsonObject
                    {
                        ["slug"] = "art", ["heading"] = "Art", ["publishedOn"] = "2026-01-02",
                        ["other"] = new JsonObject { ["$asset"] = "@files/two.png", ["alt"] = "First" },
                        ["sections"] = new JsonArray(
                            new JsonObject
                            {
                                ["type"] = "hero",
                                ["fields"] = new JsonObject { ["headline"] = "Same", ["art"] = new JsonObject { ["$asset"] = "@files/dot.png", ["alt"] = "Dot" } },
                            },
                            new JsonObject
                            {
                                ["type"] = "hero",
                                ["fields"] = new JsonObject { ["headline"] = "Same", ["art"] = new JsonObject { ["$asset"] = "@files/two.png", ["alt"] = "ItemTwo" } },
                            }),
                    },
                }),
        }.ToJsonString(), Ct);
        (await cli.RunAsync("apply", plan)).Ok();

        var read = await GetAsync(cli, Id("art"));
        var sections = (JsonArray)read["fields"]!["sections"]!.DeepClone();
        sections = new JsonArray(sections[1]!.DeepClone(), sections[0]!.DeepClone());
        (await cli.RunAsync("op", "entries.update", "--input", new JsonObject { ["entry"] = Id("art"), ["set"] = new JsonObject { ["sections"] = sections } }.ToJsonString())).Ok();

        (await cli.RunAsync("export", "--into", plan)).Ok();
        var exported = JsonNode.Parse(await File.ReadAllTextAsync(plan, Ct))!.AsObject();
        var exportedFields = exported["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["key"] == "art")["fields"]!;
        var exportedSections = exportedFields["sections"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Equal("@files/two.png", (string?)exportedSections[0]["fields"]!["art"]!["$asset"]);
        Assert.Equal("ItemTwo", (string?)exportedSections[0]["fields"]!["art"]!["alt"]);
        Assert.Equal("@files/dot.png", (string?)exportedSections[1]["fields"]!["art"]!["$asset"]);
        Assert.Equal("Dot", (string?)exportedSections[1]["fields"]!["art"]!["alt"]);
        Assert.Equal("@files/two.png", (string?)exportedFields["other"]!["$asset"]);
        Assert.Equal("First", (string?)exportedFields["other"]!["alt"]);

        var dotId = AssetId(Convert.FromBase64String(Png));
        var twoId = AssetId(Convert.FromBase64String(Png2));
        var ids = new[] { Id("art"), dotId, twoId };
        var before = new List<string>();
        foreach (var id in ids)
        {
            before.Add((await GetAsync(cli, id))["fields"]!.ToJsonString());
        }
        (await cli.RunAsync("apply", plan)).Ok();
        for (var i = 0; i < ids.Length; i++)
        {
            Assert.Equal(before[i], (await GetAsync(cli, ids[i]))["fields"]!.ToJsonString());
        }
    }

    [Fact]
    public async Task Keyless_items_that_differ_only_in_markdown_match_by_their_text()
    {
        await using var host = await SampleHost.StartAsync<RichNoteModel>();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        Directory.CreateDirectory(Path.Combine(folder, "texts"));
        await File.WriteAllTextAsync(Path.Combine(folder, "texts", "a.md"), "Alpha\n", Ct);
        await File.WriteAllTextAsync(Path.Combine(folder, "texts", "b.md"), "Beta\n", Ct);
        var plan = Path.Combine(folder, "plan.json");
        await File.WriteAllTextAsync(plan, new JsonObject
        {
            ["version"] = 1,
            ["namespace"] = Namespace,
            ["changeset"] = new JsonObject { ["title"] = "Markdown items" },
            ["publish"] = true,
            ["steps"] = new JsonArray(
                new JsonObject { ["create"] = "landingPage", ["key"] = "front", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "front", ["heading"] = "front" } },
                new JsonObject
                {
                    ["create"] = "newsPage", ["key"] = "news", ["site"] = "main", ["parent"] = new JsonObject { ["$key"] = "front" },
                    ["fields"] = new JsonObject { ["slug"] = "news", ["heading"] = "News" },
                },
                new JsonObject
                {
                    ["create"] = "siteSettings", ["key"] = "settings", ["site"] = "main",
                    ["fields"] = new JsonObject { ["newsPage"] = new JsonObject { ["$key"] = "news" } },
                },
                new JsonObject
                {
                    ["create"] = "article", ["key"] = "art", ["site"] = "main",
                    ["fields"] = new JsonObject
                    {
                        ["slug"] = "art", ["heading"] = "Art", ["publishedOn"] = "2026-01-02",
                        ["sections"] = new JsonArray(
                            new JsonObject
                            {
                                ["type"] = "quote",
                                ["fields"] = new JsonObject { ["text"] = "Same", ["attribution"] = "By", ["note"] = new JsonObject { ["$markdown"] = "@texts/a.md" } },
                            },
                            new JsonObject
                            {
                                ["type"] = "quote",
                                ["fields"] = new JsonObject { ["text"] = "Same", ["attribution"] = "By", ["note"] = new JsonObject { ["$markdown"] = "@texts/b.md" } },
                            }),
                    },
                }),
        }.ToJsonString(), Ct);
        (await cli.RunAsync("apply", plan)).Ok();

        var read = await GetAsync(cli, Id("art"));
        var sections = (JsonArray)read["fields"]!["sections"]!.DeepClone();
        sections = new JsonArray(sections[1]!.DeepClone(), sections[0]!.DeepClone());
        (await cli.RunAsync("op", "entries.update", "--input", new JsonObject { ["entry"] = Id("art"), ["set"] = new JsonObject { ["sections"] = sections } }.ToJsonString())).Ok();

        (await cli.RunAsync("export", "--into", plan)).Ok();
        var exported = JsonNode.Parse(await File.ReadAllTextAsync(plan, Ct))!.AsObject();
        var exportedSections = exported["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["key"] == "art")["fields"]!["sections"]!.AsArray();
        Assert.Equal("@texts/b.md", (string?)exportedSections[0]!["fields"]!["note"]!["$markdown"]);
        Assert.Equal("@texts/a.md", (string?)exportedSections[1]!["fields"]!["note"]!["$markdown"]);
        Assert.Equal("Alpha\n", await File.ReadAllTextAsync(Path.Combine(folder, "texts", "a.md"), Ct));
        Assert.Equal("Beta\n", await File.ReadAllTextAsync(Path.Combine(folder, "texts", "b.md"), Ct));

        var before = (await GetAsync(cli, Id("art")))["fields"]!.ToJsonString();
        (await cli.RunAsync("apply", plan)).Ok();
        Assert.Equal(before, (await GetAsync(cli, Id("art")))["fields"]!.ToJsonString());
        await using var empty = await SampleHost.StartAsync<RichNoteModel>();
        using var other = new CliSession(empty);
        await other.LoginAsync();
        (await other.RunAsync("apply", plan)).Ok();
        Assert.Equal(before, (await GetAsync(other, Id("art")))["fields"]!.ToJsonString());
    }

    [Fact]
    public async Task Markdown_with_an_asset_no_other_field_makes_stays_Markdown_naming_the_asset()
    {
        await using var source = await SampleHost.StartAsync<MarkdownGalleryModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + "  - create: article\n    key: art\n    site: main\n    fields: { slug: art, heading: Art, publishedOn: 2026-01-02, body: { $markdown: \":::quote{#q1 text=Q1 attribution=By}\\n:::\\n\\n:::quote{#q2 text=Q2 attribution=By}\\n:::\\n\" }, other: { $asset: \"@files/dot.png\", alt: First } }\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        var entry = await GetAsync(cli, Id("art"));
        var assetId = (string)entry["fields"]!["other"]!["id"]!;
        var body = (JsonObject)entry["fields"]!["body"]!.DeepClone();
        var first = true;
        foreach (var component in body["content"]!.AsArray().OfType<JsonObject>())
        {
            component["attrs"]!["fields"]!["art"] = assetId;
            if (first)
            {
                component["attrs"]!["fields"]!["text"] = "Changed";
                first = false;
            }
        }
        (await cli.RunAsync("op", "entries.update", "--input", new JsonObject { ["entry"] = Id("art"), ["unset"] = new JsonArray("other"), ["set"] = new JsonObject { ["body"] = body } }.ToJsonString())).Ok();

        (await cli.RunAsync("export", "--into", plan)).Ok();
        var fields = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["key"] == "art")["fields"]!;
        var markdown = (string?)fields["body"]!["$markdown"];
        Assert.NotNull(markdown);
        Assert.Contains($"art={assetId}", markdown, StringComparison.Ordinal);
        Assert.Contains("text=Changed", markdown, StringComparison.Ordinal);
        Assert.Null(fields["body"]!["type"]);

        // Applying it where it came from leaves what is stored as it was.
        var beforeArticle = (await GetAsync(cli, Id("art")))["fields"]!.ToJsonString();
        var beforeAsset = (await GetAsync(cli, assetId))["fields"]!.ToJsonString();
        (await cli.RunAsync("apply", plan)).Ok();
        Assert.Equal(beforeArticle, (await GetAsync(cli, Id("art")))["fields"]!.ToJsonString());
        Assert.Equal(beforeAsset, (await GetAsync(cli, assetId))["fields"]!.ToJsonString());
    }

    [Fact]
    public async Task Two_thousand_keyless_items_match_by_their_text_without_quadratic_deep_comparisons()
    {
        await using var host = await SampleHost.StartAsync<RichNoteModel>();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var sections = new JsonArray();
        for (var i = 0; i < 2000; i++)
        {
            var blocks = new JsonArray();
            for (var p = 0; p < 4; p++)
            {
                blocks.Add(new JsonObject
                {
                    ["type"] = "paragraph",
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = $"Paragraph {i}-{p} with some words." }),
                });
            }
            sections.Add(new JsonObject
            {
                ["type"] = "quote",
                ["fields"] = new JsonObject
                {
                    ["text"] = "Same", ["attribution"] = "By",
                    ["note"] = new JsonObject
                    {
                        ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 }, ["content"] = blocks,
                    },
                },
            });
        }
        var plan = Path.Combine(folder, "plan.json");
        await File.WriteAllTextAsync(plan, new JsonObject
        {
            ["version"] = 1, ["namespace"] = Namespace, ["changeset"] = new JsonObject { ["title"] = "Many" }, ["publish"] = true,
            ["steps"] = new JsonArray(
                new JsonObject { ["create"] = "landingPage", ["key"] = "front", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "front", ["heading"] = "front" } },
                new JsonObject
                {
                    ["create"] = "newsPage", ["key"] = "news", ["site"] = "main", ["parent"] = new JsonObject { ["$key"] = "front" },
                    ["fields"] = new JsonObject { ["slug"] = "news", ["heading"] = "News" },
                },
                new JsonObject
                {
                    ["create"] = "siteSettings", ["key"] = "settings", ["site"] = "main",
                    ["fields"] = new JsonObject { ["newsPage"] = new JsonObject { ["$key"] = "news" } },
                },
                new JsonObject
                {
                    ["create"] = "article", ["key"] = "art", ["site"] = "main",
                    ["fields"] = new JsonObject { ["slug"] = "art", ["heading"] = "Art", ["publishedOn"] = "2026-01-02", ["sections"] = sections },
                }),
        }.ToJsonString(), Ct);
        (await cli.RunAsync("apply", plan)).Ok();

        (await cli.RunAsync("export", "--into", plan)).Ok();
        var before = (await GetAsync(cli, Id("art")))["fields"]!.ToJsonString();
        var exportedFields = JsonNode.Parse(await File.ReadAllTextAsync(plan, Ct))!["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["key"] == "art")["fields"]!;
        Assert.Equal(2000, exportedFields["sections"]!.AsArray().Count);
        await NothingChangesAsync(cli, plan);
        Assert.Equal(before, (await GetAsync(cli, Id("art")))["fields"]!.ToJsonString());
    }

    [Fact]
    public async Task A_markdown_file_with_an_asset_in_its_directive_stays_that_file_where_it_came_from_and_in_an_empty_environment()
    {
        await using var source = await SampleHost.StartAsync<MarkdownGalleryModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        Directory.CreateDirectory(Path.Combine(folder, "texts"));
        await File.WriteAllTextAsync(Path.Combine(folder, "texts", "body.md"),
            ":::quote{#q1 text=Q1 attribution=By}\n:::\n\n:::quote{#q2 text=Q2 attribution=By}\n:::\n", Ct);
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + "  - create: article\n    key: art\n    site: main\n    fields: { slug: art, heading: Art, publishedOn: 2026-01-02, body: { $markdown: \"@texts/body.md\" }, other: { $asset: \"@files/dot.png\", alt: First } }\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        var entry = await GetAsync(cli, Id("art"));
        var assetId = (string)entry["fields"]!["other"]!["id"]!;
        var body = (JsonObject)entry["fields"]!["body"]!.DeepClone();
        foreach (var component in body["content"]!.AsArray().OfType<JsonObject>())
        {
            component["attrs"]!["fields"]!["art"] = assetId;
        }
        (await cli.RunAsync("op", "entries.update", "--input", new JsonObject { ["entry"] = Id("art"), ["set"] = new JsonObject { ["body"] = body } }.ToJsonString())).Ok();

        (await cli.RunAsync("export", "--into", plan)).Ok();
        var exported = await ReadPlanAsync(plan);
        var fields = exported["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["key"] == "art")["fields"]!;
        Assert.Equal("@texts/body.md", (string?)fields["body"]!["$markdown"]);
        var markdown = await File.ReadAllTextAsync(Path.Combine(folder, "texts", "body.md"), Ct);
        Assert.Contains($"art={assetId}", markdown, StringComparison.Ordinal);
        Assert.Contains("text=Q1", markdown, StringComparison.Ordinal);
        Assert.Contains("text=Q2", markdown, StringComparison.Ordinal);

        // Applying it where it came from changes nothing.
        var before = (await GetAsync(cli, Id("art")))["fields"]!.ToJsonString();
        (await cli.RunAsync("apply", plan)).Ok();
        Assert.Equal(before, (await GetAsync(cli, Id("art")))["fields"]!.ToJsonString());

        // And it makes the asset and the document in an empty environment.
        await using var empty = await SampleHost.StartAsync<MarkdownGalleryModel>();
        using var other = new CliSession(empty);
        await other.LoginAsync();
        (await other.RunAsync("apply", plan)).Ok();
        var made = await GetAsync(other, Id("art"));
        Assert.Equal(before, made["fields"]!.ToJsonString());
        Assert.Equal(assetId, (string?)made["fields"]!["other"]!["id"]);
    }

    [Fact]
    public async Task A_markdown_inline_with_an_asset_in_its_directive_applies_to_where_it_came_from_and_an_empty_environment()
    {
        await using var source = await SampleHost.StartAsync<MarkdownGalleryModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + "  - create: article\n    key: art\n    site: main\n    fields: { slug: art, heading: Art, publishedOn: 2026-01-02, body: { $markdown: \":::quote{#q1 text=Q1 attribution=By}\\n:::\\n\\n:::quote{#q2 text=Q2 attribution=By}\\n:::\\n\" }, other: { $asset: \"@files/dot.png\", alt: First } }\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        var entry = await GetAsync(cli, Id("art"));
        var assetId = (string)entry["fields"]!["other"]!["id"]!;
        var body = (JsonObject)entry["fields"]!["body"]!.DeepClone();
        foreach (var component in body["content"]!.AsArray().OfType<JsonObject>())
        {
            component["attrs"]!["fields"]!["art"] = assetId;
        }
        (await cli.RunAsync("op", "entries.update", "--input", new JsonObject { ["entry"] = Id("art"), ["set"] = new JsonObject { ["body"] = body } }.ToJsonString())).Ok();

        (await cli.RunAsync("export", "--into", plan)).Ok();
        var fields = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["key"] == "art")["fields"]!;
        var markdown = (string?)fields["body"]!["$markdown"];
        Assert.NotNull(markdown);
        Assert.Contains($"art={assetId}", markdown, StringComparison.Ordinal);
        Assert.Contains("text=Q1", markdown, StringComparison.Ordinal);
        Assert.Contains("text=Q2", markdown, StringComparison.Ordinal);

        var before = (await GetAsync(cli, Id("art")))["fields"]!.ToJsonString();
        (await cli.RunAsync("apply", plan)).Ok();
        Assert.Equal(before, (await GetAsync(cli, Id("art")))["fields"]!.ToJsonString());

        await using var empty = await SampleHost.StartAsync<MarkdownGalleryModel>();
        using var other = new CliSession(empty);
        await other.LoginAsync();
        (await other.RunAsync("apply", plan)).Ok();
        Assert.Equal(before, (await GetAsync(other, Id("art")))["fields"]!.ToJsonString());
    }

    [Fact]
    public async Task A_plan_whose_asset_values_agree_applies_back_as_a_no_op()
    {
        await using var host = await SampleHost.StartAsync<GalleryModel>();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + Article("one", """{ $asset: "@files/dot.png", alt: Same }""")
            + Article("two", """{ $asset: "@files/dot.png", alt: Same }""")));
        (await cli.RunAsync("apply", plan)).Ok();
        (await cli.RunAsync("export", "--into", plan)).Ok();
        await NothingChangesAsync(cli, plan);
    }

    [Fact]
    public async Task A_parent_named_by_a_path_stays_only_while_it_leads_to_the_parent()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        const string child = "  - create: landingPage\n    key: child\n    site: main\n    parent: { path: /old, locale: en }\n    fields: { slug: child, heading: child }\n";
        (await cli.RunAsync("apply", await WriteAsync(folder, "seed.yaml", Plan(Page("front") + Page("old"))))).Ok();
        var plan = await WriteAsync(folder, "plan.yaml", Plan(Page("front") + Page("old") + child));
        (await cli.RunAsync("apply", plan)).Ok();
        (await cli.RunAsync("export", Id("child"), "--into", plan)).Ok();
        var kept = await ReadPlanAsync(plan);
        var keptStep = kept["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["key"] == "child");
        Assert.Equal("/old", (string?)keptStep["parent"]!["path"]);
        await NothingChangesAsync(cli, plan);

        var created = (await cli.RunAsync("create", "landingPage", "slug=new", "heading=New", "--site", "main", "--parent", Id("front"), "--shared")).Ok().Data!;
        var newId = (string)(created["entry"]?["id"] ?? created["id"])!;
        await ConfirmedAsync(cli, "publish", newId);
        await MoveAsync(cli, Id("child"), parent: newId);
        (await cli.RunAsync("export", Id("child"), "--into", plan)).Ok();
        var moved = await ReadPlanAsync(plan);
        var movedStep = moved["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["key"] == "child");
        Assert.Equal(newId, (string?)movedStep["parent"]);
        Assert.DoesNotContain("/old", movedStep["parent"]!.ToJsonString(), StringComparison.Ordinal);
        await NothingChangesAsync(cli, plan);
    }

    [Fact]
    public async Task A_parent_path_is_read_once_for_distinct_paths_and_not_at_all_without_one()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        const string parent = "    parent: { path: /old, locale: en }\n";
        var steps = Page("front") + Page("old")
            + "  - create: landingPage\n    key: a\n    site: main\n" + parent + "    fields: { slug: a, heading: a }\n"
            + "  - create: landingPage\n    key: b\n    site: main\n" + parent + "    fields: { slug: b, heading: b }\n";
        (await cli.RunAsync("apply", await WriteAsync(folder, "seed.yaml", Plan(Page("front") + Page("old"))))).Ok();
        var plan = await WriteAsync(folder, "plan.yaml", Plan(steps));
        (await cli.RunAsync("apply", plan)).Ok();
        static int AliasReads(IEnumerable<string> requests) => requests.Count(r =>
        {
            const string entries = "/api/authoring/v1/entries/";
            var at = r.IndexOf(entries, StringComparison.Ordinal);
            if (at < 0 || !r.StartsWith("GET ", StringComparison.Ordinal))
            {
                return false;
            }
            var segment = r[(at + entries.Length)..].Split('?', ' ', '/')[0];
            return !Guid.TryParse(Uri.UnescapeDataString(segment), out _);
        });

        cli.Requests.Clear();
        (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.Equal(1, AliasReads(cli.Requests));

        var noPaths = await WriteAsync(folder, "no-paths.yaml", Plan(
            Page("front") + Page("old")
            + "  - create: landingPage\n    key: a\n    site: main\n    parent: { $key: old }\n    fields: { slug: a, heading: a }\n"
            + "  - create: landingPage\n    key: b\n    site: main\n    parent: { $key: old }\n    fields: { slug: b, heading: b }\n"));
        cli.Requests.Clear();
        (await cli.RunAsync("export", "--into", noPaths)).Ok();
        Assert.Equal(0, AliasReads(cli.Requests));
    }

    [Fact]
    public async Task A_move_step_of_an_exported_entry_stays_only_while_its_place_is_true()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Page("old") + Page("new") + Page("child", parent: "old")
            + "  - move: { $key: child }\n    parent: { $key: old }\n"));
        (await cli.RunAsync("apply", plan)).Ok();

        // Still where it says: the step stays, and exporting again changes nothing.
        (await cli.RunAsync("export", "--into", plan)).Ok();
        var kept = await ReadPlanAsync(plan);
        var keptMoves = kept["steps"]!.AsArray().OfType<JsonObject>().Where(s => s["move"] is not null).ToList();
        Assert.Single(keptMoves);
        Assert.Equal("old", (string?)keptMoves[0]["parent"]!["$key"]);
        var text = await File.ReadAllTextAsync(plan, Ct);
        (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.Equal(text, await File.ReadAllTextAsync(plan, Ct));
        await NothingChangesAsync(cli, plan);

        await MoveAsync(cli, Id("child"), parent: Id("new"));
        var exported = (await cli.RunAsync("export", Id("child"), "--into", plan)).Ok();
        Assert.Contains("/steps/4", exported.Out, StringComparison.Ordinal);
        var moved = await ReadPlanAsync(plan);
        Assert.DoesNotContain(moved["steps"]!.AsArray().OfType<JsonObject>(), s => s["move"] is not null);
        var child = moved["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["key"] == "child");
        Assert.Equal("new", (string?)child["parent"]!["$key"]);
        await NothingChangesAsync(cli, plan);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        File.Copy(plan, Path.Combine(toFolder, "plan.yaml"));
        (await to.RunAsync("apply", Path.Combine(toFolder, "plan.yaml"))).Ok();
        Assert.Equal(new List<string> { Id("old"), Id("new") }, await ChildrenAsync(target, Id("front")));
    }

    [Fact]
    public async Task Several_move_steps_of_one_page_leave_it_where_the_last_true_one_leaves_it()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var pages = Page("front") + Page("old") + Page("new") + Page("child", parent: "old") + Page("other", parent: "front");
        (await cli.RunAsync("apply", await WriteAsync(folder, "seed.yaml", Plan(pages)))).Ok();
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            pages
            + "  - move: { $key: child }\n    parent: { $key: new }\n"
            + "  - move: { $key: child }\n    parent: { $key: old }\n"
            + "  - move: { $key: other }\n    parent: { $key: old }\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        await MoveAsync(cli, Id("other"), parent: Id("new"));
        // child is under old, the last move step's place; the move to new is false and goes with a warning. The move of an
        // entry the export doesn't cover stays as it was.
        var exported = (await cli.RunAsync("export", Id("child"), "--into", plan)).Ok();
        Assert.Contains("/steps/5", exported.Out, StringComparison.Ordinal);
        var merged = await ReadPlanAsync(plan);
        var moves = merged["steps"]!.AsArray().OfType<JsonObject>().Where(s => s["move"] is not null).ToList();
        var childMove = moves.Single(s => (string?)s["move"]!["$key"] == "child");
        Assert.Equal("old", (string?)childMove["parent"]!["$key"]);
        var otherMove = moves.Single(s => (string?)s["move"]!["$key"] == "other");
        Assert.Equal("old", (string?)otherMove["parent"]!["$key"]);
    }

    private static async Task<CliSession> TokenSessionAsync(AroniaTestHost host, string user)
    {
        var cli = new CliSession(host);
        var access = host.Services.GetRequiredService<Aronia.Operations.Access.AccessOptions>();
        cli.Variables["ARONIA_TOKEN"] = (await host.Executor.ExecuteAsync(new Aronia.Operations.Tokens.CreateToken { Name = user },
            new Aronia.Operations.ExecutionOptions(Aronia.Operations.Actor.ForUser(user, access, ["*"])), Ct)).Secret!;
        return cli;
    }

    [Theory]
    [InlineData("after", "deleted", "first")]
    [InlineData("after", "deleted", "last")]
    [InlineData("before", "deleted", "first")]
    [InlineData("before", "deleted", "last")]
    [InlineData("after", "otherSite", "first")]
    [InlineData("after", "otherSite", "last")]
    public async Task A_move_step_with_a_neighbour_that_is_gone_or_elsewhere_goes_with_a_warning(string side, string kind, string place)
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var mainPages = place == "first"
            ? Page("child") + Page("aaa") + Page("bbb") + Page("ccc")
            : Page("aaa") + Page("bbb") + Page("ccc") + Page("child");
        var docs = kind == "otherSite"
            ? "  - create: docPage\n    key: docs\n    site: docs\n    locale: en\n    fields: { slug: docs, heading: Docs }\n"
            : "";
        (await cli.RunAsync("apply", await WriteAsync(folder, "seed.yaml", Plan(Page("front") + mainPages + docs)))).Ok();
        var target = kind == "otherSite" ? "docs" : side == "after" ? "aaa" : "bbb";
        if (kind == "deleted")
        {
            await ConfirmedAsync(cli, "delete", Id(target));
        }
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + mainPages + docs
            + $"  - move: {{ $key: child }}\n    parent: {{ $key: front }}\n    {side}: {{ $key: {target} }}\n"));
        var moveIndex = 1 + 4 + (kind == "otherSite" ? 1 : 0);
        cli.Requests.Clear();
        var exported = (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.Contains($"/steps/{moveIndex}", exported.Out, StringComparison.Ordinal);
        // Every actor uses one path when there is a candidate: access.mine and the deleted-entry read say what is gone.
        if (kind == "deleted")
        {
            Assert.Contains(cli.Requests, r => r.Contains("/access", StringComparison.Ordinal));
            Assert.Contains(cli.Requests, r => r.Contains("deleted=true", StringComparison.Ordinal));
        }
        else
        {
            Assert.DoesNotContain(cli.Requests, r => r.Contains("/access", StringComparison.Ordinal) || r.Contains("deleted=true", StringComparison.Ordinal));
        }
        var merged = await ReadPlanAsync(plan);
        Assert.DoesNotContain(merged["steps"]!.AsArray().OfType<JsonObject>(), s => s["move"] is not null);
        if (kind == "deleted")
        {
            Assert.DoesNotContain(merged["steps"]!.AsArray().OfType<JsonObject>(), s => (string?)s["key"] == target);
        }
        await NothingChangesAsync(cli, plan);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Export_into_a_plan_keeps_steps_of_entries_the_editor_cannot_read_and_removes_ones_known_gone(bool typeLimit)
    {
        const string mainEditor = "main-editor@example.com";
        const string typeEditor = "type-editor@example.com";
        var configuration = new Dictionary<string, string?>
        {
            [$"Aronia:Access:Grants:{mainEditor}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{mainEditor}:Site"] = "main",
            [$"Aronia:Access:Grants:{typeEditor}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{typeEditor}:Types:0"] = "landingPage",
        };
        await using var host = await SampleHost.StartAsync(configuration);
        var (admin, folder) = await SessionAsync(host);
        using var adminSession = admin;
        var docs = "  - create: docPage\n    key: docs\n    site: docs\n    locale: en\n    fields: { slug: docs, heading: Docs }\n";
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Page("child") + Page("gone") + docs
            + "  - create: author\n    key: kari\n    fields: { name: Kari }\n"));
        (await admin.RunAsync("apply", plan)).Ok();
        await ConfirmedAsync(admin, "delete", Id("gone"));

        using var editor = await TokenSessionAsync(host, typeLimit ? typeEditor : mainEditor);
        var exported = (await editor.RunAsync("export", "--into", plan)).Ok();
        var merged = await ReadPlanAsync(plan);
        var keys = merged["steps"]!.AsArray().OfType<JsonObject>().Select(s => (string?)s["key"]).ToList();
        Assert.DoesNotContain("gone", keys);
        Assert.Contains("front", keys);
        Assert.Contains("child", keys);
        Assert.Contains("docs", keys);
        Assert.Contains("kari", keys);
        var warnings = exported.Envelope["meta"]?["warnings"]?.AsArray().Select(w => (string)w!).ToList() ?? [];
        if (!typeLimit)
        {
            var warning = Assert.Single(warnings);
            Assert.Contains("/steps/3", warning, StringComparison.Ordinal);
            Assert.Contains("docs", warning, StringComparison.Ordinal);
            Assert.Contains("don't read", warning, StringComparison.Ordinal);
        }
        else
        {
            Assert.Empty(warnings);
        }
        await NothingChangesAsync(admin, plan);
    }

    [Theory]
    [InlineData("after")]
    [InlineData("before")]
    public async Task A_move_step_keeps_after_and_before_only_while_the_page_is_there(string name)
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Page("aaa") + Page("bbb") + Page("ccc") + Page("child")
            + $"  - move: {{ $key: child }}\n    parent: {{ $key: front }}\n    {name}: {{ $key: aaa }}\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        var mode = name == "after";
        // Right after aaa or right before aaa: the step says where the page is, so it stays.
        var behind = mode ? new[] { Id("aaa"), Id("child") } : new[] { Id("child"), Id("aaa") };
        Assert.Equal(behind, (await ChildrenAsync(host, Id("front"))).Where(id => id == Id("aaa") || id == Id("child")));
        var kept = (await cli.RunAsync("export", Id("child"), "--into", plan)).Ok();
        Assert.DoesNotContain("/steps/5", kept.Out, StringComparison.Ordinal);
        Assert.Contains($"{name}: {{ $key: aaa }}", await File.ReadAllTextAsync(plan, Ct), StringComparison.Ordinal);
        await NothingChangesAsync(cli, plan);

        // Moved after ccc, it is neither right after nor right before aaa: the step goes with a warning.
        await MoveAsync(cli, Id("child"), parent: Id("front"), after: Id("ccc"));
        var dropped = (await cli.RunAsync("export", Id("child"), "--into", plan)).Ok();
        Assert.Contains("/steps/5", dropped.Out, StringComparison.Ordinal);
        Assert.DoesNotContain($"{name}: {{ $key: aaa }}", await File.ReadAllTextAsync(plan, Ct), StringComparison.Ordinal);
        await NothingChangesAsync(cli, plan);
    }

    [Fact]
    public async Task A_page_given_by_id_path_and_url_is_exported_once_and_an_unknown_path_answers_as_get()
    {
        await using var host = await SampleHost.StartAsync(new Dictionary<string, string?> { ["Aronia:Sites:main:Origin"] = "https://www.example.com" });
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        const string some = "  - create: landingPage\n    key: some\n    site: main\n    parent: { $key: front }\n    fields: { slug: some-path, heading: Some }\n";
        var plan = await WriteAsync(folder, "plan.yaml", Plan(Page("front") + some));
        (await cli.RunAsync("apply", plan)).Ok();
        var url = "https://www.example.com/some-path";
        var path = "/some-path";

        async Task<List<string>> ExportedIdsAsync(params string[] args)
        {
            var output = Directory.CreateDirectory(Path.Combine(folder, Guid.NewGuid().ToString("N"))).FullName;
            (await cli.RunAsync(["export", .. args, "--with-refs", "-o", output])).Ok();
            var exported = await ReadPlanAsync(Path.Combine(output, "plan.yaml"));
            return [.. exported["steps"]!.AsArray().OfType<JsonObject>().Select(s => (string)s["id"]!)];
        }
        var expected = new[] { Id("front"), Id("some") }.Order(StringComparer.OrdinalIgnoreCase).ToList();
        Assert.Equal(expected, (await ExportedIdsAsync(Id("some"))).Order(StringComparer.OrdinalIgnoreCase).ToList());
        Assert.Equal(expected, (await ExportedIdsAsync(path)).Order(StringComparer.OrdinalIgnoreCase).ToList());
        Assert.Equal(expected, (await ExportedIdsAsync(url)).Order(StringComparer.OrdinalIgnoreCase).ToList());
        Assert.Equal(expected, (await ExportedIdsAsync(Id("some"), path, url, Id("some"))).Order(StringComparer.OrdinalIgnoreCase).ToList());

        // Into the plan: every way updates the one step the plan has.
        foreach (var by in new[] { Id("some"), path, url, Id("some") })
        {
            (await cli.RunAsync("export", by, "--with-refs", "--into", plan)).Ok();
            var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().Where(s => s["create"] is not null).ToList();
            Assert.Equal(2, steps.Count);
            Assert.Equal(1, steps.Count(s => (string?)s["key"] == "some"));
            Assert.DoesNotContain("id: /some-path", await File.ReadAllTextAsync(plan, Ct), StringComparison.Ordinal);
            await NothingChangesAsync(cli, plan);
        }

        var get = await cli.RunAsync("get", "/nowhere");
        var export = await cli.RunAsync("export", "/nowhere", "-o", Path.Combine(folder, "nowhere"));
        Assert.Equal(get.Exit, export.Exit);
        Assert.Equal((string?)get.Problem["code"], (string?)export.Problem["code"]);
        Assert.Equal((string?)get.Problem["reason"], (string?)export.Problem["reason"]);
        Assert.Equal((string?)get.Problem["message"], (string?)export.Problem["message"]);
        var into = await cli.RunAsync("export", "/nowhere", "--into", plan);
        Assert.Equal((string?)get.Problem["reason"], (string?)into.Problem["reason"]);
        Assert.Equal((string?)get.Problem["message"], (string?)into.Problem["message"]);
    }

    [Fact]
    public async Task Exporting_an_unpublished_asset_says_so_and_names_its_blob()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: image\n    key: draft\n    fields: { blob: { $blob: \"@files/dot.png\" }, alt: Draft }\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        await ConfirmedAsync(cli, "unpublish", Id("draft"));
        // Into the plan the file is already there under the same hash, so it stays and needs no warning.
        var reused = (await cli.RunAsync("export", Id("draft"), "--into", plan)).Ok();
        Assert.DoesNotContain(reused.Envelope["meta"]?["warnings"]?.AsArray().Select(w => (string)w!) ?? [], w => w.Contains("isn't published", StringComparison.Ordinal));
        var merged = await ReadPlanAsync(plan);
        var blob = merged["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["key"] == "draft")["fields"]!["blob"]!;
        Assert.Equal("@files/dot.png", (string?)blob["$blob"]);
        await NothingChangesAsync(cli, plan);

        // An export to a new folder can't reuse it, so it says why the file wasn't exported and names its blob.
        var output = Directory.CreateDirectory(Path.Combine(folder, "out")).FullName;
        var export = (await cli.RunAsync("export", Id("draft"), "-o", output)).Ok();
        var warning = Assert.Single(export.Envelope["meta"]!["warnings"]!.AsArray().Select(w => (string)w!), w => w.Contains("isn't published", StringComparison.Ordinal));
        Assert.Contains(Id("draft"), warning, StringComparison.Ordinal);
        var exportedBlob = (await ReadPlanAsync(Path.Combine(output, "plan.yaml")))["steps"]!.AsArray().OfType<JsonObject>()
            .Single(s => (string?)s["create"] == "image")["fields"]!["blob"]!;
        Assert.Equal(Sha(Convert.FromBase64String(Png)), (string?)exportedBlob["sha256"]);
        Assert.Null(exportedBlob["$blob"]);
    }

    [Fact]
    public async Task A_restricted_assets_file_that_isnt_served_says_why()
    {
        foreach (var (status, detail) in new[]
        {
            (System.Net.HttpStatusCode.Forbidden, "The actor isn't allowed to read this file."),
            (System.Net.HttpStatusCode.NotFound, "The blob 6b7fa434f92a's file is missing from the blob store."),
        })
        {
            await using var host = await SampleHost.StartAsync();
            var (cli, folder) = await SessionAsync(host);
            using var session = cli;
            var plan = await WriteAsync(folder, "plan.yaml", Plan(
                "  - create: image\n    key: closed\n    visibility: [members]\n    fields: { blob: { $blob: \"@files/dot.png\" }, alt: Closed }\n"));
            (await cli.RunAsync("apply", plan)).Ok();
            cli.WrapHandler = inner => new RefusingUploads(inner, status, detail);
            // Into the plan the file is already there under the same hash, so it stays and needs no warning.
            var reused = await cli.RunAsync("export", Id("closed"), "--into", plan);
            Assert.True(reused.Exit == 0, reused.Out + reused.Error);
            Assert.DoesNotContain(reused.Envelope["meta"]?["warnings"]?.AsArray().Select(w => (string)w!) ?? [], w => w.Contains(Id("closed"), StringComparison.Ordinal));
            var blob = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["key"] == "closed")["fields"]!["blob"]!;
            Assert.Equal("@files/dot.png", (string?)blob["$blob"]);
            await NothingChangesAsync(cli, plan);

            // An export to a new folder can't reuse it, so it says why the file wasn't exported and names its blob.
            var output = Directory.CreateDirectory(Path.Combine(folder, "out")).FullName;
            var export = await cli.RunAsync("export", Id("closed"), "-o", output);
            Assert.True(export.Exit == 0, export.Out + export.Error);
            var warning = export.Envelope["meta"]!["warnings"]!.AsArray().Select(w => (string)w!).Single(w => w.Contains(Id("closed"), StringComparison.Ordinal));
            Assert.Contains(detail, warning, StringComparison.Ordinal);
            Assert.DoesNotContain("isn't published", warning, StringComparison.Ordinal);
            var exportedBlob = (await ReadPlanAsync(Path.Combine(output, "plan.yaml")))["steps"]!.AsArray().OfType<JsonObject>()
                .Single(s => (string?)s["create"] == "image")["fields"]!["blob"]!;
            Assert.Equal(Sha(Convert.FromBase64String(Png)), (string?)exportedBlob["sha256"]);
            Assert.Null(exportedBlob["$blob"]);
        }
    }

    private sealed class RefusingUploads(HttpMessageHandler inner, System.Net.HttpStatusCode status, string detail) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath.Contains("/uploads/", StringComparison.Ordinal) == true
                && request.RequestUri.AbsolutePath.EndsWith("/file", StringComparison.Ordinal))
            {
                var problem = new JsonObject
                {
                    ["code"] = status == System.Net.HttpStatusCode.Forbidden ? "refused" : "not_found",
                    ["reason"] = status == System.Net.HttpStatusCode.Forbidden ? "missingPermission" : "asset",
                    ["detail"] = detail,
                };
                return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(problem.ToJsonString(), Encoding.UTF8, "application/json") });
            }
            return base.SendAsync(request, cancellationToken);
        }
    }

    [Fact]
    public async Task Two_values_naming_one_text_file_keep_their_own_text_and_the_second_writes_inline()
    {
        await using var host = await SampleHost.StartAsync<RichNoteModel>();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        Directory.CreateDirectory(Path.Combine(folder, "texts"));
        await File.WriteAllTextAsync(Path.Combine(folder, "texts", "shared.md"), "Original line.\n", Ct);
        var plan = Path.Combine(folder, "plan.json");
        await File.WriteAllTextAsync(plan, new JsonObject
        {
            ["version"] = 1,
            ["namespace"] = Namespace,
            ["changeset"] = new JsonObject { ["title"] = "Shared text" },
            ["publish"] = true,
            ["steps"] = new JsonArray(
                new JsonObject { ["create"] = "landingPage", ["key"] = "front", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "front", ["heading"] = "front" } },
                new JsonObject
                {
                    ["create"] = "newsPage", ["key"] = "news", ["site"] = "main", ["parent"] = new JsonObject { ["$key"] = "front" },
                    ["fields"] = new JsonObject { ["slug"] = "news", ["heading"] = "News" },
                },
                new JsonObject
                {
                    ["create"] = "siteSettings", ["key"] = "settings", ["site"] = "main",
                    ["fields"] = new JsonObject { ["newsPage"] = new JsonObject { ["$key"] = "news" } },
                },
                new JsonObject
                {
                    ["create"] = "article", ["key"] = "art", ["site"] = "main",
                    ["fields"] = new JsonObject
                    {
                        ["slug"] = "art", ["heading"] = "Art", ["publishedOn"] = "2026-01-02",
                        ["sections"] = new JsonArray(
                            new JsonObject
                            {
                                ["type"] = "quote", ["key"] = "q1",
                                ["fields"] = new JsonObject { ["text"] = "Q1", ["attribution"] = "By", ["note"] = new JsonObject { ["$markdown"] = "@texts/shared.md" } },
                            },
                            new JsonObject
                            {
                                ["type"] = "quote", ["key"] = "q2",
                                ["fields"] = new JsonObject { ["text"] = "Q2", ["attribution"] = "By", ["note"] = new JsonObject { ["$markdown"] = "@texts/shared.md" } },
                            }),
                    },
                }),
        }.ToJsonString(), Ct);
        (await cli.RunAsync("apply", plan)).Ok();

        var read = await GetAsync(cli, Id("art"));
        var sections = (JsonArray)read["fields"]!["sections"]!.DeepClone();
        var first = sections.OfType<JsonObject>().Single(s => (string?)s["key"] == "q1");
        first["fields"]!["note"] = new JsonObject
        {
            ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
            ["content"] = new JsonArray(new JsonObject
            {
                ["type"] = "paragraph",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Edited one." }),
            }),
        };
        (await cli.RunAsync("op", "entries.update", "--input", new JsonObject { ["entry"] = Id("art"), ["set"] = new JsonObject { ["sections"] = sections } }.ToJsonString())).Ok();
        await ConfirmedAsync(cli, "publish", Id("art"));

        var export = (await cli.RunAsync("export", "--into", plan)).Ok();
        var exported = JsonNode.Parse(await File.ReadAllTextAsync(plan, Ct))!;
        var exportedSections = exported["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["key"] == "art")["fields"]!["sections"]!.AsArray();
        var exportedFields = exportedSections.OfType<JsonObject>().ToDictionary(s => (string)s["key"]!, s => s["fields"]!);
        Assert.Null(exportedFields["q1"]["note"]?["$markdown"]);
        Assert.Equal("Edited one.", (string?)exportedFields["q1"]["note"]!["content"]![0]!["content"]![0]!["text"]);
        Assert.Equal("@texts/shared.md", (string?)exportedFields["q2"]["note"]!["$markdown"]);
        Assert.Equal("Original line.\n", await File.ReadAllTextAsync(Path.Combine(folder, "texts", "shared.md"), Ct));
        Assert.DoesNotContain(export.Envelope["meta"]?["warnings"]?.AsArray().Select(w => (string)w!) ?? [], w => w.Contains("shared.md", StringComparison.Ordinal));
        await NothingChangesAsync(cli, plan);
    }

    [Fact]
    public async Task Keyless_heroes_swapped_and_edited_keep_their_own_asset_values()
    {
        await using var host = await SampleHost.StartAsync<GalleryModel>();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        static JsonObject Hero(string headline, string alt, string? text = null)
        {
            var fields = new JsonObject
            {
                ["headline"] = headline,
                ["art"] = new JsonObject { ["$asset"] = "@files/dot.png", ["alt"] = alt },
            };
            if (text is not null)
            {
                fields["text"] = text;
            }
            return new JsonObject { ["type"] = "hero", ["fields"] = fields };
        }
        var plan = Path.Combine(folder, "plan.json");
        await File.WriteAllTextAsync(plan, new JsonObject
        {
            ["version"] = 1, ["namespace"] = Namespace, ["changeset"] = new JsonObject { ["title"] = "Swapped" }, ["publish"] = true,
            ["steps"] = new JsonArray(
                new JsonObject { ["create"] = "landingPage", ["key"] = "front", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "front", ["heading"] = "front" } },
                new JsonObject
                {
                    ["create"] = "newsPage", ["key"] = "news", ["site"] = "main", ["parent"] = new JsonObject { ["$key"] = "front" },
                    ["fields"] = new JsonObject { ["slug"] = "news", ["heading"] = "News" },
                },
                new JsonObject
                {
                    ["create"] = "siteSettings", ["key"] = "settings", ["site"] = "main",
                    ["fields"] = new JsonObject { ["newsPage"] = new JsonObject { ["$key"] = "news" } },
                },
                new JsonObject
                {
                    ["create"] = "article", ["key"] = "art", ["site"] = "main",
                    ["fields"] = new JsonObject
                    {
                        ["slug"] = "art", ["heading"] = "Art", ["publishedOn"] = "2026-01-02",
                        ["sections"] = new JsonArray(
                            Hero("One", "One", "Old one"),
                            Hero("Two", "Two", "Old two")),
                    },
                }),
        }.ToJsonString(), Ct);
        (await cli.RunAsync("apply", plan)).Ok();

        var read = await GetAsync(cli, Id("art"));
        var sections = (JsonArray)read["fields"]!["sections"]!.DeepClone();
        var swapped = new JsonArray(sections[1]!.DeepClone(), sections[0]!.DeepClone());
        swapped[0]!["fields"]!["text"] = "New two";
        swapped[1]!["fields"]!["text"] = "New one";
        (await cli.RunAsync("op", "entries.update", "--input", new JsonObject { ["entry"] = Id("art"), ["set"] = new JsonObject { ["sections"] = swapped } }.ToJsonString())).Ok();

        (await cli.RunAsync("export", "--into", plan)).Ok();
        var exported = JsonNode.Parse(await File.ReadAllTextAsync(plan, Ct))!;
        var exportedSections = exported["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["key"] == "art")["fields"]!["sections"]!.AsArray();
        // The image's own alt is Two (the last $asset value before the edit); swapping the sections makes the last
        // occurrence the other one, so its value is written as Two too, or applying the plan would change the image.
        Assert.Equal(["Two", "Two"], exportedSections.Select(s => (string)s!["fields"]!["art"]!["alt"]!).ToArray());
        Assert.All(exportedSections, s => Assert.Equal("@files/dot.png", (string?)s!["fields"]!["art"]!["$asset"]));
    }

    [Fact]
    public async Task An_export_with_no_edits_leaves_nested_and_top_level_rich_text_and_comments_byte_for_byte()
    {
        await using var host = await SampleHost.StartAsync<RichNoteModel>();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var steps = Page("front") + Journal + string.Join('\n', new[]
        {
            "  - create: article",
            "    key: art",
            "    site: main",
            "    fields:",
            "      slug: art",
            "      heading: Art",
            "      publishedOn: 2026-01-02",
            "      # A comment inside the step.",
            "      body: { $markdown: \"Hello _you_.\\n\\n> A quoted line\\n\\n- one\\n- two\" }",
            "      sections:",
            "        - type: quote",
            "          key: q1",
            "          fields:",
            "            text: Q1",
            "            attribution: By",
            "            note:",
            "              type: doc",
            "              attrs: { schemaVersion: 1 }",
            "              content:",
            "                - type: paragraph",
            "                  content:",
            "                    - type: text",
            "                      text: Nested JSON",
        }) + "\n";
        var plan = await WriteAsync(folder, "plan.yaml", Plan(steps));
        (await cli.RunAsync("apply", plan)).Ok();
        var before = await File.ReadAllTextAsync(plan, Ct);
        var export = (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));
        Assert.Contains("# A comment inside the step.", await File.ReadAllTextAsync(plan, Ct), StringComparison.Ordinal);
        Assert.DoesNotContain(export.Envelope["meta"]?["warnings"]?.AsArray().Select(w => (string)w!) ?? [], w => w.Contains("Comments inside", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Exporting_one_entry_keeps_its_Markdown_when_another_plan_step_makes_the_asset()
    {
        await using var host = await SampleHost.StartAsync<MarkdownGalleryModel>();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = Path.Combine(folder, "plan.json");
        await File.WriteAllTextAsync(plan, new JsonObject
        {
            ["version"] = 1, ["namespace"] = Namespace, ["changeset"] = new JsonObject { ["title"] = "Maker" }, ["publish"] = true,
            ["steps"] = new JsonArray(
                new JsonObject { ["create"] = "landingPage", ["key"] = "front", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "front", ["heading"] = "front" } },
                new JsonObject
                {
                    ["create"] = "newsPage", ["key"] = "news", ["site"] = "main", ["parent"] = new JsonObject { ["$key"] = "front" },
                    ["fields"] = new JsonObject { ["slug"] = "news", ["heading"] = "News" },
                },
                new JsonObject
                {
                    ["create"] = "siteSettings", ["key"] = "settings", ["site"] = "main",
                    ["fields"] = new JsonObject { ["newsPage"] = new JsonObject { ["$key"] = "news" } },
                },
                new JsonObject
                {
                    ["create"] = "article", ["key"] = "maker", ["site"] = "main",
                    ["fields"] = new JsonObject
                    {
                        ["slug"] = "maker", ["heading"] = "Maker", ["publishedOn"] = "2026-01-02",
                        ["hero"] = new JsonObject { ["$asset"] = "@files/dot.png", ["alt"] = "First" },
                    },
                },
                new JsonObject
                {
                    ["create"] = "article", ["key"] = "art", ["site"] = "main",
                    ["fields"] = new JsonObject
                    {
                        ["slug"] = "art", ["heading"] = "Art", ["publishedOn"] = "2026-01-02",
                        ["body"] = new JsonObject { ["$markdown"] = ":::quote{#q1 text=Q1 attribution=By}\n:::\n" },
                    },
                }),
        }.ToJsonString(), Ct);
        (await cli.RunAsync("apply", plan)).Ok();
        var assetId = (string)(await GetAsync(cli, Id("maker")))["fields"]!["hero"]!["id"]!;
        var body = (JsonObject)(await GetAsync(cli, Id("art")))["fields"]!["body"]!.DeepClone();
        foreach (var component in body["content"]!.AsArray().OfType<JsonObject>())
        {
            component["attrs"]!["fields"]!["art"] = assetId;
        }
        (await cli.RunAsync("op", "entries.update", "--input", new JsonObject { ["entry"] = Id("art"), ["set"] = new JsonObject { ["body"] = body } }.ToJsonString())).Ok();
        await ConfirmedAsync(cli, "publish", Id("art"));

        (await cli.RunAsync("export", Id("art"), "--into", plan)).Ok();
        var exported = JsonNode.Parse(await File.ReadAllTextAsync(plan, Ct))!;
        var fields = exported["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["key"] == "art")["fields"]!;
        var markdown = (string?)fields["body"]!["$markdown"];
        Assert.NotNull(markdown);
        Assert.Contains($"art={assetId}", markdown, StringComparison.Ordinal);
        await NothingChangesAsync(cli, plan);
    }

    [Fact]
    public async Task A_set_step_on_the_create_locale_keeps_the_asset_value_it_gave()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = await WriteAsync(folder, "seed.yaml", Plan(
            Page("front") + Journal
            + Article("art", """{ $asset: "@files/dot.png", alt: First }""")
            + "  - set: { $key: art }\n    fields: { hero: { $asset: \"@files/dot.png\", alt: Second } }\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        var assetId = (string)(await GetAsync(cli, Id("art")))["fields"]!["hero"]!["id"]!;
        Assert.Equal("Second", (string?)(await GetAsync(cli, assetId))["fields"]!["alt"]);

        var before = await File.ReadAllTextAsync(plan, Ct);
        (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));
        var exported = await ReadPlanAsync(plan);
        var steps = exported["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var step = steps.Single(s => (string?)s["key"] == "art");
        var setStep = steps.Single(s => s["set"] is JsonObject set && (string?)set["$key"] == "art");
        Assert.Equal("First", (string?)step["fields"]!["hero"]!["alt"]);
        Assert.Equal("@files/dot.png", (string?)step["fields"]!["hero"]!["$asset"]);
        Assert.Equal("Second", (string?)setStep["fields"]!["hero"]!["alt"]);
        var fields = (await GetAsync(cli, assetId))["fields"]!.ToJsonString();
        (await cli.RunAsync("apply", plan)).Ok();
        Assert.Equal(fields, (await GetAsync(cli, assetId))["fields"]!.ToJsonString());
    }

    private static string FidelityPlan(string model)
    {
        if (model == "gallery")
        {
            return Plan(string.Join('\n', new[]
            {
                "  # A page and the settings first.",
                "  - create: author",
                "    key: kari",
                "    fields: { name: Kari }",
                "  - create: image",
                "    key: pic",
                "    fields: { blob: { $blob: \"@files/dot.png\" }, alt: Dot }",
                "  - create: landingPage",
                "    key: front",
                "    site: main",
                "    fields: { slug: front, heading: Front }",
                "  - set: { $key: front }",
                "    locale: nb",
                "    fields: { slug: front-nb, heading: Forside }",
                "  - create: newsPage",
                "    key: news",
                "    site: main",
                "    parent: { $key: front }",
                "    fields: { slug: news, heading: News }",
                "  - create: siteSettings",
                "    key: settings",
                "    site: main",
                "    fields: { newsPage: { $key: news } }",
                "  - create: article",
                "    key: art-md",
                "    site: main",
                "    fields:",
                "      slug: art-md",
                "      heading: Art",
                "      publishedOn: 2026-01-02",
                "      # A comment inside the step.",
                "      author: { $key: kari }",
                "      summary: null",
                "      body: { $markdown: \"Hello _you_.\\n\\n> A quoted line\\n\\n- one\\n- two\" }",
                "  - create: article",
                "    key: art-file",
                "    site: main",
                "    fields:",
                "      slug: art-file",
                "      heading: File",
                "      publishedOn: 2026-01-02",
                "      body: { $markdown: \"@texts/body.md\" }",
                "  - create: article",
                "    key: art-json",
                "    site: main",
                "    fields:",
                "      slug: art-json",
                "      heading: Json",
                "      publishedOn: 2026-01-02",
                "      hero: { $asset: \"@files/dot.png\", alt: Hero }",
                "      body:",
                "        type: doc",
                "        attrs: { schemaVersion: 1 }",
                "        content:",
                "          - type: component",
                "            attrs:",
                "              key: q1",
                "              componentType: quote",
                "              fields:",
                "                text: Q1",
                "                attribution: By",
                "                art: { $asset: \"@files/dot.png\", alt: In text }",
                "  - create: article",
                "    key: art-html",
                "    site: main",
                "    fields:",
                "      slug: art-html",
                "      heading: Html",
                "      publishedOn: 2026-01-02",
                "      body: { $html: \"<p>Hello <strong>HTML</strong>.</p>\" }",
                "  - create: article",
                "    key: art-shared",
                "    site: main",
                "    fields:",
                "      slug: art-shared",
                "      heading: Shared",
                "      publishedOn: 2026-01-02",
                "      body: { $markdown: \"@texts/shared.md\" }",
                "  - create: article",
                "    key: art-shared2",
                "    site: main",
                "    fields:",
                "      slug: art-shared2",
                "      heading: Shared two",
                "      publishedOn: 2026-01-02",
                "      body: { $markdown: \"@texts/shared.md\" }",
                "  - create: landingPage",
                "    key: page-locale",
                "    site: main",
                "    parent: { $key: front }",
                "    fields: { slug: page-locale, heading: Locale, body: { $markdown: \"@texts/shared.md\" } }",
                "  - set: { $key: page-locale }",
                "    locale: nb",
                "    fields: { slug: page-locale-nb, heading: Norsk, body: { $markdown: \"@texts/shared.md\" } }",
            }) + "\n");
        }
        return Plan(string.Join('\n', new[]
        {
            "  - create: author",
            "    key: kari",
            "    fields: { name: Kari }",
            "  - create: landingPage",
            "    key: front",
            "    site: main",
            "    fields: { slug: front, heading: Front }",
            "  - set: { $key: front }",
            "    locale: nb",
            "    fields: { slug: front-nb, heading: Forside }",
            "  - create: newsPage",
            "    key: news",
            "    site: main",
            "    parent: { $key: front }",
            "    fields: { slug: news, heading: News }",
            "  - create: siteSettings",
            "    key: settings",
            "    site: main",
            "    fields: { newsPage: { $key: news } }",
            "  - create: article",
            "    key: art-nested",
            "    site: main",
            "    fields:",
            "      slug: art-nested",
            "      heading: Nested",
            "      publishedOn: 2026-01-02",
            "      summary: null",
            "      # A comment inside the step.",
            "      sections:",
            "        - type: quote",
            "          key: q1",
            "          fields:",
            "            text: Q1",
            "            attribution: By",
            "            note:",
            "              type: doc",
            "              attrs: { schemaVersion: 1 }",
            "              content:",
            "                - type: paragraph",
            "                  content:",
            "                    - type: text",
            "                      text: Nested JSON",
            "  - create: article",
            "    key: art-nested-md",
            "    site: main",
            "    fields:",
            "      slug: art-nested-md",
            "      heading: Nested file",
            "      publishedOn: 2026-01-02",
            "      body: { $markdown: \"@texts/top.md\" }",
            "      sections:",
            "        - type: quote",
            "          key: q2",
            "          fields:",
            "            text: Q2",
            "            attribution: By",
            "            note: { $markdown: \"@texts/note.md\" }",
            "  - create: article",
            "    key: art-809",
            "    site: main",
            "    fields:",
            "      slug: art-809",
            "      heading: Empty optional",
            "      publishedOn: 2026-01-02",
            "      body: { $markdown: \":::quote{#q809 text=Hello}\\n:::\\n\" }",
            "  - create: article",
            "    key: art-block",
            "    site: main",
            "    fields:",
            "      slug: art-block",
            "      heading: Block",
            "      publishedOn: 2026-01-02",
            "      body: { $markdown: \"Hello _you_.\\n\\n> A quoted line\\n\\n- one\\n- two\" }",
            "  - create: landingPage",
            "    key: page-locale",
            "    site: main",
            "    parent: { $key: front }",
            "    fields: { slug: page-locale, heading: Locale, body: { $markdown: \"@texts/shared.md\" } }",
            "  - set: { $key: page-locale }",
            "    locale: nb",
            "    fields: { slug: page-locale-nb, heading: Norsk, body: { $markdown: \"Hello _deg_.\\n\\n> Sitat\\n\\n- en\\n- to\" } }",
        }) + "\n");
    }

    private static Task<AroniaTestHost> FidelityHostAsync(string model) => model switch
    {
        "gallery" => SampleHost.StartAsync<GalleryModel>(),
        _ => SampleHost.StartAsync<RichNoteModel>(),
    };

    private static async Task<(CliSession Cli, string Folder, string Plan)> FidelitySessionAsync(AroniaTestHost host, string model)
    {
        var (cli, folder) = await SessionAsync(host);
        Directory.CreateDirectory(Path.Combine(folder, "texts"));
        await File.WriteAllTextAsync(Path.Combine(folder, "texts", "body.md"), "Body **text**.\n", Ct);
        await File.WriteAllTextAsync(Path.Combine(folder, "texts", "shared.md"), "Shared line.\n", Ct);
        await File.WriteAllTextAsync(Path.Combine(folder, "texts", "top.md"), "Top **file**.\n", Ct);
        await File.WriteAllTextAsync(Path.Combine(folder, "texts", "note.md"), "Note _file_.\n", Ct);
        var plan = Path.Combine(folder, "plan.yaml");
        await File.WriteAllTextAsync(plan, FidelityPlan(model), Ct);
        return (cli, folder, plan);
    }

    private static void AssertOnlyChanged(JsonNode? before, JsonNode? after, string path, string allowed)
    {
        if (path == allowed || path.StartsWith(allowed + "/", StringComparison.Ordinal))
        {
            return;
        }
        if (before is JsonObject bo && after is JsonObject ao)
        {
            Assert.Equal(bo.Select(p => p.Key).Order(StringComparer.Ordinal), ao.Select(p => p.Key).Order(StringComparer.Ordinal));
            foreach (var (key, value) in bo)
            {
                AssertOnlyChanged(value, ao[key], $"{path}/{key}", allowed);
            }
            return;
        }
        if (before is JsonArray ba && after is JsonArray aa)
        {
            Assert.Equal(ba.Count, aa.Count);
            for (var i = 0; i < ba.Count; i++)
            {
                AssertOnlyChanged(ba[i], aa[i], $"{path}/{i}", allowed);
            }
            return;
        }
        Assert.True(JsonNode.DeepEquals(before, after), $"changed at {path}: {before?.ToJsonString()} -> {after?.ToJsonString()}");
    }

    [Theory]
    [InlineData("gallery")]
    [InlineData("richnote")]
    public async Task Export_into_leaves_an_unchanged_plan_byte_for_byte_the_same(string model)
    {
        var host = await FidelityHostAsync(model);
        await using var _ = host;
        var (cli, folder, plan) = await FidelitySessionAsync(host, model);
        using var session = cli;
        (await cli.RunAsync("apply", plan)).Ok();
        var before = await File.ReadAllTextAsync(plan, Ct);
        var files = Directory.EnumerateFiles(Path.Combine(folder, "files"), "*").ToDictionary(f => Path.GetFileName(f), f => File.ReadAllBytes(f));
        var texts = Directory.EnumerateFiles(Path.Combine(folder, "texts"), "*").ToDictionary(f => Path.GetFileName(f), f => File.ReadAllText(f));

        var export = (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));
        foreach (var (name, bytes) in files)
        {
            Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(folder, "files", name), Ct));
        }
        foreach (var (name, text) in texts)
        {
            Assert.Equal(text, await File.ReadAllTextAsync(Path.Combine(folder, "texts", name), Ct));
        }
        Assert.DoesNotContain(export.Envelope["meta"]?["warnings"]?.AsArray().Select(w => (string)w!) ?? [], w => w.Contains("Comments inside", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("gallery", "art-md")]
    [InlineData("richnote", "art-block")]
    public async Task One_edit_changes_only_its_value_where_it_came_from_and_in_an_empty_environment(string model, string key)
    {
        var host = await FidelityHostAsync(model);
        await using var _ = host;
        var (cli, folder, plan) = await FidelitySessionAsync(host, model);
        using var session = cli;
        (await cli.RunAsync("apply", plan)).Ok();
        var beforePlan = await File.ReadAllTextAsync(plan, Ct);
        var beforeJson = Yaml.Parse(beforePlan, plan)!.AsObject();
        var stepIndex = beforeJson["steps"]!.AsArray().OfType<JsonObject>().ToList().FindIndex(s => (string?)s["key"] == key);
        Assert.True(stepIndex >= 0);
        var entryId = Id(key);
        var updated = await cli.RunAsync("op", "entries.update", "--input",
            new JsonObject { ["entry"] = entryId, ["set"] = new JsonObject { ["body"] = new JsonObject { ["$markdown"] = "Edited _value_." } } }.ToJsonString());
        updated.Ok();
        await ConfirmedAsync(cli, "publish", entryId);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var after = Yaml.Parse(await File.ReadAllTextAsync(plan, Ct), plan)!.AsObject();
        AssertOnlyChanged(beforeJson, after, "", $"/steps/{stepIndex}/fields/body");
        Assert.False(JsonNode.DeepEquals(beforeJson["steps"]![stepIndex]!["fields"]!["body"], after["steps"]![stepIndex]!["fields"]!["body"]));
        var body = (string?)after["steps"]![stepIndex]!["fields"]!["body"]!["$markdown"];
        Assert.NotNull(body);
        Assert.Contains("Edited", body, StringComparison.Ordinal);
        Assert.Contains("value", body, StringComparison.Ordinal);
        var applied = (await cli.RunAsync("apply", plan)).Ok();
        Assert.All(applied.Data!["steps"]!.AsArray(), s => Assert.True((string?)s!["outcome"] == "unchanged", applied.Out));

        var empty = await FidelityHostAsync(model);
        await using var emptyUsing = empty;
        var (to, _) = await SessionAsync(empty);
        using var toSession = to;
        (await to.RunAsync("apply", plan)).Ok();
        foreach (var step in after["steps"]!.AsArray().OfType<JsonObject>())
        {
            if (step["create"] is not null)
            {
                var id = (string?)step["key"] is { } createKey ? Id(createKey) : (string)step["id"]!;
                Assert.Equal((await GetAsync(cli, id))["fields"]!.ToJsonString(), (await GetAsync(to, id))["fields"]!.ToJsonString());
            }
        }
        foreach (var step in after["steps"]!.AsArray().OfType<JsonObject>())
        {
            if (step["set"] is not null && (string?)step["set"]!["$key"] is { } setKey && (string?)step["locale"] is { } locale)
            {
                var id = Id(setKey);
                var fromFields = (await cli.RunAsync("get", id, "--locale", locale, "--full")).Ok().Data!["fields"]!.ToJsonString();
                var toFields = (await to.RunAsync("get", id, "--locale", locale, "--full")).Ok().Data!["fields"]!.ToJsonString();
                Assert.Equal(fromFields, toFields);
            }
        }
    }

    [Fact]
    public async Task Two_top_level_values_naming_one_text_file_keep_it_and_write_the_second_inline()
    {
        var host = await SampleHost.StartAsync();
        await using var _ = host;
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        Directory.CreateDirectory(Path.Combine(folder, "texts"));
        await File.WriteAllTextAsync(Path.Combine(folder, "texts", "shared.md"), "Original line.\n", Ct);
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + "  - create: article\n    key: one\n    site: main\n    fields: { slug: one, heading: One, publishedOn: 2026-01-02, body: { $markdown: \"@texts/shared.md\" } }\n"
            + "  - create: article\n    key: two\n    site: main\n    fields: { slug: two, heading: Two, publishedOn: 2026-01-02, body: { $markdown: \"@texts/shared.md\" } }\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        var updated = await cli.RunAsync("op", "entries.update", "--input",
            new JsonObject { ["entry"] = Id("one"), ["set"] = new JsonObject { ["body"] = new JsonObject { ["$markdown"] = "Edited first." } } }.ToJsonString());
        updated.Ok();
        await ConfirmedAsync(cli, "publish", Id("one"));

        var export = (await cli.RunAsync("export", "--into", plan)).Ok();
        var after = await ReadPlanAsync(plan);
        var steps = after["steps"]!.AsArray().OfType<JsonObject>().Where(s => (string?)s["create"] == "article").ToDictionary(s => (string)s["key"]!, s => s["fields"]!);
        Assert.Equal("@texts/shared.md", (string?)steps["one"]["body"]!["$markdown"]);
        var inline = (string?)steps["two"]["body"]!["$markdown"];
        Assert.NotNull(inline);
        Assert.Contains("Original line.", inline, StringComparison.Ordinal);
        Assert.Equal("Edited first.\n", await File.ReadAllTextAsync(Path.Combine(folder, "texts", "shared.md"), Ct));
        Assert.Contains(export.Envelope["meta"]!["warnings"]!.AsArray().Select(w => (string)w!), w => w.Contains("shared.md", StringComparison.Ordinal) && w.Contains("inline", StringComparison.Ordinal));
        await NothingChangesAsync(cli, plan);
    }

    [Fact]
    public async Task A_top_level_value_sharing_a_text_file_with_a_nested_value_keeps_it_unchanged_and_writes_inline_when_changed()
    {
        await using var host = await SampleHost.StartAsync<RichNoteModel>();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        Directory.CreateDirectory(Path.Combine(folder, "texts"));
        var shared = Path.Combine(folder, "texts", "shared.md");
        await File.WriteAllTextAsync(shared, "Original line.\n", Ct);
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + "  - create: article\n    key: art\n    site: main\n    fields:\n"
            + "      slug: art\n      heading: Art\n      publishedOn: 2026-01-02\n"
            + "      body: { $markdown: \"@texts/shared.md\" }\n"
            + "      sections:\n        - type: quote\n          key: q1\n          fields:\n"
            + "            text: Q1\n            attribution: By\n            note: { $markdown: \"@texts/shared.md\" }\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        var before = await File.ReadAllTextAsync(plan, Ct);

        var unchanged = (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));
        Assert.Equal("Original line.\n", await File.ReadAllTextAsync(shared, Ct));
        Assert.DoesNotContain(unchanged.Envelope["meta"]?["warnings"]?.AsArray().Select(w => (string)w!) ?? [], w => w.Contains("shared.md", StringComparison.Ordinal));
        await NothingChangesAsync(cli, plan);

        (await cli.RunAsync("op", "entries.update", "--input",
            new JsonObject { ["entry"] = Id("art"), ["set"] = new JsonObject { ["body"] = new JsonObject { ["$markdown"] = "Edited first." } } }.ToJsonString())).Ok();
        await ConfirmedAsync(cli, "publish", Id("art"));

        var changed = (await cli.RunAsync("export", "--into", plan)).Ok();
        var fields = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["key"] == "art")["fields"]!;
        var inline = (string?)fields["body"]!["$markdown"];
        Assert.NotNull(inline);
        Assert.Contains("Edited first.", inline, StringComparison.Ordinal);
        var quote = fields["sections"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["key"] == "q1");
        Assert.Equal("@texts/shared.md", (string?)quote["fields"]!["note"]!["$markdown"]);
        Assert.Equal("Original line.\n", await File.ReadAllTextAsync(shared, Ct));
        var warnings = changed.Envelope["meta"]?["warnings"]?.AsArray().Select(w => (string)w!).ToList() ?? [];
        Assert.Single(warnings, w => w.Contains("shared.md", StringComparison.Ordinal) && w.Contains("inline", StringComparison.Ordinal));
        await NothingChangesAsync(cli, plan);
    }

    [Fact]
    public async Task A_top_level_value_sharing_a_text_file_with_an_unexported_entry_keeps_it_unchanged_and_writes_inline_when_changed()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        Directory.CreateDirectory(Path.Combine(folder, "texts"));
        var shared = Path.Combine(folder, "texts", "shared.md");
        await File.WriteAllTextAsync(shared, "Original line.\n", Ct);
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + "  - create: article\n    key: one\n    site: main\n    fields: { slug: one, heading: One, publishedOn: 2026-01-02, body: { $markdown: \"@texts/shared.md\" } }\n"
            + "  - create: article\n    key: two\n    site: main\n    fields: { slug: two, heading: Two, publishedOn: 2026-01-02, body: { $markdown: \"@texts/shared.md\" } }\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        var before = await File.ReadAllTextAsync(plan, Ct);

        var unchanged = (await cli.RunAsync("export", Id("one"), "--into", plan)).Ok();
        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));
        Assert.Equal("Original line.\n", await File.ReadAllTextAsync(shared, Ct));
        Assert.DoesNotContain(unchanged.Envelope["meta"]?["warnings"]?.AsArray().Select(w => (string)w!) ?? [], w => w.Contains("shared.md", StringComparison.Ordinal));

        (await cli.RunAsync("op", "entries.update", "--input",
            new JsonObject { ["entry"] = Id("one"), ["set"] = new JsonObject { ["body"] = new JsonObject { ["$markdown"] = "Edited first." } } }.ToJsonString())).Ok();
        await ConfirmedAsync(cli, "publish", Id("one"));

        var changed = (await cli.RunAsync("export", Id("one"), "--into", plan)).Ok();
        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().Where(s => (string?)s["create"] == "article").ToDictionary(s => (string)s["key"]!, s => s["fields"]!);
        var inline = (string?)steps["one"]["body"]!["$markdown"];
        Assert.NotNull(inline);
        Assert.Contains("Edited first.", inline, StringComparison.Ordinal);
        Assert.Equal("@texts/shared.md", (string?)steps["two"]["body"]!["$markdown"]);
        Assert.Equal("Original line.\n", await File.ReadAllTextAsync(shared, Ct));
        var warnings = changed.Envelope["meta"]?["warnings"]?.AsArray().Select(w => (string)w!).ToList() ?? [];
        Assert.Single(warnings, w => w.Contains("shared.md", StringComparison.Ordinal) && w.Contains("inline", StringComparison.Ordinal));
        await NothingChangesAsync(cli, plan);
    }

    [Fact]
    public async Task A_refused_read_late_in_an_export_leaves_the_plan_and_its_text_files_as_they_were()
    {
        var host = await SampleHost.StartAsync();
        await using var _ = host;
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        Directory.CreateDirectory(Path.Combine(folder, "texts"));
        await File.WriteAllTextAsync(Path.Combine(folder, "texts", "body.md"), "Original body.\n", Ct);
        (await cli.RunAsync("apply", await WriteAsync(folder, "seed.yaml", Plan(Page("front") + Page("old"))))).Ok();
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Page("old") + Page("child", parent: "old") + Journal
            + "  - create: article\n    key: art\n    site: main\n    fields: { slug: art, heading: Art, publishedOn: 2026-01-02, body: { $markdown: \"@texts/body.md\" } }\n"
            + "  - move: { $key: child }\n    parent: { path: /old, locale: en }\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        var updated = await cli.RunAsync("op", "entries.update", "--input",
            new JsonObject { ["entry"] = Id("art"), ["set"] = new JsonObject { ["body"] = new JsonObject { ["$markdown"] = "Changed body." } } }.ToJsonString());
        updated.Ok();
        await ConfirmedAsync(cli, "publish", Id("art"));
        var beforePlan = await File.ReadAllTextAsync(plan, Ct);
        cli.WrapHandler = inner => new RefusingAliasReads(inner);

        var refused = await cli.RunAsync("export", "--into", plan);

        Assert.NotEqual(0, refused.Exit);
        Assert.Equal(beforePlan, await File.ReadAllTextAsync(plan, Ct));
        Assert.Equal("Original body.\n", await File.ReadAllTextAsync(Path.Combine(folder, "texts", "body.md"), Ct));
    }

    [Theory]
    [InlineData("inline")]
    [InlineData("file")]
    [InlineData("html")]
    [InlineData("component")]
    [InlineData("localized")]
    public async Task Rich_text_with_unsupported_constructs_keeps_the_plans_text_when_the_value_is_unchanged(string form)
    {
        await using var source = await SampleHost.StartAsync<RichNoteModel>();
        await using var target = await SampleHost.StartAsync<RichNoteModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        Directory.CreateDirectory(Path.Combine(folder, "texts"));
        const string Text = "Hello ![alt text](https://example.com/a.png) and <b>raw</b>.";
        await File.WriteAllTextAsync(Path.Combine(folder, "texts", "body.md"), Text + "\n", Ct);
        var body = form switch
        {
            "file" => "{ $markdown: \"@texts/body.md\" }",
            "html" => """{ $html: "<p>Hello <span>raw</span> <img src='https://example.com/a.png' alt='pic'></p>" }""",
            "component" => "{ $markdown: \":::quote{#q1 text=Q1}\\n" + Text + "\\n:::\\n\" }",
            _ => "{ $markdown: \"" + Text + "\" }",
        };
        var steps = form == "localized"
            ? "  - create: landingPage\n    key: art\n    site: main\n    fields: { slug: art, heading: Art, body: { $markdown: \"" + Text + "\" } }\n"
                + "  - set: { $key: art }\n    locale: nb\n    fields: { slug: art-nb, heading: Art nb, body: { $markdown: \"" + Text + "\" } }\n"
            : Page("front") + Journal
                + "  - create: article\n    key: art\n    site: main\n    fields: { slug: art, heading: Art, publishedOn: 2026-01-02, body: " + body + " }\n";
        var plan = await WriteAsync(folder, "plan.yaml", Plan(steps));
        await ApplyAndPublishAsync(cli, plan);
        var before = await File.ReadAllTextAsync(plan, Ct);
        var beforeText = await File.ReadAllTextAsync(Path.Combine(folder, "texts", "body.md"), Ct);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));
        Assert.Equal(beforeText, await File.ReadAllTextAsync(Path.Combine(folder, "texts", "body.md"), Ct));
        await NothingChangesAsync(cli, plan);
        var (to, _) = await SessionAsync(target);
        using var toSession = to;
        await ApplyAndPublishAsync(to, plan);
        Assert.Equal((await GetAsync(cli, Id("art")))["fields"]!.ToJsonString(), (await GetAsync(to, Id("art")))["fields"]!.ToJsonString());
        if (form == "localized")
        {
            var from = (await cli.RunAsync("get", Id("art"), "--locale", "nb", "--full")).Ok().Data!;
            var copied = (await to.RunAsync("get", Id("art"), "--locale", "nb", "--full")).Ok().Data!;
            Assert.Equal(from["fields"]!.ToJsonString(), copied["fields"]!.ToJsonString());
        }
    }

    [Theory]
    [InlineData("inline")]
    [InlineData("file")]
    [InlineData("html")]
    [InlineData("plain")]
    [InlineData("bold")]
    [InlineData("link-title")]
    [InlineData("component")]
    public async Task Rich_text_with_preview_marks_keeps_the_plans_text_byte_for_byte(string form)
    {
        await using var source = await SampleHost.StartAsync<RichNoteModel>();
        await using var target = await SampleHost.StartAsync<RichNoteModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var mark = Aronia.Content.Stega.Encode("00000000-0000-0000-0000-000000000001:en:body");
        string Marked(string text) => text + mark;
        Directory.CreateDirectory(Path.Combine(folder, "texts"));
        var fileText = $"Hello {Marked("world")}\n";
        await File.WriteAllTextAsync(Path.Combine(folder, "texts", "body.md"), fileText, Ct);
        var body = form switch
        {
            "inline" => new JsonObject { ["$markdown"] = $"Hello {Marked("world")}" },
            "file" => new JsonObject { ["$markdown"] = "@texts/body.md" },
            "html" => new JsonObject { ["$html"] = $"<p>Hello {Marked("world")}</p>" },
            "plain" => new JsonObject
            {
                ["type"] = "doc",
                ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
                ["content"] = new JsonArray(new JsonObject
                {
                    ["type"] = "paragraph",
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = $"Hello {Marked("world")}" }),
                }),
            },
            "bold" => new JsonObject { ["$markdown"] = $"Hello **{Marked("bold")}** and **bold**{mark}" },
            "link-title" => new JsonObject { ["$markdown"] = $"[text](https://example.org \"title{mark}\")" },
            "component" => new JsonObject { ["$markdown"] = $":::quote{{#q1 text=\"Hello {Marked("note")}\"}}\nHello {Marked("body")}\n:::" },
            _ => throw new ArgumentOutOfRangeException(nameof(form)),
        };
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + "  - create: article\n    key: art\n    site: main\n    fields: { slug: art, heading: Art, publishedOn: 2026-01-02, body: " + body.ToJsonString() + " }\n"));
        await ApplyAndPublishAsync(cli, plan);
        var before = await File.ReadAllTextAsync(plan, Ct);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));
        Assert.Equal(fileText, await File.ReadAllTextAsync(Path.Combine(folder, "texts", "body.md"), Ct));
        await NothingChangesAsync(cli, plan);
        var (to, _) = await SessionAsync(target);
        using var toSession = to;
        await ApplyAndPublishAsync(to, plan);
        Assert.Equal((await GetAsync(cli, Id("art")))["fields"]!.ToJsonString(), (await GetAsync(to, Id("art")))["fields"]!.ToJsonString());
    }

    private sealed class RefusingAliasReads(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            const string entries = "/api/authoring/v1/entries/";
            var at = request.Method == HttpMethod.Get && request.RequestUri is { } uri ? uri.AbsolutePath.IndexOf(entries, StringComparison.Ordinal) : -1;
            if (at >= 0)
            {
                var segment = request.RequestUri!.AbsolutePath[(at + entries.Length)..].Split('/')[0];
                if (!Guid.TryParse(Uri.UnescapeDataString(segment), out _))
                {
                    var problem = new System.Text.Json.Nodes.JsonObject
                    {
                        ["code"] = "refused",
                        ["reason"] = "missingPermission",
                        ["detail"] = "Refused for the test.",
                    };
                    return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden) { Content = new StringContent(problem.ToJsonString(), Encoding.UTF8, "application/json") });
                }
            }
            return base.SendAsync(request, cancellationToken);
        }
    }

    [Fact]
    public async Task Random_keyless_asset_items_keep_their_values_through_an_export_and_apply()
    {
        await using var host = await SampleHost.StartAsync<GalleryModel>();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        await File.WriteAllBytesAsync(Path.Combine(folder, "files", "two.png"), Convert.FromBase64String(Png2), Ct);
        var random = new Random(803);
        for (var round = 0; round < 4; round++)
        {
            var steps = Plan(string.Join('\n', new[]
            {
                "  - create: landingPage",
                "    key: front",
                "    site: main",
                "    fields: { slug: front, heading: Front }",
                "  - create: newsPage",
                "    key: news",
                "    site: main",
                "    parent: { $key: front }",
                "    fields: { slug: news, heading: News }",
                "  - create: siteSettings",
                "    key: settings",
                "    site: main",
                "    fields: { newsPage: { $key: news } }",
                "  - create: article",
                $"    key: art{round}",
                "    site: main",
                "    fields:",
                $"      slug: art{round}",
                "      heading: Art",
                "      publishedOn: 2026-01-02",
                "      sections:",
                "        - type: hero",
                "          fields: { headline: One, text: T1, art: { $asset: \"@files/dot.png\", alt: Dot } }",
                "        - type: hero",
                "          fields: { headline: Two, text: T2, art: { $asset: \"@files/two.png\", alt: Two } }",
            }) + "\n");
            var plan = await WriteAsync(folder, $"random-{round}.yaml", steps);
            (await cli.RunAsync("apply", plan)).Ok();
            var art = Id($"art{round}");
            var read = await GetAsync(cli, art);
            var sections = (JsonArray)read["fields"]!["sections"]!.DeepClone();
            var action = random.Next(4);
            if (action == 0 && sections.Count > 1)
            {
                sections = new JsonArray(sections[1]!.DeepClone(), sections[0]!.DeepClone());
            }
            else if (action == 1 && sections.Count > 1)
            {
                sections.RemoveAt(random.Next(sections.Count));
            }
            else if (action == 2)
            {
                var clone = (JsonObject)sections[random.Next(sections.Count)]!.DeepClone();
                clone.Remove("key");
                clone["fields"]!["headline"] = $"New {round}";
                clone["fields"]!["text"] = $"Text {round}";
                sections.Insert(random.Next(sections.Count + 1), clone);
            }
            var edit = (JsonObject)sections[random.Next(sections.Count)]!;
            edit["fields"]!["headline"] = $"Edited {round}";
            edit["fields"]!["text"] = $"Changed {round}";
            (await cli.RunAsync("op", "entries.update", "--input",
                new JsonObject { ["entry"] = art, ["set"] = new JsonObject { ["sections"] = sections } }.ToJsonString())).Ok();
            await ConfirmedAsync(cli, "publish", art);

            (await cli.RunAsync("export", "--into", plan)).Ok();
            var exported = await ReadPlanAsync(plan);
            var exportedSections = exported["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["key"] == $"art{round}")["fields"]!["sections"]!.AsArray();
            Assert.All(exportedSections, s =>
            {
                var artValue = s!["fields"]!["art"]!;
                Assert.Equal((string?)artValue["$asset"] == "@files/two.png" ? "Two" : "Dot", (string?)artValue["alt"]);
            });
            var dotId = AssetId(Convert.FromBase64String(Png));
            var twoId = AssetId(Convert.FromBase64String(Png2));
            var beforeArticle = (await GetAsync(cli, art))["fields"]!.ToJsonString();
            var beforeAssets = new[] { (await GetAsync(cli, dotId))["fields"]!.ToJsonString(), (await GetAsync(cli, twoId))["fields"]!.ToJsonString() };
            await NothingChangesAsync(cli, plan);
            Assert.Equal(beforeArticle, (await GetAsync(cli, art))["fields"]!.ToJsonString());
            Assert.Equal(string.Join('|', beforeAssets), string.Join('|', (await GetAsync(cli, dotId))["fields"]!.ToJsonString(), (await GetAsync(cli, twoId))["fields"]!.ToJsonString()));
        }
    }

    [Fact]
    public async Task An_edited_Markdown_field_with_a_component_empty_optional_field_stays_Markdown()
    {
        await using var host = await SampleHost.StartAsync<MarkdownGalleryModel>();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = Path.Combine(folder, "plan.json");
        await File.WriteAllTextAsync(plan, new JsonObject
        {
            ["version"] = 1, ["namespace"] = Namespace, ["changeset"] = new JsonObject { ["title"] = "Optional" }, ["publish"] = true,
            ["steps"] = new JsonArray(
                new JsonObject { ["create"] = "landingPage", ["key"] = "front", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "front", ["heading"] = "front" } },
                new JsonObject
                {
                    ["create"] = "newsPage", ["key"] = "news", ["site"] = "main", ["parent"] = new JsonObject { ["$key"] = "front" },
                    ["fields"] = new JsonObject { ["slug"] = "news", ["heading"] = "News" },
                },
                new JsonObject
                {
                    ["create"] = "siteSettings", ["key"] = "settings", ["site"] = "main",
                    ["fields"] = new JsonObject { ["newsPage"] = new JsonObject { ["$key"] = "news" } },
                },
                new JsonObject
                {
                    ["create"] = "article", ["key"] = "art", ["site"] = "main",
                    ["fields"] = new JsonObject
                    {
                        ["slug"] = "art", ["heading"] = "Art", ["publishedOn"] = "2026-01-02",
                        ["body"] = new JsonObject { ["$markdown"] = ":::quote{text=Hello}\n:::\n" },
                    },
                }),
        }.ToJsonString(), Ct);
        (await cli.RunAsync("apply", plan)).Ok();
        var body = (JsonObject)(await GetAsync(cli, Id("art")))["fields"]!["body"]!.DeepClone();
        body["content"]!.AsArray()[0]!["attrs"]!["fields"]!["text"] = "Changed";
        (await cli.RunAsync("op", "entries.update", "--input", new JsonObject { ["entry"] = Id("art"), ["set"] = new JsonObject { ["body"] = body } }.ToJsonString())).Ok();
        await ConfirmedAsync(cli, "publish", Id("art"));

        (await cli.RunAsync("export", "--into", plan)).Ok();
        var fields = JsonNode.Parse(await File.ReadAllTextAsync(plan, Ct))!["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["key"] == "art")["fields"]!;
        var markdown = (string?)fields["body"]!["$markdown"];
        Assert.NotNull(markdown);
        Assert.Contains("text=Changed", markdown, StringComparison.Ordinal);
        Assert.Null(fields["body"]!["type"]);
        await NothingChangesAsync(cli, plan);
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

    [Fact]
    public async Task A_link_that_changes_kind_leaves_out_the_old_kinds_keys_and_applies_again()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + "  - create: article\n    key: art\n    site: main\n    fields: { slug: art, heading: Art, publishedOn: 2026-01-02 }\n"
            + "  - create: menu\n    key: menu\n    site: main\n    fields:\n      key: main\n      items:\n"
            + "        - type: menuItem\n          key: m1\n          fields: { label: In, link: { kind: internal, ref: { $key: art } } }\n"
            + "        - type: menuItem\n          key: m2\n          fields: { label: Out, link: { kind: external, href: \"https://example.com\" } }\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        var read = await GetAsync(cli, Id("menu"));
        var items = (JsonArray)read["fields"]!["items"]!.DeepClone();
        var m1 = items.OfType<JsonObject>().Single(i => (string?)i["key"] == "m1");
        m1["fields"]!["link"] = new JsonObject { ["kind"] = "external", ["href"] = "https://example.org" };
        var m2 = items.OfType<JsonObject>().Single(i => (string?)i["key"] == "m2");
        m2["fields"]!["link"] = new JsonObject { ["kind"] = "internal", ["ref"] = Id("art") };
        (await cli.RunAsync("op", "entries.update", "--input",
            new JsonObject { ["entry"] = Id("menu"), ["set"] = new JsonObject { ["items"] = items } }.ToJsonString())).Ok();
        await ConfirmedAsync(cli, "publish", Id("menu"));

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var fields = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["key"] == "menu")["fields"]!;
        var links = fields["items"]!.AsArray().OfType<JsonObject>().ToDictionary(i => (string)i["key"]!, i => i["fields"]!["link"]!.AsObject());
        Assert.Equal("external", (string?)links["m1"]["kind"]);
        Assert.Equal("https://example.org", (string?)links["m1"]["href"]);
        Assert.False(links["m1"].ContainsKey("ref"));
        Assert.Equal("internal", (string?)links["m2"]["kind"]);
        Assert.Equal("art", (string?)links["m2"]["ref"]!["$key"]);
        Assert.False(links["m2"].ContainsKey("href"));
        await NothingChangesAsync(cli, plan);
    }

    [Fact]
    public async Task A_link_apply_refuses_is_replaced_with_the_hosts()
    {
        await using var host = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var seed = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: landingPage\n    key: front\n    site: docs\n    fields:\n"
            + "      slug: front\n      heading: Front\n      publishedOn: 2026-01-01\n"
            + "      links:\n        - fields: { label: One, target: { kind: external, href: \"https://example.com/a\" } }\n"
            + "      content: { type: doc, attrs: { schemaVersion: 1 }, content: [ { type: component, attrs: { key: c1, componentType: hero, fields: { headline: Headline, callToAction: { kind: external, href: \"https://example.com/a\" } } } } ] }\n"
            + "      teaser: { $markdown: \"[Link](https://example.com/a)\" }\n"));
        await ApplyAndPublishAsync(cli, seed);

        // A locale where an external link takes none, and a url where rich text takes none.
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: landingPage\n    key: front\n    site: docs\n    fields:\n"
            + "      slug: front\n      heading: Front\n      publishedOn: 2026-01-01\n"
            + "      links:\n        - fields: { label: One, target: { kind: external, href: \"https://example.com/a\", locale: nb } }\n"
            + "      content: { type: doc, attrs: { schemaVersion: 1 }, content: [ { type: component, attrs: { key: c1, componentType: hero, fields: { headline: Headline, callToAction: { kind: external, href: \"https://example.com/a\", locale: nb } } } } ] }\n"
            + "      teaser: { type: doc, attrs: { schemaVersion: 1 }, content: [ { type: paragraph, content: [ { type: text, text: Link, marks: [ { type: link, attrs: { kind: external, href: \"https://example.com/a\", url: \"https://example.com/a\", title: null } } ] } ] } ] }\n"));
        var applied = await cli.RunAsync("apply", plan, "--dry-run");
        Assert.NotEqual(0, applied.Exit);
        Assert.Equal("fieldInvalid", (string?)applied.Problem["reason"]);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var yaml = await File.ReadAllTextAsync(plan, Ct);
        Assert.DoesNotContain("locale", yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("url", yaml, StringComparison.Ordinal);
        await NothingChangesAsync(cli, plan);
    }

    /// <summary>The sample model with a reference field on its hero component.</summary>
    private sealed class HeroAuthorModel : IContentModel
    {
        private const string Hash = "sha256:heroauthor00000000000000000000";

        public static ContentModel Model { get; } = Make();

        private static ContentModel Make()
        {
            var manifest = JsonNode.Parse(Aronia.TestModel.TestModel.Model.ManifestJson)!.AsObject();
            var hero = manifest["types"]!.AsArray().Single(t => (string)t!["key"]! == "hero")!;
            hero["fields"]!.AsArray().Add(new JsonObject
            {
                ["key"] = "by", ["kind"] = "ref", ["format"] = null, ["required"] = false, ["nullable"] = true, ["localized"] = false,
                ["default"] = null, ["constraints"] = new JsonObject(), ["builtIn"] = false, ["targets"] = new JsonArray("author"),
            });
            manifest["hash"] = Hash;
            return new ContentModel(manifest.ToJsonString(), Hash, Aronia.TestModel.TestModel.Model.Types, Aronia.TestModel.TestModel.Model.Sites);
        }
    }

    [Fact]
    public async Task A_reference_apply_refuses_is_replaced_with_the_hosts_and_the_plan_applies_again()
    {
        await using var host = await SampleHost.StartAsync<HeroAuthorModel>();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        static string ArticleFields(string author, string tags, string related, string link, string bodyRef, string by, string sharedRef, string kept) =>
            "  - create: article\n    key: art\n    site: main\n    parent: { $key: front }\n    fields:\n"
            + "      slug: art\n      heading: Art\n      publishedOn: 2026-01-02\n"
            + $"      author: {author}\n"
            + $"      tags: {tags}\n"
            + $"      related: {related}\n"
            + $"      callToAction: {{ kind: internal, ref: {link} }}\n"
            + "      body: { type: doc, attrs: { schemaVersion: 1 }, content: [ { type: paragraph, content: [ { type: text, text: Kari, marks: [ { type: link, attrs: { kind: internal, ref: "
            + bodyRef + " } } ] } ] } ] }\n"
            + "      sections:\n"
            + $"        - type: hero\n          key: h1\n          fields: {{ headline: Inline, by: {by} }}\n"
            + $"        - type: hero\n          key: h2\n          sys: {{ ref: {sharedRef} }}\n"
            + $"        - type: hero\n          key: h3\n          fields: {{ headline: Kept, by: {kept} }}\n";
        const string Front = "  - create: landingPage\n    key: front\n    site: main\n    fields: { slug: front, heading: Front, publishedOn: 2026-01-01 }\n";
        var seed = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: author\n    key: kari\n    fields: { name: Kari }\n"
            + "  - create: tag\n    key: t1\n    fields: { label: One }\n"
            + Front
            + "  - create: hero\n    key: shared-hero\n    fields: { headline: Shared }\n"
            + ArticleFields("{ $key: kari }", "[ { $key: t1 } ]", "{ $key: front }", "{ $key: kari }", "{ $key: kari }", "{ $key: kari }", "{ $key: shared-hero }", "{ $key: kari }")));
        await ApplyAndPublishAsync(cli, seed);

        var frontId = Id("front");
        var kariId = Id("kari");
        var sharedHeroId = Id("shared-hero");
        var kariIdWithoutHyphens = kariId.Replace("-", "");
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: author\n    key: kari\n    fields: { name: Kari }\n"
            + "  - create: tag\n    key: t1\n    fields: { label: One }\n"
            + Front
            + "  - create: hero\n    key: shared-hero\n    fields: { headline: Shared }\n"
            + ArticleFields($"{{ $key: kari, type: wrong }}", "[ { $key: t1, id: null } ]",
                $"{{ id: {frontId}, type: landingPage }}", $"{{ id: {kariIdWithoutHyphens}, type: wrong }}",
                $"{{ id: {kariId}, type: wrong }}", $"{{ id: {kariId}, type: wrong }}", $"{{ id: {sharedHeroId}, type: wrong }}",
                "{ $key: kari, id: null }")));
        var refused = await cli.RunAsync("apply", plan, "--dry-run");
        Assert.NotEqual(0, refused.Exit);

        var export = (await cli.RunAsync("export", "--into", plan)).Ok();

        var warnings = export.Envelope["meta"]?["warnings"]?.AsArray().Select(w => (string)w!).ToList() ?? [];
        Assert.Empty(warnings);
        var fields = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["key"] == "art")["fields"]!;
        Assert.True(JsonNode.DeepEquals(new JsonObject { ["$key"] = "kari" }, fields["author"]), fields["author"]?.ToJsonString());
        Assert.True(JsonNode.DeepEquals(new JsonObject { ["$key"] = "t1" }, fields["tags"]![0]), fields["tags"]?.ToJsonString());
        Assert.True(JsonNode.DeepEquals(new JsonObject { ["id"] = Id("front"), ["type"] = "landingPage" }, fields["related"]), fields["related"]?.ToJsonString());
        Assert.True(JsonNode.DeepEquals(new JsonObject { ["$key"] = "kari" }, fields["callToAction"]!["ref"]), fields["callToAction"]?.ToJsonString());
        var body = fields["body"]!;
        if (body is JsonObject markdown && markdown.ContainsKey("$markdown"))
        {
            Assert.Equal("[Kari](aronia:$kari)", (string?)markdown["$markdown"]);
        }
        else
        {
            Assert.True(JsonNode.DeepEquals(new JsonObject { ["$key"] = "kari" }, body["content"]![0]!["content"]![0]!["marks"]![0]!["attrs"]!["ref"]),
                body.ToJsonString());
        }
        var sections = fields["sections"]!.AsArray().OfType<JsonObject>().ToDictionary(s => (string)s["key"]!, s => s);
        Assert.True(JsonNode.DeepEquals(new JsonObject { ["$key"] = "kari" }, sections["h1"]["fields"]!["by"]), sections["h1"].ToJsonString());
        Assert.True(JsonNode.DeepEquals(new JsonObject { ["$key"] = "shared-hero" }, sections["h2"]["sys"]!["ref"]), sections["h2"].ToJsonString());
        Assert.True(JsonNode.DeepEquals(new JsonObject { ["$key"] = "kari" }, sections["h3"]["fields"]!["by"]), sections["h3"].ToJsonString());

        (await cli.RunAsync("apply", plan, "--dry-run")).Ok();
        await NothingChangesAsync(cli, plan);
    }

    [Fact]
    public async Task A_refused_reference_to_a_target_outside_the_plan_is_replaced_from_the_hosts_stub()
    {
        await using var host = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        const string Front = "  - create: landingPage\n    key: front\n    site: main\n    fields: { slug: front, heading: Front, publishedOn: 2026-01-01 }\n";
        var seed = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: author\n    key: kari\n    fields: { name: Kari }\n"
            + "  - create: hero\n    key: shared-hero\n    fields: { headline: Shared }\n"
            + Front
            + "  - create: article\n    key: art\n    site: main\n    parent: { $key: front }\n    fields:\n"
            + "      slug: art\n      heading: Art\n      publishedOn: 2026-01-02\n"
            + "      author: { $key: kari }\n"
            + "      related: { $key: front }\n"
            + "      callToAction: { kind: internal, ref: { $key: kari } }\n"
            + "      sections: [ { type: hero, key: h2, sys: { ref: { $key: shared-hero } } } ]\n"));
        await ApplyAndPublishAsync(cli, seed);

        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: article\n    key: art\n    site: main\n    parent: { id: " + Id("front") + " }\n    fields:\n"
            + "      slug: art\n      heading: Art\n      publishedOn: 2026-01-02\n"
            + $"      author: {{ id: {Id("kari")}, type: wrong }}\n"
            + $"      related: {{ id: {Id("front")}, type: article }}\n"
            + $"      callToAction: {{ kind: internal, ref: {{ id: {Id("kari")}, type: wrong }} }}\n"
            + $"      sections: [ {{ type: hero, key: h2, sys: {{ ref: {{ id: {Id("shared-hero")}, type: wrong }} }} }} ]\n"));
        var refused = await cli.RunAsync("apply", plan, "--dry-run");
        Assert.NotEqual(0, refused.Exit);

        var export = await cli.RunAsync("export", Id("art"), "--into", plan);
        export.Ok();

        var fields = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["key"] == "art")["fields"]!;
        Assert.Equal(Id("kari"), (string?)fields["author"]);
        Assert.Equal(Id("front"), (string?)fields["related"]);
        Assert.Equal(Id("kari"), (string?)fields["callToAction"]!["ref"]);
        Assert.Equal(Id("shared-hero"), (string?)fields["sections"]![0]!["sys"]!["ref"]);

        (await cli.RunAsync("apply", plan, "--dry-run")).Ok();
    }

    [Fact]
    public async Task A_name_this_version_does_not_know_beside_a_key_stays_in_the_plan_and_apply_refuses_it()
    {
        await using var host = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        static string Steps(string author, string link) => Plan(
            "  - create: author\n    key: kari\n    fields: { name: Kari }\n"
            + "  - create: landingPage\n    key: front\n    site: main\n    fields: { slug: front, heading: Front, publishedOn: 2026-01-01 }\n"
            + "  - create: article\n    key: art\n    site: main\n    parent: { $key: front }\n    fields:\n"
            + "      slug: art\n      heading: Art\n      publishedOn: 2026-01-02\n"
            + $"      author: {author}\n      callToAction: {{ kind: internal, ref: {link} }}\n");
        await ApplyAndPublishAsync(cli, await WriteAsync(folder, "plan.yaml", Steps("{ $key: kari }", "{ $key: front }")));

        // An anchor written inside the ref instead of beside it: refused, never dropped.
        foreach (var (author, link) in new[] { ("{ $key: kari, note: x }", "{ $key: front }"), ("{ $key: kari }", "{ $key: front, anchor: team }") })
        {
            var plan = await WriteAsync(folder, "plan.yaml", Steps(author, link));
            Assert.NotEqual(0, (await cli.RunAsync("apply", plan, "--dry-run")).Exit);
            (await cli.RunAsync("export", "--into", plan)).Ok();
            var fields = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["key"] == "art")["fields"]!;
            var changed = link.Contains("anchor", StringComparison.Ordinal) ? fields["callToAction"]!["ref"]! : fields["author"]!;
            Assert.Equal(2, changed.AsObject().Count);
            Assert.NotEqual(0, (await cli.RunAsync("apply", plan, "--dry-run")).Exit);
        }
    }

    [Fact]
    public async Task A_component_that_changes_type_leaves_out_the_old_types_fields_and_applies_again()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + "  - create: article\n    key: art\n    site: main\n    fields:\n"
            + "      slug: art\n      heading: Art\n      publishedOn: 2026-01-02\n"
            + "      sections:\n        - type: hero\n          key: s1\n          fields: { headline: H1, text: T1 }\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        var read = await GetAsync(cli, Id("art"));
        var sections = (JsonArray)read["fields"]!["sections"]!.DeepClone();
        sections[0] = new JsonObject { ["key"] = "s1", ["type"] = "quote", ["fields"] = new JsonObject { ["text"] = "Changed type" } };
        (await cli.RunAsync("op", "entries.update", "--input",
            new JsonObject { ["entry"] = Id("art"), ["set"] = new JsonObject { ["sections"] = sections } }.ToJsonString())).Ok();
        await ConfirmedAsync(cli, "publish", Id("art"));

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var fields = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["key"] == "art")["fields"]!;
        var section = fields["sections"]![0]!.AsObject();
        Assert.Equal("quote", (string?)section["type"]);
        Assert.Equal("Changed type", (string?)section["fields"]!["text"]);
        Assert.False(section["fields"]!.AsObject().ContainsKey("headline"));
        await NothingChangesAsync(cli, plan);
    }

    [Fact]
    public async Task Nested_explicit_nulls_stay_when_a_sibling_changes()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + "  - create: article\n    key: art\n    site: main\n    fields:\n"
            + "      slug: art\n      heading: Art\n      publishedOn: 2026-01-02\n"
            + "      summary: null\n"
            + "      seo: { title: null, description: Hello, noIndex: false }\n"
            + "      sections:\n        - type: quote\n          key: q1\n          fields: { text: Q1, attribution: null }\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        var read = await GetAsync(cli, Id("art"));
        var sections = (JsonArray)read["fields"]!["sections"]!.DeepClone();
        sections.OfType<JsonObject>().Single(s => (string?)s["key"] == "q1")["fields"]!["text"] = "Edited";
        (await cli.RunAsync("op", "entries.update", "--input", new JsonObject
        {
            ["entry"] = Id("art"),
            ["set"] = new JsonObject
            {
                ["seo"] = new JsonObject { ["title"] = null, ["description"] = "Changed", ["noIndex"] = false },
                ["sections"] = sections,
            },
        }.ToJsonString())).Ok();
        await ConfirmedAsync(cli, "publish", Id("art"));

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var fields = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["key"] == "art")["fields"]!.AsObject();
        Assert.True(fields.ContainsKey("summary"));
        Assert.Null(fields["summary"]);
        var seo = fields["seo"]!.AsObject();
        Assert.True(seo.ContainsKey("title"));
        Assert.Null(seo["title"]);
        Assert.Equal("Changed", (string?)seo["description"]);
        var quote = fields["sections"]![0]!["fields"]!.AsObject();
        Assert.True(quote.ContainsKey("attribution"));
        Assert.Null(quote["attribution"]);
        Assert.Equal("Edited", (string?)quote["text"]);
        await NothingChangesAsync(cli, plan);
    }

    [Fact]
    public async Task A_shared_component_made_inline_leaves_out_sys_and_applies_again()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + "  - create: hero\n    key: shared-hero\n    fields: { headline: Shared }\n"
            + "  - create: article\n    key: art\n    site: main\n    fields:\n"
            + "      slug: art\n      heading: Art\n      publishedOn: 2026-01-02\n"
            + "      sections:\n        - type: hero\n          key: sh\n          sys: { ref: { $key: shared-hero } }\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        (await cli.RunAsync("op", "components.inline", "--input",
            new JsonObject { ["entry"] = Id("art"), ["key"] = "sh" }.ToJsonString())).Ok();
        await ConfirmedAsync(cli, "publish", Id("art"));

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var fields = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["key"] == "art")["fields"]!;
        var section = fields["sections"]![0]!.AsObject();
        Assert.Equal("hero", (string?)section["type"]);
        Assert.False(section.ContainsKey("sys"));
        Assert.Equal("Shared", (string?)section["fields"]!["headline"]);
        await NothingChangesAsync(cli, plan);
    }

    [Fact]
    public async Task A_second_locales_set_step_gets_no_defaults_the_plan_did_not_set()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front")
            + "  - set: { $key: front }\n    locale: nb\n    fields: { slug: front-nb, heading: Forside }\n"
            + "  - create: newsPage\n    key: news\n    site: main\n    parent: { $key: front }\n    fields: { slug: news, heading: News }\n"
            + "  - set: { $key: news }\n    locale: nb\n    fields: { slug: news-nb, heading: News NB }\n"
            + "  - create: siteSettings\n    key: settings\n    site: main\n    fields: { newsPage: { $key: news } }\n"
            + "  - create: article\n    key: art\n    site: main\n    fields:\n"
            + "      slug: art\n      heading: Art\n      publishedOn: 2026-01-02\n"
            + "      summary: Summary\n"
            + "      sections:\n        - type: quote\n          key: q1\n          fields: { text: Q1, attribution: By }\n"
            + "  - set: { $key: art }\n    locale: nb\n    fields: { slug: art-nb, heading: Art NB }\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        var before = await File.ReadAllTextAsync(plan, Ct);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));
        await NothingChangesAsync(cli, plan);
    }

    [Fact]
    public async Task Link_anchor_and_query_prefixes_and_empty_ones_keep_the_plan_unchanged()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front")
            + "  - create: menu\n    key: menu\n    site: main\n    fields:\n      key: main\n      items:\n"
            + "        - type: menuItem\n          key: m1\n          fields: { label: In, link: { kind: internal, ref: { $key: front }, anchor: \"#intro\", query: \"?tab=2\" } }\n"
            + "        - type: menuItem\n          key: m2\n          fields: { label: Empty, link: { kind: internal, ref: { $key: front }, anchor: \"\", query: \"\" } }\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        var before = await File.ReadAllTextAsync(plan, Ct);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));
        await NothingChangesAsync(cli, plan);
    }

    [Fact]
    public async Task A_plan_write_that_fails_leaves_text_files_as_they_were()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        Directory.CreateDirectory(Path.Combine(folder, "texts"));
        var textPath = Path.Combine(folder, "texts", "body.md");
        await File.WriteAllTextAsync(textPath, "Original.\n", Ct);
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + "  - create: article\n    key: art\n    site: main\n    fields: { slug: art, heading: Art, publishedOn: 2026-01-02, body: { $markdown: \"@texts/body.md\" } }\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        (await cli.RunAsync("op", "entries.update", "--input",
            new JsonObject { ["entry"] = Id("art"), ["set"] = new JsonObject { ["body"] = new JsonObject { ["$markdown"] = "Changed." } } }.ToJsonString())).Ok();
        var beforePlan = await File.ReadAllTextAsync(plan, Ct);
        File.SetAttributes(plan, FileAttributes.ReadOnly);
        CliRun run;
        try
        {
            run = await cli.RunAsync("export", "--into", plan);
        }
        finally
        {
            File.SetAttributes(plan, FileAttributes.Normal);
        }

        Assert.NotEqual(0, run.Exit);
        Assert.Equal(beforePlan, await File.ReadAllTextAsync(plan, Ct));
        Assert.Equal("Original.\n", await File.ReadAllTextAsync(textPath, Ct));
    }

    [Fact]
    public async Task Steps_of_entries_in_an_open_changeset_stay_with_a_warning()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + "  - create: landingPage\n    key: else\n    site: main\n    parent: { $key: front }\n    fields: { slug: else, heading: Else }\n", publish: false));
        (await cli.RunAsync("apply", plan)).Ok();

        var export = (await cli.RunAsync("export", "--into", plan)).Ok();

        var after = await ReadPlanAsync(plan);
        var keys = after["steps"]!.AsArray().OfType<JsonObject>().Where(s => s["create"] is not null).Select(s => (string?)s["key"]).ToList();
        Assert.Contains("front", keys);
        Assert.Contains("else", keys);
        var warnings = export.Envelope["meta"]?["warnings"]?.AsArray().Select(w => (string)w!).ToList() ?? [];
        Assert.Contains(warnings, w => w.Contains("can't tell whether their entries are gone", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Set_steps_keep_their_place_in_the_plan()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Page("first") + Page("second") + Journal
            + "  # The Norwegian fields, grouped at the end.\n"
            + "  - set: { $key: front }\n    locale: nb\n    fields: { slug: forside, heading: Forside }\n"
            + "  - set: { $key: first }\n    locale: nb\n    fields: { slug: first-nb, heading: Første }\n"
            + "  - set: { $key: second }\n    locale: nb\n    fields: { slug: second-nb, heading: Andre }\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        var before = await File.ReadAllTextAsync(plan, Ct);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));
        await NothingChangesAsync(cli, plan);

        await EditAsync(cli, Id("first"), "summary=Changed");
        (await cli.RunAsync("export", "--into", plan)).Ok();
        var after = await ReadPlanAsync(plan);
        var keys = after["steps"]!.AsArray().OfType<JsonObject>().Select(s => s["set"] is null ? "create:" + (string?)s["key"] : "set:" + (string?)s["set"]!["$key"] + ":" + (string?)s["locale"]).ToList();
        Assert.Equal(8, keys.Count);
        Assert.Equal("set:front:nb", keys[^3]);
        Assert.Equal("set:first:nb", keys[^2]);
        Assert.Equal("set:second:nb", keys[^1]);
        await NothingChangesAsync(cli, plan);

        // A locale added on the host is a new set step, and goes right after its create step as before.
        var added = await cli.RunAsync("op", "entries.update", "--input",
            new JsonObject { ["entry"] = Id("second"), ["locale"] = "nb", ["set"] = new JsonObject { ["heading"] = "Ny" } }.ToJsonString());
        added.Ok();
        await ConfirmedAsync(cli, "publish", Id("second"));
        await File.WriteAllTextAsync(plan, before, Ct);
        // The plan already has second's nb step; drop it so it is new, then export.
        var withoutSecond = Plan(
            Page("front") + Page("first") + Page("second") + Journal
            + "  - set: { $key: front }\n    locale: nb\n    fields: { slug: forside, heading: Forside }\n"
            + "  - set: { $key: first }\n    locale: nb\n    fields: { slug: first-nb, heading: Første }\n");
        await File.WriteAllTextAsync(plan, withoutSecond, Ct);
        (await cli.RunAsync("export", "--into", plan)).Ok();
        var withNew = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var secondCreate = withNew.FindIndex(s => (string?)s["create"] == "landingPage" && (string?)s["key"] == "second");
        Assert.True(withNew[secondCreate + 1]!["set"] is JsonObject);
        Assert.Equal("nb", (string?)withNew[secondCreate + 1]!["locale"]);
        Assert.Equal(3, withNew.Count(s => (string?)s["locale"] == "nb"));
    }

    [Fact]
    public async Task An_edit_to_an_image_only_asset_values_make_is_written_into_the_last_value()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + Article("one", """{ $asset: "@files/dot.png", alt: One }""")
            + Article("two", """{ $asset: "@files/dot.png", alt: Two }""")));
        (await cli.RunAsync("apply", plan)).Ok();
        var asset = AssetId(Convert.FromBase64String(Png));
        Assert.Equal("Two", (string?)(await GetAsync(cli, asset))["fields"]!["alt"]);
        await EditAsync(cli, asset, "alt=Edited");

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var exported = await ReadPlanAsync(plan);
        var steps = exported["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var one = steps.Single(s => (string?)s["create"] == "article" && (string?)s["key"] == "one");
        var two = steps.Single(s => (string?)s["create"] == "article" && (string?)s["key"] == "two");
        Assert.Equal("One", (string?)one["fields"]!["hero"]!["alt"]);
        Assert.Equal("Edited", (string?)two["fields"]!["hero"]!["alt"]);
        Assert.Equal("@files/dot.png", (string?)two["fields"]!["hero"]!["$asset"]);
        await NothingChangesAsync(cli, plan);
        var first = await File.ReadAllTextAsync(plan, Ct);
        (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.Equal(first, await File.ReadAllTextAsync(plan, Ct));

        var (to, _) = await SessionAsync(target);
        using var toSession = to;
        (await to.RunAsync("apply", plan)).Ok();
        Assert.Equal("Edited", (string?)(await GetAsync(to, asset))["fields"]!["alt"]);
    }

    [Fact]
    public async Task An_edit_to_an_image_only_asset_values_make_in_one_locale_stays_in_that_locale()
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: landingPage\n    key: front\n    site: docs\n    fields: { slug: front, heading: Front, publishedOn: 2026-01-01 }\n"
            + "  - create: author\n    key: kari\n    fields: { name: Kari }\n"
            + "  - create: article\n    key: one\n    site: docs\n    parent: { $key: front }\n    fields: { slug: one, heading: One, publishedOn: 2026-01-02, author: { $key: kari }, hero: { $asset: \"@files/dot.png\", alt: One } }\n"
            + "  - set: { $key: one }\n    locale: nb\n    fields: { slug: one-nb, heading: En, hero: { $asset: \"@files/dot.png\", alt: En } }\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        var asset = AssetId(Convert.FromBase64String(Png));
        Assert.Equal("One", (string?)(await GetAsync(cli, asset))["fields"]!["alt"]);
        Assert.Equal("En", (string?)(await cli.RunAsync("get", asset, "--locale", "nb", "--full")).Ok().Data!["fields"]!["alt"]);
        (await cli.RunAsync("op", "entries.update", "--input",
            new JsonObject { ["entry"] = asset, ["locale"] = "en", ["set"] = new JsonObject { ["alt"] = "Edited" } }.ToJsonString())).Ok();
        await ConfirmedAsync(cli, "publish", asset);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var exported = await ReadPlanAsync(plan);
        var steps = exported["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var one = steps.Single(s => (string?)s["create"] == "article" && (string?)s["key"] == "one");
        var nb = steps.Single(s => s["set"] is JsonObject set && (string?)set["$key"] == "one" && (string?)s["locale"] == "nb");
        Assert.Equal("Edited", (string?)one["fields"]!["hero"]!["alt"]);
        Assert.Equal("En", (string?)nb["fields"]!["hero"]!["alt"]);
        await NothingChangesAsync(cli, plan);
    }

    [Fact]
    public async Task A_localized_edit_to_an_image_with_no_asset_value_in_that_locale_gives_it_a_step_of_its_own()
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        await using var target = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: landingPage\n    key: front\n    site: docs\n    fields: { slug: front, heading: Front, publishedOn: 2026-01-01 }\n"
            + "  - create: author\n    key: kari\n    fields: { name: Kari }\n"
            + "  - create: article\n    key: one\n    site: docs\n    parent: { $key: front }\n    fields: { slug: one, heading: One, publishedOn: 2026-01-02, author: { $key: kari }, hero: { $asset: \"@files/dot.png\", alt: One } }\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        var asset = AssetId(Convert.FromBase64String(Png));
        (await cli.RunAsync("op", "entries.update", "--input",
            new JsonObject { ["entry"] = asset, ["locale"] = "nb", ["set"] = new JsonObject { ["alt"] = "Norsk" } }.ToJsonString())).Ok();
        await ConfirmedAsync(cli, "publish", asset);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var exported = await ReadPlanAsync(plan);
        var steps = exported["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var image = steps.SingleOrDefault(s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
        Assert.NotNull(image);
        Assert.DoesNotContain(steps.SelectMany(s => WalkTest(s["fields"])), n => n is JsonObject o && o.ContainsKey("$asset"));
        Assert.Equal("Norsk", (string?)steps.Single(s => (string?)s["locale"] == "nb" && s["set"] is JsonObject)["fields"]!["alt"]);
        await NothingChangesAsync(cli, plan);
        var before = await File.ReadAllTextAsync(plan, Ct);
        (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));

        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        File.Copy(plan, Path.Combine(toFolder, "plan.yaml"));
        (await to.RunAsync("apply", Path.Combine(toFolder, "plan.yaml"))).Ok();
        Assert.Equal("Norsk", (string?)(await to.RunAsync("get", asset, "--locale", "nb", "--full")).Ok().Data!["fields"]!["alt"]);
    }

    [Fact]
    public async Task A_change_to_an_image_that_asset_values_cannot_say_gives_it_a_step_of_its_own()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + Article("art", """{ $asset: "@files/dot.png", alt: Dot }""")));
        (await cli.RunAsync("apply", plan)).Ok();
        var asset = AssetId(Convert.FromBase64String(Png));
        (await cli.RunAsync("op", "entries.update", "--input",
            new JsonObject
            {
                ["entry"] = asset,
                ["set"] = new JsonObject
                {
                    ["blob"] = new JsonObject
                    {
                        ["sha256"] = Sha(Convert.FromBase64String(Png)),
                        ["name"] = "dot.png",
                        ["focalPoint"] = new JsonObject { ["x"] = 0.5, ["y"] = 0.5 },
                    },
                },
            }.ToJsonString())).Ok();
        await ConfirmedAsync(cli, "publish", asset);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var exported = await ReadPlanAsync(plan);
        var steps = exported["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var image = steps.SingleOrDefault(s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
        Assert.NotNull(image);
        Assert.DoesNotContain(steps.SelectMany(s => WalkTest(s["fields"])), n => n is JsonObject o && o.ContainsKey("$asset"));
        await NothingChangesAsync(cli, plan);
        var first = await File.ReadAllTextAsync(plan, Ct);
        (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.Equal(first, await File.ReadAllTextAsync(plan, Ct));

        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        File.Copy(Path.Combine(folder, "files", "dot.png"), Path.Combine(toFolder, "files", "dot.png"), overwrite: true);
        (await to.RunAsync("apply", plan)).Ok();
        Assert.Equal(
            (await GetAsync(cli, asset))["fields"]!["blob"]!.ToJsonString(),
            (await GetAsync(to, asset))["fields"]!["blob"]!.ToJsonString());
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

    [Fact]
    public async Task A_first_export_adds_the_step_of_an_image_nothing_uses_any_more()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + Article("art", """{ $asset: "@files/dot.png", alt: Dot }""")));
        (await cli.RunAsync("apply", plan)).Ok();
        var asset = AssetId(Convert.FromBase64String(Png));
        (await cli.RunAsync("op", "entries.update", "--input", $"{{\"entry\":\"{Id("art")}\",\"unset\":[\"hero\"]}}")).Ok();
        await ConfirmedAsync(cli, "publish", Id("art"));

        var first = (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.DoesNotContain(first.Envelope["meta"]?["warnings"]?.AsArray().Select(w => (string)w!) ?? [], w => w.Contains("any more", StringComparison.OrdinalIgnoreCase));
        var exported = await ReadPlanAsync(plan);
        var steps = exported["steps"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Contains(steps, s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
        var art = steps.Single(s => (string?)s["key"] == "art");
        Assert.True(art["fields"] is JsonObject artFields && artFields.TryGetPropertyValue("hero", out var hero) && hero is null);
        await NothingChangesAsync(cli, plan);
        var before = await File.ReadAllTextAsync(plan, Ct);
        (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));

        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        File.Copy(Path.Combine(folder, "files", "dot.png"), Path.Combine(toFolder, "files", "dot.png"), overwrite: true);
        (await to.RunAsync("apply", plan)).Ok();
        Assert.Equal("Dot", (string?)(await GetAsync(to, asset))["fields"]!["alt"]);
    }

    /// <summary>The test model with a shared hero allowed in an article's rich text.</summary>
    private sealed class SharedRichModel : IContentModel
    {
        private const string Hash = "sha256:sharedrich0000000000000000000000";

        public static ContentModel Model { get; } = Make();

        private static ContentModel Make()
        {
            var manifest = JsonNode.Parse(Aronia.TestModel.TestModel.Model.ManifestJson)!.AsObject();
            var article = manifest["types"]!.AsArray().Single(t => (string)t!["key"]! == "article")!;
            article["fields"]!.AsArray().OfType<JsonObject>().Single(f => (string?)f["key"] == "body")!["components"] = new JsonArray("faq", "hero");
            manifest["hash"] = Hash;
            return new ContentModel(manifest.ToJsonString(), Hash, Aronia.TestModel.TestModel.Model.Types, Aronia.TestModel.TestModel.Model.Sites);
        }
    }

    [Fact]
    public async Task A_shared_component_in_rich_text_keeps_its_key()
    {
        await using var host = await SampleHost.StartAsync<SharedRichModel>();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: landingPage\n    key: front\n    site: main\n    fields: { slug: front, heading: Front, publishedOn: 2026-01-01 }\n"
            + "  - create: author\n    key: kari\n    fields: { name: Kari }\n"
            + "  - create: hero\n    key: shared-hero\n    fields: { headline: Shared }\n"
            + "  - create: article\n    key: art\n    site: main\n    parent: { $key: front }\n    fields: { slug: art, heading: Art, publishedOn: 2026-01-02, author: { $key: kari }, body: { $markdown: \"Hello.\" } }\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        var body = (JsonObject)(await GetAsync(cli, Id("art")))["fields"]!["body"]!.DeepClone();
        body["content"]!.AsArray().Add(new JsonObject
        {
            ["type"] = "component",
            ["attrs"] = new JsonObject
            {
                ["key"] = "shared",
                ["componentType"] = "hero",
                ["ref"] = Id("shared-hero"),
            },
        });
        (await cli.RunAsync("op", "entries.update", "--input",
            new JsonObject { ["entry"] = Id("art"), ["set"] = new JsonObject { ["body"] = body } }.ToJsonString())).Ok();
        await ConfirmedAsync(cli, "publish", Id("art"));

        (await cli.RunAsync("export", "--into", plan)).Ok();
        var exported = await ReadPlanAsync(plan);
        var fields = exported["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["key"] == "art")["fields"]!;
        var component = fields["body"]!["content"]!.AsArray().OfType<JsonObject>().Single(n => (string?)n["type"] == "component");
        Assert.Equal("shared-hero", (string?)component["attrs"]!["sys"]!["ref"]!["$key"]);
        Assert.DoesNotContain(Id("shared-hero"), fields["body"]!.ToJsonString(), StringComparison.Ordinal);
        await NothingChangesAsync(cli, plan);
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
    public async Task A_withheld_image_field_leaves_the_plan_value_alone()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal + Article("art", """{ $asset: "@files/dot.png", alt: Dot }""")));
        (await cli.RunAsync("apply", plan)).Ok();
        var asset = AssetId(Convert.FromBase64String(Png));
        var before = await File.ReadAllTextAsync(plan, Ct);
        cli.WrapHandler = inner => new HidingFields(inner, asset, "alt");

        var export = (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.True(before == await File.ReadAllTextAsync(plan, Ct), export.Out);
        Assert.DoesNotContain(export.Envelope["meta"]?["warnings"]?.AsArray().Select(w => (string)w!) ?? [], w => w.Contains("alt", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_withheld_image_field_goes_into_the_step_of_its_own_with_a_warning()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal + Article("art", """{ $asset: "@files/dot.png", alt: Dot }""")));
        (await cli.RunAsync("apply", plan)).Ok();
        var asset = AssetId(Convert.FromBase64String(Png));
        var sha = Sha(Convert.FromBase64String(Png));
        (await cli.RunAsync("op", "entries.update", "--input",
            new JsonObject { ["entry"] = asset, ["set"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha, ["name"] = "dot.png", ["focalPoint"] = new JsonObject { ["x"] = 0.5, ["y"] = 0.5 } } } }.ToJsonString())).Ok();
        await ConfirmedAsync(cli, "publish", asset);
        cli.WrapHandler = inner => new HidingFields(inner, asset, "alt");

        var export = (await cli.RunAsync("export", "--into", plan)).Ok();

        var image = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
        Assert.Equal("Dot", (string?)image["fields"]!["alt"]);
        Assert.Contains(export.Envelope["meta"]!["warnings"]!.AsArray().Select(w => (string)w!), w => w.Contains("alt", StringComparison.Ordinal) && w.Contains(asset, StringComparison.Ordinal));
        await NothingChangesAsync(cli, plan);
    }

    [Fact]
    public async Task A_renamed_blob_goes_into_an_asset_value_whose_form_has_a_name()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var sha = Sha(Convert.FromBase64String(Png));
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + "  - create: image\n    key: maker\n    fields: { blob: { $blob: \"@files/dot.png\" }, alt: Maker }\n"
            + Article("art", $$"""{ $asset: { sha256: "{{sha}}", name: "dot.png" }, alt: Dot }""")));
        (await cli.RunAsync("apply", plan)).Ok();
        var asset = AssetId(Convert.FromBase64String(Png));
        (await cli.RunAsync("op", "entries.update", "--input",
            new JsonObject { ["entry"] = asset, ["set"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha, ["name"] = "renamed.png" } } }.ToJsonString())).Ok();
        await ConfirmedAsync(cli, "publish", asset);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var fields = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["key"] == "art")["fields"]!;
        Assert.Equal(sha, (string?)fields["hero"]!["$asset"]!["sha256"]);
        Assert.Equal("renamed.png", (string?)fields["hero"]!["$asset"]!["name"]);
        Assert.Equal("Dot", (string?)fields["hero"]!["alt"]);
        await NothingChangesAsync(cli, plan);
        var first = await File.ReadAllTextAsync(plan, Ct);
        (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.Equal(first, await File.ReadAllTextAsync(plan, Ct));

        var (to, _) = await SessionAsync(target);
        using var toSession = to;
        (await to.RunAsync("apply", plan)).Ok();
        Assert.Equal("renamed.png", (string?)(await GetAsync(to, asset))["fields"]!["blob"]!["name"]);
    }

    [Fact]
    public async Task A_renamed_blob_gives_an_asset_value_without_a_name_a_step_of_its_own()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal + Article("art", """{ $asset: "@files/dot.png", alt: Dot }""")));
        (await cli.RunAsync("apply", plan)).Ok();
        var asset = AssetId(Convert.FromBase64String(Png));
        var sha = Sha(Convert.FromBase64String(Png));
        (await cli.RunAsync("op", "entries.update", "--input",
            new JsonObject { ["entry"] = asset, ["set"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha, ["name"] = "renamed.png" } } }.ToJsonString())).Ok();
        await ConfirmedAsync(cli, "publish", asset);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var image = steps.Single(s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
        Assert.Equal("renamed.png", (string?)image["fields"]!["blob"]!["name"]);
        Assert.DoesNotContain(steps.SelectMany(s => WalkTest(s["fields"])), n => n is JsonObject o && o.ContainsKey("$asset"));
        await NothingChangesAsync(cli, plan);
        var first = await File.ReadAllTextAsync(plan, Ct);
        (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.Equal(first, await File.ReadAllTextAsync(plan, Ct));

        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        File.Copy(plan, Path.Combine(toFolder, "plan.yaml"));
        (await to.RunAsync("apply", Path.Combine(toFolder, "plan.yaml"))).Ok();
        Assert.Equal("renamed.png", (string?)(await GetAsync(to, asset))["fields"]!["blob"]!["name"]);
    }

    [Fact]
    public async Task A_replaced_image_does_not_reuse_the_plans_old_file()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal + Article("art", """{ $asset: "@files/dot.png", alt: Dot }""")));
        (await cli.RunAsync("apply", plan)).Ok();
        var asset = AssetId(Convert.FromBase64String(Png));
        var two = Convert.FromBase64String(Png2);
        var twoPath = Path.Combine(folder, "files", "two.png");
        await File.WriteAllBytesAsync(twoPath, two, Ct);
        (await cli.RunAsync("upload", twoPath)).Ok();
        (await cli.RunAsync("op", "entries.update", "--input",
            new JsonObject { ["entry"] = asset, ["set"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = Sha(two), ["name"] = "two.png" } } }.ToJsonString())).Ok();
        await ConfirmedAsync(cli, "publish", asset);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var image = steps.Single(s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
        var reference = (string)image["fields"]!["blob"]!["$blob"]!;
        Assert.True(reference.StartsWith("@files/", StringComparison.Ordinal), reference);
        Assert.Equal(Sha(two), Sha(await File.ReadAllBytesAsync(Path.Combine(folder, reference[1..]), Ct)));
        await NothingChangesAsync(cli, plan);
        var first = await File.ReadAllTextAsync(plan, Ct);
        (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.Equal(first, await File.ReadAllTextAsync(plan, Ct));

        var (to, _) = await SessionAsync(target);
        using var toSession = to;
        (await to.RunAsync("apply", plan)).Ok();
        Assert.Equal(Sha(two), (string?)(await GetAsync(to, asset))["fields"]!["blob"]!["sha256"]);
    }

    [Fact]
    public async Task An_unpublished_image_reuses_the_plans_file_without_downloading_it()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal + Article("art", """{ $asset: "@files/dot.png", alt: Dot }""")));
        (await cli.RunAsync("apply", plan)).Ok();
        var asset = AssetId(Convert.FromBase64String(Png));
        var sha = Sha(Convert.FromBase64String(Png));
        (await cli.RunAsync("op", "entries.update", "--input",
            new JsonObject { ["entry"] = asset, ["set"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha, ["name"] = "dot.png", ["focalPoint"] = new JsonObject { ["x"] = 0.5, ["y"] = 0.5 } } } }.ToJsonString())).Ok();
        await ConfirmedAsync(cli, "publish", asset);
        await ConfirmedAsync(cli, "unpublish", asset);
        cli.Requests.Clear();

        var export = (await cli.RunAsync("export", "--into", plan)).Ok();

        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var image = steps.Single(s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
        Assert.Equal("@files/dot.png", (string?)image["fields"]!["blob"]!["$blob"]);
        Assert.DoesNotContain(cli.Requests, r => r.Contains($"/api/query/v1/assets/{asset}/", StringComparison.Ordinal));
        Assert.DoesNotContain(export.Envelope["meta"]?["warnings"]?.AsArray().Select(w => (string)w!) ?? [], w => w.Contains("isn't published", StringComparison.Ordinal));
        await NothingChangesAsync(cli, plan);

        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        File.Copy(plan, Path.Combine(toFolder, "plan.yaml"));
        (await to.RunAsync("apply", Path.Combine(toFolder, "plan.yaml"))).Ok();
        var copied = (await GetAsync(to, asset))["fields"]!["blob"]!;
        Assert.Equal(sha, (string?)copied["sha256"]);
        Assert.Equal(0.5, (double?)copied["focalPoint"]!["x"]);
    }

    [Fact]
    public async Task Two_set_steps_for_one_locale_unchanged_stay_as_written()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + "  - create: landingPage\n    key: art\n    site: main\n    parent: { $key: front }\n    locale: en\n    fields: { slug: art, heading: Art, summary: First }\n"
            + "  - set: { $key: front }\n    locale: nb\n    fields: { slug: front-nb, heading: Forside }\n"
            + "  # The Norwegian fields, first set.\n"
            + "  - set: { $key: art }\n    locale: nb\n    fields: { slug: art-nb, heading: One }\n"
            + "  # Then a second step for the same locale.\n"
            + "  - set: { $key: art }\n    locale: nb\n    fields: { heading: Two }\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        var before = await File.ReadAllTextAsync(plan, Ct);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));
        var fields = (await GetAsync(cli, Id("art")))["fields"]!.ToJsonString();
        (await cli.RunAsync("apply", plan)).Ok();
        Assert.Equal(fields, (await GetAsync(cli, Id("art")))["fields"]!.ToJsonString());
    }

    [Fact]
    public async Task A_set_step_in_the_create_steps_locale_unchanged_stays_as_written()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + "  - create: landingPage\n    key: art\n    site: main\n    parent: { $key: front }\n    locale: en\n    fields: { slug: art, heading: Art, summary: First }\n"
            + "  # The same locale, later.\n"
            + "  - set: { $key: art }\n    locale: en\n    fields: { summary: Second }\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        var before = await File.ReadAllTextAsync(plan, Ct);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));
        var fields = (await GetAsync(cli, Id("art")))["fields"]!.ToJsonString();
        (await cli.RunAsync("apply", plan)).Ok();
        Assert.Equal(fields, (await GetAsync(cli, Id("art")))["fields"]!.ToJsonString());
    }

    [Theory]
    [InlineData("nb")]
    [InlineData("en")]
    public async Task A_change_to_a_field_two_set_steps_set_goes_into_the_last_one(string locale)
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + "  - create: landingPage\n    key: art\n    site: main\n    parent: { $key: front }\n    locale: en\n    fields: { slug: art, heading: Art, summary: First }\n"
            + "  - set: { $key: front }\n    locale: nb\n    fields: { slug: front-nb, heading: Forside }\n"
            + $"  - set: {{ $key: art }}\n    locale: {locale}\n    fields: {{ slug: art-nb, heading: One }}\n"
            + $"  - set: {{ $key: art }}\n    locale: {locale}\n    fields: {{ heading: Two }}\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        var first = await File.ReadAllTextAsync(plan, Ct);
        (await cli.RunAsync("op", "entries.update", "--input",
            new JsonObject { ["entry"] = Id("art"), ["locale"] = locale, ["set"] = new JsonObject { ["heading"] = "Edited" } }.ToJsonString())).Ok();
        await ConfirmedAsync(cli, "publish", Id("art"));

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var sets = steps.Where(s => s["set"] is JsonObject set && (string?)set["$key"] == "art" && (string?)s["locale"] == locale).ToList();
        Assert.Equal(2, sets.Count);
        Assert.Equal("One", (string?)sets[0]["fields"]!["heading"]);
        Assert.Equal("art-nb", (string?)sets[0]["fields"]!["slug"]);
        Assert.Equal("Edited", (string?)sets[1]["fields"]!["heading"]);
        Assert.False(sets[1]["fields"]!.AsObject().ContainsKey("slug"));
        Assert.NotEqual(first, await File.ReadAllTextAsync(plan, Ct));
        var fields = (await GetAsync(cli, Id("art")))["fields"]!.ToJsonString();
        (await cli.RunAsync("apply", plan)).Ok();
        Assert.Equal(fields, (await GetAsync(cli, Id("art")))["fields"]!.ToJsonString());
    }

    [Fact]
    public async Task A_set_step_about_an_image_only_asset_values_make_is_a_writer()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + Article("art", """{ $asset: "@files/dot.png", alt: One }""")
            + $"  - set: {asset}\n    fields: {{ alt: Two }}\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        Assert.Equal("Two", (string?)(await GetAsync(cli, asset))["fields"]!["alt"]);
        var before = await File.ReadAllTextAsync(plan, Ct);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));
        var afterUnchanged = (await GetAsync(cli, asset))["fields"]!.ToJsonString();
        (await cli.RunAsync("apply", plan)).Ok();
        Assert.Equal(afterUnchanged, (await GetAsync(cli, asset))["fields"]!.ToJsonString());

        await UpdateAsync(cli, asset, "alt", JsonValue.Create("Edited"));
        await ConfirmedAsync(cli, "publish", asset);
        (await cli.RunAsync("export", "--into", plan)).Ok();

        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var article = steps.Single(s => (string?)s["key"] == "art");
        var hero = article["fields"]!["hero"]!;
        Assert.Equal("@files/dot.png", (string?)hero["$asset"]);
        Assert.Equal("One", (string?)hero["alt"]);
        var setStep = steps.Single(s => s["set"] is JsonValue value && value.TryGetValue<string>(out var id) && id == asset);
        Assert.Equal("Edited", (string?)setStep["fields"]!["alt"]);
        var fields = (await GetAsync(cli, asset))["fields"]!.ToJsonString();
        (await cli.RunAsync("apply", plan)).Ok();
        Assert.Equal(fields, (await GetAsync(cli, asset))["fields"]!.ToJsonString());

        var (to, _) = await SessionAsync(target);
        using var toSession = to;
        (await to.RunAsync("apply", plan)).Ok();
        Assert.Equal(fields, (await GetAsync(to, asset))["fields"]!.ToJsonString());
    }

    [Fact]
    public async Task A_set_step_about_an_image_decides_its_blob_and_leaves_the_asset_value_alone()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var sha = Sha(Convert.FromBase64String(Png));
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + Article("art", """{ $asset: "@files/dot.png", alt: One }""")
            + $"  - set: {asset}\n    fields: {{ blob: {{ $blob: \"@files/dot.png\", name: set.png, focalPoint: {{ x: 0.25, y: 0.75 }} }}, alt: Two }}\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        var stored = (await GetAsync(cli, asset))["fields"]!;
        Assert.Equal("Two", (string?)stored["alt"]);
        Assert.Equal(sha, (string?)stored["blob"]!["sha256"]);
        Assert.Equal("set.png", (string?)stored["blob"]!["name"]);
        Assert.Equal(0.25, (double?)stored["blob"]!["focalPoint"]!["x"]);
        var before = await File.ReadAllTextAsync(plan, Ct);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));
        await UpdateAsync(cli, asset, "blob", new JsonObject
        {
            ["sha256"] = sha,
            ["name"] = "edited.png",
            ["focalPoint"] = new JsonObject { ["x"] = 0.5, ["y"] = 0.5 },
        });
        await ConfirmedAsync(cli, "publish", asset);
        (await cli.RunAsync("export", "--into", plan)).Ok();

        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.DoesNotContain(steps, s => (string?)s["create"] == "image");
        var article = steps.Single(s => (string?)s["key"] == "art");
        Assert.Equal("@files/dot.png", (string?)article["fields"]!["hero"]!["$asset"]);
        Assert.Equal("One", (string?)article["fields"]!["hero"]!["alt"]);
        var setStep = steps.Single(s => s["set"] is JsonValue value && value.TryGetValue<string>(out var id) && id == asset);
        var blob = setStep["fields"]!["blob"]!;
        Assert.Equal("@files/dot.png", (string?)blob["$blob"]);
        Assert.Equal("edited.png", (string?)blob["name"]);
        Assert.Equal(0.5, (double?)blob["focalPoint"]!["x"]);
        Assert.Equal("Two", (string?)setStep["fields"]!["alt"]);
        var fields = (await GetAsync(cli, asset))["fields"]!.ToJsonString();
        (await cli.RunAsync("apply", plan)).Ok();
        Assert.Equal(fields, (await GetAsync(cli, asset))["fields"]!.ToJsonString());

        var two = Convert.FromBase64String(Png2);
        var twoSha = Sha(two);
        var twoPath = Path.Combine(folder, "files", "two.png");
        await File.WriteAllBytesAsync(twoPath, two, Ct);
        (await cli.RunAsync("upload", twoPath)).Ok();
        await UpdateAsync(cli, asset, "blob", new JsonObject { ["sha256"] = twoSha, ["name"] = "two.png" });
        await ConfirmedAsync(cli, "publish", asset);
        (await cli.RunAsync("export", "--into", plan)).Ok();

        steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.DoesNotContain(steps, s => (string?)s["create"] == "image");
        article = steps.Single(s => (string?)s["key"] == "art");
        Assert.Equal("@files/dot.png", (string?)article["fields"]!["hero"]!["$asset"]);
        Assert.Equal("One", (string?)article["fields"]!["hero"]!["alt"]);
        setStep = steps.Single(s => s["set"] is JsonValue value && value.TryGetValue<string>(out var id) && id == asset);
        blob = setStep["fields"]!["blob"]!;
        var reference = (string?)blob["$blob"];
        Assert.True(reference is not null && reference.StartsWith("@files/", StringComparison.Ordinal), blob.ToJsonString());
        Assert.Equal(twoSha, Sha(await File.ReadAllBytesAsync(Path.Combine(folder, reference![1..]), Ct)));
        Assert.Equal("two.png", (string?)blob["name"]);
        fields = (await GetAsync(cli, asset))["fields"]!.ToJsonString();
        (await cli.RunAsync("apply", plan)).Ok();
        Assert.Equal(fields, (await GetAsync(cli, asset))["fields"]!.ToJsonString());

        var (to, _) = await SessionAsync(target);
        using var toSession = to;
        (await to.RunAsync("apply", plan)).Ok();
        Assert.Equal(fields, (await GetAsync(to, asset))["fields"]!.ToJsonString());
    }

    [Fact]
    public async Task A_set_step_with_an_explicit_blob_keeps_it_when_its_name_and_focal_point_change()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var sha = Sha(Convert.FromBase64String(Png));
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + Article("art", """{ $asset: "@files/dot.png", alt: One }""")
            + $"  - set: {asset}\n    fields: {{ blob: {{ sha256: \"{sha}\", name: set.png, focalPoint: {{ x: 0.25, y: 0.75 }} }}, alt: Two }}\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        var before = await File.ReadAllTextAsync(plan, Ct);
        (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));

        await UpdateAsync(cli, asset, "blob", new JsonObject
        {
            ["sha256"] = sha,
            ["name"] = "edited.png",
            ["focalPoint"] = new JsonObject { ["x"] = 0.5, ["y"] = 0.5 },
        });
        await ConfirmedAsync(cli, "publish", asset);
        (await cli.RunAsync("export", "--into", plan)).Ok();

        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.DoesNotContain(steps, s => (string?)s["create"] == "image");
        var article = steps.Single(s => (string?)s["key"] == "art");
        Assert.Equal("@files/dot.png", (string?)article["fields"]!["hero"]!["$asset"]);
        Assert.Equal("One", (string?)article["fields"]!["hero"]!["alt"]);
        var setStep = steps.Single(s => s["set"] is JsonValue value && value.TryGetValue<string>(out var id) && id == asset);
        var blob = setStep["fields"]!["blob"]!;
        Assert.False(blob.AsObject().ContainsKey("$blob"));
        Assert.Equal(sha, (string?)blob["sha256"]);
        Assert.Equal("edited.png", (string?)blob["name"]);
        Assert.Equal(0.5, (double?)blob["focalPoint"]!["x"]);
        Assert.Equal("Two", (string?)setStep["fields"]!["alt"]);
        var fields = (await GetAsync(cli, asset))["fields"]!.ToJsonString();
        (await cli.RunAsync("apply", plan)).Ok();
        Assert.Equal(fields, (await GetAsync(cli, asset))["fields"]!.ToJsonString());

        var (to, _) = await SessionAsync(target);
        using var toSession = to;
        (await to.RunAsync("apply", plan)).Ok();
        Assert.Equal(fields, (await GetAsync(to, asset))["fields"]!.ToJsonString());

        var two = Convert.FromBase64String(Png2);
        var twoSha = Sha(two);
        var twoPath = Path.Combine(folder, "files", "two.png");
        await File.WriteAllBytesAsync(twoPath, two, Ct);
        (await cli.RunAsync("upload", twoPath)).Ok();
        await UpdateAsync(cli, asset, "blob", new JsonObject { ["sha256"] = twoSha, ["name"] = "two.png" });
        await ConfirmedAsync(cli, "publish", asset);
        (await cli.RunAsync("export", "--into", plan)).Ok();

        steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.DoesNotContain(steps, s => (string?)s["create"] == "image");
        setStep = steps.Single(s => s["set"] is JsonValue value && value.TryGetValue<string>(out var id) && id == asset);
        blob = setStep["fields"]!["blob"]!;
        var reference = (string?)blob["$blob"];
        Assert.True(reference is not null && reference.StartsWith("@files/", StringComparison.Ordinal), blob.ToJsonString());
        Assert.Equal(twoSha, Sha(await File.ReadAllBytesAsync(Path.Combine(folder, reference![1..]), Ct)));
        Assert.Equal("two.png", (string?)blob["name"]);
        fields = (await GetAsync(cli, asset))["fields"]!.ToJsonString();
        (await cli.RunAsync("apply", plan)).Ok();
        Assert.Equal(fields, (await GetAsync(cli, asset))["fields"]!.ToJsonString());
        (await to.RunAsync("apply", plan)).Ok();
        Assert.Equal(fields, (await GetAsync(to, asset))["fields"]!.ToJsonString());
    }

    [Fact]
    public async Task A_set_step_about_an_image_goes_when_the_image_gets_a_step_of_its_own()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var sha = Sha(Convert.FromBase64String(Png));
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + Article("art", """{ $asset: "@files/dot.png", alt: One }""")
            + $"  - set: {asset}\n    fields: {{ alt: Two }}\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        await UpdateAsync(cli, asset, "blob", new JsonObject
        {
            ["sha256"] = sha,
            ["name"] = "dot.png",
            ["focalPoint"] = new JsonObject { ["x"] = 0.5, ["y"] = 0.5 },
        });
        await ConfirmedAsync(cli, "publish", asset);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var image = steps.Single(s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
        Assert.Equal("Two", (string?)image["fields"]!["alt"]);
        Assert.Equal(0.5, (double?)image["fields"]!["blob"]!["focalPoint"]!["x"]);
        Assert.DoesNotContain(steps, s => s["set"] is JsonValue value && value.TryGetValue<string>(out var id) && id == asset);
        var fields = (await GetAsync(cli, asset))["fields"]!.ToJsonString();
        var first = await File.ReadAllTextAsync(plan, Ct);
        (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.Equal(first, await File.ReadAllTextAsync(plan, Ct));
        (await cli.RunAsync("apply", plan)).Ok();
        Assert.Equal(fields, (await GetAsync(cli, asset))["fields"]!.ToJsonString());

        var (to, _) = await SessionAsync(target);
        using var toSession = to;
        (await to.RunAsync("apply", plan)).Ok();
        Assert.Equal(fields, (await GetAsync(to, asset))["fields"]!.ToJsonString());
    }

    [Fact]
    public async Task An_image_export_reads_each_locale_once()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal + Article("art", """{ $asset: "@files/dot.png", alt: Dot }""")));
        (await cli.RunAsync("apply", plan)).Ok();
        var asset = AssetId(Convert.FromBase64String(Png));
        var sha = Sha(Convert.FromBase64String(Png));
        await UpdateAsync(cli, asset, "alt", JsonValue.Create("Prikk"), "nb");
        await UpdateAsync(cli, asset, "blob", new JsonObject
        {
            ["sha256"] = sha,
            ["name"] = "dot.png",
            ["focalPoint"] = new JsonObject { ["x"] = 0.5, ["y"] = 0.5 },
        });
        await ConfirmedAsync(cli, "publish", asset);
        cli.Requests.Clear();

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var reads = cli.Requests.Where(r => r.Contains($"/entries/{asset}", StringComparison.OrdinalIgnoreCase)
            && r.Contains("locale=nb", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Single(reads);
    }

    private static async Task UpdateAsync(CliSession cli, string id, string field, JsonNode? value, string? locale = null)
    {
        var input = new JsonObject { ["entry"] = id, ["set"] = new JsonObject { [field] = value } };
        if (locale is not null)
        {
            input["locale"] = locale;
        }
        (await cli.RunAsync("op", "entries.update", "--input", input.ToJsonString())).Ok();
    }

    private sealed class DefaultImageModel : IContentModel
    {
        private const string Hash = "sha256:defaultimage00000000000000000000";

        public static ContentModel Model { get; } = Make();

        private static ContentModel Make()
        {
            var manifest = JsonNode.Parse(ExampleModel.ManifestJson)!.AsObject();
            manifest["types"]!.AsArray().Single(t => (string)t!["key"]! == "image")!["fields"]!.AsArray().Add(new JsonObject
            {
                ["key"] = "credit", ["kind"] = "text", ["format"] = null, ["required"] = false, ["nullable"] = true, ["localized"] = false,
                ["default"] = "Photo", ["constraints"] = new JsonObject(), ["builtIn"] = false,
            });
            manifest["hash"] = Hash;
            return new ContentModel(manifest.ToJsonString(), Hash, ExampleModel.Model.Types, ExampleModel.Model.Sites);
        }
    }

    private sealed class RenamedImageModel : IContentModel
    {
        private const string Hash = "sha256:renamedimage00000000000000000000";

        public static ContentModel Model { get; } = Make();

        private static ContentModel Make()
        {
            var manifest = JsonNode.Parse(ExampleModel.ManifestJson)!.AsObject();
            var caption = manifest["types"]!.AsArray().Single(t => (string)t!["key"]! == "image")!["fields"]!.AsArray()
                .OfType<JsonObject>().Single(f => (string?)f["key"] == "caption");
            caption["renamedFrom"] = new JsonArray("oldCaption");
            manifest["hash"] = Hash;
            return new ContentModel(manifest.ToJsonString(), Hash, ExampleModel.Model.Types, ExampleModel.Model.Sites);
        }
    }

    private sealed class RenamedFieldsModel : IContentModel
    {
        private const string Hash = "sha256:renamedfields00000000000000000";

        public static ContentModel Model { get; } = Make();

        private static ContentModel Make()
        {
            var manifest = JsonNode.Parse(ExampleModel.ManifestJson)!.AsObject();
            var types = manifest["types"]!.AsArray();
            var caption = types.Single(t => (string)t!["key"]! == "image")!["fields"]!.AsArray()
                .OfType<JsonObject>().Single(f => (string?)f["key"] == "caption");
            caption["renamedFrom"] = new JsonArray("oldCaption");
            var quote = types.Single(t => (string)t!["key"]! == "quote");
            var text = quote!["fields"]!.AsArray().OfType<JsonObject>().Single(f => (string?)f["key"] == "text");
            text["renamedFrom"] = new JsonArray("oldText");
            var article = types.Single(t => (string)t!["key"]! == "article")!;
            var sections = article["fields"]!.AsArray().OfType<JsonObject>().Single(f => (string?)f["key"] == "sections");
            sections["renamedFrom"] = new JsonArray("oldSections");
            var seoField = article["fields"]!.AsArray().OfType<JsonObject>().Single(f => (string?)f["key"] == "seo");
            seoField["renamedFrom"] = new JsonArray("oldSeo");
            var seo = manifest["objects"]!.AsArray().OfType<JsonObject>().Single(o => (string?)o["name"] == "SeoMeta")!;
            var title = seo["fields"]!.AsArray().OfType<JsonObject>().Single(f => (string?)f["key"] == "title");
            title["renamedFrom"] = new JsonArray("oldTitle");
            var source = manifest["objects"]!.AsArray().OfType<JsonObject>().Single(o => (string?)o["name"] == "FactSource")!;
            source["fields"]!.AsArray().OfType<JsonObject>().Single(f => (string?)f["key"] == "name")["renamedFrom"] = new JsonArray("oldName");
            quote["fields"]!.AsArray().OfType<JsonObject>().Single(f => (string?)f["key"] == "attribution")["renamedFrom"] = new JsonArray("oldAttribution");
            manifest["hash"] = Hash;
            return new ContentModel(manifest.ToJsonString(), Hash, ExampleModel.Model.Types, ExampleModel.Model.Sites);
        }
    }

    [Fact]
    public async Task Renamed_fields_are_written_under_the_plans_keys_in_create_sets_components_and_objects()
    {
        await using var source = await SampleHost.StartAsync<RenamedFieldsModel>();
        await using var target = await SampleHost.StartAsync<RenamedFieldsModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + "  - create: image\n    key: pic\n    fields: { blob: { $blob: \"@files/dot.png\" }, alt: Dot, oldCaption: Old }\n"
            + "  - set: { $key: pic }\n    locale: nb\n    fields: { alt: Prikk, oldCaption: Gammel }\n"
            + "  - create: article\n    key: art\n    site: main\n    fields:\n"
            + "      slug: art\n      heading: Art\n      publishedOn: 2026-01-02\n"
            + "      oldSections:\n"
            + "        - type: quote\n"
            + "          key: q1\n"
            + "          fields: { text: Quoted, attribution: By }\n"
            + "      oldSeo: { title: Seo, description: Desc, noIndex: false }\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        var asset = Id("pic");
        Assert.Equal("Old", (string?)(await GetAsync(cli, asset))["fields"]!["caption"]);
        Assert.Equal("Gammel", (string?)(await cli.RunAsync("get", asset, "--locale", "nb", "--full")).Ok().Data!["fields"]!["caption"]);
        var article = await GetAsync(cli, Id("art"));
        Assert.Equal("Quoted", (string?)article["fields"]!["sections"]![0]!["fields"]!["text"]);
        Assert.Equal("Seo", (string?)article["fields"]!["seo"]!["title"]);
        var before = await File.ReadAllTextAsync(plan, Ct);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));
        var unchanged = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var unchangedImage = unchanged.Single(s => (string?)s["key"] == "pic");
        Assert.Equal("Old", (string?)unchangedImage["fields"]!["oldCaption"]);
        Assert.False(unchangedImage["fields"]!.AsObject().ContainsKey("caption"));
        var unchangedSet = unchanged.Single(s => s["set"] is JsonObject set && (string?)set["$key"] == "pic" && (string?)s["locale"] == "nb");
        Assert.Equal("Gammel", (string?)unchangedSet["fields"]!["oldCaption"]);
        Assert.False(unchangedSet["fields"]!.AsObject().ContainsKey("caption"));
        var unchangedArticle = unchanged.Single(s => (string?)s["key"] == "art");
        Assert.Equal("Quoted", (string?)unchangedArticle["fields"]!["oldSections"]![0]!["fields"]!["text"]);
        Assert.False(unchangedArticle["fields"]!.AsObject().ContainsKey("sections"));
        Assert.Equal("Seo", (string?)unchangedArticle["fields"]!["oldSeo"]!["title"]);
        Assert.False(unchangedArticle["fields"]!.AsObject().ContainsKey("seo"));

        await UpdateAsync(cli, asset, "caption", JsonValue.Create("New"));
        await UpdateAsync(cli, asset, "caption", JsonValue.Create("Ny"), "nb");
        await ConfirmedAsync(cli, "publish", asset);
        var sections = (JsonArray)article["fields"]!["sections"]!.DeepClone();
        sections[0]!["fields"]!["text"] = "Changed quote";
        var seo = (JsonObject)article["fields"]!["seo"]!.DeepClone();
        seo["title"] = "Changed seo";
        var edit = new JsonObject { ["entry"] = Id("art"), ["set"] = new JsonObject { ["sections"] = sections, ["seo"] = seo } };
        (await cli.RunAsync("op", "entries.update", "--input", edit.ToJsonString())).Ok();
        await ConfirmedAsync(cli, "publish", Id("art"));

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var image = steps.Single(s => (string?)s["key"] == "pic");
        Assert.Equal("New", (string?)image["fields"]!["oldCaption"]);
        Assert.False(image["fields"]!.AsObject().ContainsKey("caption"));
        var set = steps.Single(s => s["set"] is JsonObject target && (string?)target["$key"] == "pic" && (string?)s["locale"] == "nb");
        Assert.Equal("Ny", (string?)set["fields"]!["oldCaption"]);
        Assert.False(set["fields"]!.AsObject().ContainsKey("caption"));
        var art = steps.Single(s => (string?)s["key"] == "art");
        var quote = art["fields"]!["oldSections"]![0]!["fields"]!;
        Assert.Equal("Changed quote", (string?)quote["text"]);
        Assert.False(art["fields"]!.AsObject().ContainsKey("sections"));
        Assert.Equal("By", (string?)quote["attribution"]);
        var exportedSeo = art["fields"]!["oldSeo"]!;
        Assert.Equal("Changed seo", (string?)exportedSeo["title"]);
        Assert.False(art["fields"]!.AsObject().ContainsKey("seo"));
        Assert.Equal("Desc", (string?)exportedSeo["description"]);
        Assert.Equal(false, (bool?)exportedSeo["noIndex"]);

        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        (await to.RunAsync("apply", plan)).Ok();
        Assert.Equal("New", (string?)(await GetAsync(to, asset))["fields"]!["caption"]);
        Assert.Equal("Ny", (string?)(await to.RunAsync("get", asset, "--locale", "nb", "--full")).Ok().Data!["fields"]!["caption"]);
        var copied = await GetAsync(to, Id("art"));
        Assert.Equal("Changed quote", (string?)copied["fields"]!["sections"]![0]!["fields"]!["text"]);
        Assert.Equal("Changed seo", (string?)copied["fields"]!["seo"]!["title"]);
    }

    [Fact]
    public async Task Renamed_fields_inside_components_and_objects_are_written_under_their_current_keys()
    {
        await using var source = await SampleHost.StartAsync<RenamedFieldsModel>();
        await using var target = await SampleHost.StartAsync<RenamedFieldsModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var canonical = Plan(
            Page("front") + Journal
            + "  - create: article\n    key: art\n    site: main\n    fields:\n"
            + "      slug: art\n      heading: Art\n      publishedOn: 2026-01-02\n"
            + "      sections:\n"
            + "        - type: quote\n"
            + "          key: q1\n"
            + "          fields: { text: Quoted, attribution: By }\n"
            + "      body:\n"
            + "        type: doc\n"
            + "        attrs: { schemaVersion: 1 }\n"
            + "        content:\n"
            + "          - type: component\n"
            + "            attrs: { key: b1, componentType: quote, fields: { text: In doc, attribution: By } }\n"
            + "      seo: { title: Seo, description: Desc, noIndex: false }\n");
        var plan = await WriteAsync(folder, "plan.yaml", canonical);
        (await cli.RunAsync("apply", plan)).Ok();
        var old = canonical
            .Replace("fields: { text: Quoted, attribution: By }", "fields: { oldText: Quoted, attribution: By }", StringComparison.Ordinal)
            .Replace("fields: { text: In doc, attribution: By }", "fields: { oldText: In doc, attribution: By }", StringComparison.Ordinal)
            .Replace("seo: { title: Seo,", "seo: { oldTitle: Seo,", StringComparison.Ordinal);
        await File.WriteAllTextAsync(plan, old, Ct);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var unchanged = await File.ReadAllTextAsync(plan, Ct);
        Assert.DoesNotContain("oldText", unchanged, StringComparison.Ordinal);
        Assert.DoesNotContain("oldTitle", unchanged, StringComparison.Ordinal);
        var unchangedArticle = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["key"] == "art")["fields"]!;
        Assert.Equal("Quoted", (string?)unchangedArticle["sections"]![0]!["fields"]!["text"]);
        var unchangedDoc = unchangedArticle["body"]!["content"]![0]!["attrs"]!["fields"]!;
        Assert.Equal("In doc", (string?)unchangedDoc["text"]);
        Assert.False(unchangedDoc.AsObject().ContainsKey("oldText"));
        Assert.Equal("Seo", (string?)unchangedArticle["seo"]!["title"]);
        var sourceFields = (await GetAsync(cli, Id("art")))["fields"]!.ToJsonString();
        (await cli.RunAsync("apply", plan)).Ok();
        Assert.Equal(sourceFields, (await GetAsync(cli, Id("art")))["fields"]!.ToJsonString());
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        File.Copy(plan, Path.Combine(toFolder, "plan.yaml"), overwrite: true);
        (await to.RunAsync("apply", Path.Combine(toFolder, "plan.yaml"))).Ok();
        Assert.Equal(sourceFields, (await GetAsync(to, Id("art")))["fields"]!.ToJsonString());

        var article = await GetAsync(cli, Id("art"));
        var sections = (JsonArray)article["fields"]!["sections"]!.DeepClone();
        sections[0]!["fields"]!["text"] = "Changed quote";
        var seo = (JsonObject)article["fields"]!["seo"]!.DeepClone();
        seo["title"] = "Changed seo";
        var edit = new JsonObject { ["entry"] = Id("art"), ["set"] = new JsonObject { ["sections"] = sections, ["seo"] = seo } };
        (await cli.RunAsync("op", "entries.update", "--input", edit.ToJsonString())).Ok();
        await ConfirmedAsync(cli, "publish", Id("art"));

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var exported = steps.Single(s => (string?)s["key"] == "art")["fields"]!;
        var quote = exported["sections"]![0]!["fields"]!;
        Assert.Equal("Changed quote", (string?)quote["text"]);
        Assert.False(quote.AsObject().ContainsKey("oldText"));
        Assert.Equal("By", (string?)quote["attribution"]);
        var exportedDoc = exported["body"]!["content"]![0]!["attrs"]!["fields"]!;
        Assert.Equal("In doc", (string?)exportedDoc["text"]);
        Assert.False(exportedDoc.AsObject().ContainsKey("oldText"));
        var exportedSeo = exported["seo"]!;
        Assert.Equal("Changed seo", (string?)exportedSeo["title"]);
        Assert.False(exportedSeo.AsObject().ContainsKey("oldTitle"));
        Assert.Equal("Desc", (string?)exportedSeo["description"]);
        Assert.Equal(false, (bool?)exportedSeo["noIndex"]);
        var editedFields = (await GetAsync(cli, Id("art")))["fields"]!.ToJsonString();
        (await cli.RunAsync("apply", plan)).Ok();
        Assert.Equal(editedFields, (await GetAsync(cli, Id("art")))["fields"]!.ToJsonString());
        await NothingChangesAsync(cli, plan);
        var (toEdited, toEditedFolder) = await SessionAsync(target);
        using var toEditedSession = toEdited;
        File.Copy(plan, Path.Combine(toEditedFolder, "plan.yaml"), overwrite: true);
        (await toEdited.RunAsync("apply", Path.Combine(toEditedFolder, "plan.yaml"))).Ok();
        Assert.Equal(editedFields, (await GetAsync(toEdited, Id("art")))["fields"]!.ToJsonString());
    }

    [Fact]
    public async Task A_dotted_path_with_an_earlier_nested_key_is_written_under_the_current_key_and_applies()
    {
        await using var source = await SampleHost.StartAsync<RenamedFieldsModel>();
        await using var target = await SampleHost.StartAsync<RenamedFieldsModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var canonical = Plan(
            Page("front") + Journal
            + "  - create: article\n    key: art\n    site: main\n    fields: { slug: art, heading: Art, publishedOn: 2026-01-02, seo: { title: B, description: Desc, noIndex: true } }\n");
        var plan = await WriteAsync(folder, "plan.yaml", canonical);
        (await cli.RunAsync("apply", plan)).Ok();
        var old = Plan(
            Page("front") + Journal
            + "  - create: article\n    key: art\n    site: main\n    fields: { slug: art, heading: Art, publishedOn: 2026-01-02, seo: { oldTitle: A, description: Desc, noIndex: true } }\n"
            + "  - set: { $key: art }\n    locale: en\n    fields: { seo.oldTitle: B }\n");
        await File.WriteAllTextAsync(plan, old, Ct);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var written = await File.ReadAllTextAsync(plan, Ct);
        Assert.DoesNotContain("seo.oldTitle", written, StringComparison.Ordinal);
        Assert.Contains("seo.title", written, StringComparison.Ordinal);
        var exported = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var create = exported.Single(s => (string?)s["create"] == "article" && (string?)s["key"] == "art");
        Assert.True(create["fields"]!["seo"]!.AsObject().ContainsKey("title"));
        Assert.False(create["fields"]!["seo"]!.AsObject().ContainsKey("oldTitle"));
        var set = exported.Single(s => s["set"] is JsonObject t && (string?)t["$key"] == "art");
        Assert.True(set["fields"]!.AsObject().ContainsKey("seo.title"));
        Assert.False(set["fields"]!.AsObject().ContainsKey("seo.oldTitle"));
        Assert.Equal("B", (string?)(await GetAsync(cli, Id("art")))["fields"]!["seo"]!["title"]);
        var sourceFields = (await GetAsync(cli, Id("art")))["fields"]!.ToJsonString();
        (await cli.RunAsync("apply", plan)).Ok();
        Assert.Equal(sourceFields, (await GetAsync(cli, Id("art")))["fields"]!.ToJsonString());
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        File.Copy(plan, Path.Combine(toFolder, "plan.yaml"), overwrite: true);
        (await to.RunAsync("apply", Path.Combine(toFolder, "plan.yaml"))).Ok();
        Assert.Equal("B", (string?)(await GetAsync(to, Id("art")))["fields"]!["seo"]!["title"]);
        Assert.Equal(true, (bool?)(await GetAsync(to, Id("art")))["fields"]!["seo"]!["noIndex"]);
    }

    [Fact]
    public async Task A_deleted_image_gets_no_step_of_its_own()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal + Article("art", """{ $asset: "@files/dot.png", alt: Dot }""")));
        var asset = AssetId(Convert.FromBase64String(Png));
        var text = Plan(Page("front") + Journal + Article("art", """{ $asset: "@files/dot.png", alt: Dot }"""));
        await File.WriteAllTextAsync(plan, text.Replace("publish: true", "  - set: " + asset + "\n    visibility: [members]\npublish: true", StringComparison.Ordinal), Ct);
        (await cli.RunAsync("apply", plan)).Ok();
        await PostAsync(host, $"entries/{asset}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") });
        (await cli.RunAsync("op", "entries.update", "--input", $"{{\"entry\":\"{Id("art")}\",\"unset\":[\"hero\"]}}")).Ok();
        await ConfirmedAsync(cli, "publish", Id("art"));
        await ConfirmedAsync(cli, "delete", asset);

        var export = (await cli.RunAsync("export", "--into", plan)).Ok();

        var exported = await ReadPlanAsync(plan);
        Assert.DoesNotContain(exported["steps"]!.AsArray().OfType<JsonObject>(), s => (string?)s["create"] == "image");
        Assert.DoesNotContain(exported["steps"]!.AsArray().OfType<JsonObject>(), s => (string?)s["set"] == asset);
        Assert.Contains(export.Envelope["meta"]!["warnings"]!.AsArray().Select(w => (string)w!), w => w.Contains(asset, StringComparison.Ordinal) && w.Contains("No step of the plan", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_image_outside_the_selection_is_left_alone()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + Article("one", """{ $asset: "@files/dot.png", alt: Dot }""")
            + "  - create: article\n    key: two\n    site: main\n    fields: { slug: two, heading: two, publishedOn: 2026-01-02 }\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        var asset = AssetId(Convert.FromBase64String(Png));
        var sha = Sha(Convert.FromBase64String(Png));
        (await cli.RunAsync("op", "entries.update", "--input",
            new JsonObject { ["entry"] = asset, ["set"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha, ["name"] = "dot.png", ["focalPoint"] = new JsonObject { ["x"] = 0.5, ["y"] = 0.5 } } } }.ToJsonString())).Ok();
        await ConfirmedAsync(cli, "publish", asset);
        var before = await File.ReadAllTextAsync(plan, Ct);

        (await cli.RunAsync("export", Id("two"), "--into", plan)).Ok();

        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));
    }

    public static TheoryData<string, string> StepsWithEarlierKeysInPathValues => new()
    {
        { "null in an object", "  - set: { $key: art }\n    fields: { factBox.source: { oldName: null } }\n" },
        { "null beside another", "  - set: { $key: art }\n    fields: { factBox.source: { link: null, oldName: null } }\n" },
        { "a value in an object", "  - set: { $key: art }\n    fields: { factBox.source: { oldName: N } }\n" },
        { "null in a keyed item", "  - set: { $key: art }\n    fields: { \"sections[k:q1]\": { type: quote, key: q1, fields: { text: Quoted, oldAttribution: null } } }\n" },
        { "a value in a keyed item", "  - set: { $key: art }\n    fields: { \"sections[k:q1]\": { type: quote, key: q1, fields: { oldText: Quoted } } }\n" },
        { "a path through a component", "  - set: { $key: art }\n    fields: { \"sections[k:q1].oldText\": Quoted }\n" },
        {
            "a path before a whole value",
            "  - set: { $key: art }\n    fields: { \"sections[k:q1].oldText\": Other }\n"
            + "  - set: { $key: art }\n    fields: { sections: [{ type: quote, key: q1, fields: { text: Quoted } }] }\n"
        },
    };

    [Theory]
    [MemberData(nameof(StepsWithEarlierKeysInPathValues))]
    public async Task An_earlier_key_in_a_paths_value_leaves_a_plan_that_applies(string name, string steps)
    {
        await using var source = await SampleHost.StartAsync<RenamedFieldsModel>();
        await using var target = await SampleHost.StartAsync<RenamedFieldsModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var create = Page("front") + Journal
            + "  - create: article\n    key: art\n    site: main\n    fields:\n      slug: art\n      heading: Art\n      publishedOn: 2026-01-02\n"
            + "      factBox: { type: factBox, key: fb, fields: { title: Facts, source: { name: N } } }\n"
            + "      sections: [{ type: quote, key: q1, fields: { text: Quoted } }]\n";
        var plan = await WriteAsync(folder, "plan.yaml", Plan(create + steps
            .Replace("oldName", "name", StringComparison.Ordinal)
            .Replace("oldText", "text", StringComparison.Ordinal)
            .Replace("oldAttribution", "attribution", StringComparison.Ordinal)));
        (await cli.RunAsync("apply", plan)).Ok();
        var stored = (await GetAsync(cli, Id("art")))["fields"]!.ToJsonString();
        await File.WriteAllTextAsync(plan, Plan(create + steps), Ct);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var written = await File.ReadAllTextAsync(plan, Ct);
        Assert.False(written.Contains("old", StringComparison.Ordinal), $"{name}:\n{written}");
        (await cli.RunAsync("apply", plan)).Ok();
        Assert.Equal(stored, (await GetAsync(cli, Id("art")))["fields"]!.ToJsonString());
        (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.Equal(written, await File.ReadAllTextAsync(plan, Ct));
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        var copy = Path.Combine(toFolder, "plan.yaml");
        File.Copy(plan, copy, overwrite: true);
        (await to.RunAsync("apply", copy)).Ok();
        Assert.Equal(stored, (await GetAsync(to, Id("art")))["fields"]!.ToJsonString());
    }

    [Fact]
    public async Task A_renamed_field_in_asset_values_is_written_under_its_plan_key()
    {
        await using var source = await SampleHost.StartAsync<RenamedImageModel>();
        await using var target = await SampleHost.StartAsync<RenamedImageModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal + Article("art", """{ $asset: "@files/dot.png", alt: Dot, oldCaption: Old }""")));
        (await cli.RunAsync("apply", plan)).Ok();
        var asset = AssetId(Convert.FromBase64String(Png));
        Assert.Equal("Old", (string?)(await GetAsync(cli, asset))["fields"]!["caption"]);
        (await cli.RunAsync("op", "entries.update", "--input",
            new JsonObject { ["entry"] = asset, ["set"] = new JsonObject { ["caption"] = "New" } }.ToJsonString())).Ok();
        await ConfirmedAsync(cli, "publish", asset);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var fields = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["key"] == "art")["fields"]!;
        Assert.Equal("New", (string?)fields["hero"]!["oldCaption"]);
        Assert.False(fields["hero"]!.AsObject().ContainsKey("caption"));
        await NothingChangesAsync(cli, plan);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        File.Copy(plan, Path.Combine(toFolder, "plan.yaml"));
        (await to.RunAsync("apply", Path.Combine(toFolder, "plan.yaml"))).Ok();
        Assert.Equal("New", (string?)(await GetAsync(to, asset))["fields"]!["caption"]);
    }

    [Fact]
    public async Task An_asset_value_nested_in_a_component_rich_text_and_a_list_follows_the_image_edit()
    {
        await using var source = await SampleHost.StartAsync<GalleryModel>();
        await using var target = await SampleHost.StartAsync<GalleryModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = Path.Combine(folder, "plan.json");
        await File.WriteAllTextAsync(plan, new JsonObject
        {
            ["version"] = 1, ["namespace"] = Namespace, ["changeset"] = new JsonObject { ["title"] = "Nested" }, ["publish"] = true,
            ["steps"] = new JsonArray(
                new JsonObject { ["create"] = "landingPage", ["key"] = "front", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "front", ["heading"] = "front" } },
                new JsonObject
                {
                    ["create"] = "newsPage", ["key"] = "news", ["site"] = "main", ["parent"] = new JsonObject { ["$key"] = "front" },
                    ["fields"] = new JsonObject { ["slug"] = "news", ["heading"] = "News" },
                },
                new JsonObject
                {
                    ["create"] = "siteSettings", ["key"] = "settings", ["site"] = "main",
                    ["fields"] = new JsonObject { ["newsPage"] = new JsonObject { ["$key"] = "news" } },
                },
                new JsonObject
                {
                    ["create"] = "article", ["key"] = "art", ["site"] = "main",
                    ["fields"] = new JsonObject
                    {
                        ["slug"] = "art", ["heading"] = "Art", ["publishedOn"] = "2026-01-02",
                        ["sections"] = new JsonArray(new JsonObject
                        {
                            ["type"] = "hero", ["key"] = "h1",
                            ["fields"] = new JsonObject { ["headline"] = "H1", ["art"] = new JsonObject { ["$asset"] = "@files/dot.png", ["alt"] = "InComponent" } },
                        }),
                        ["body"] = new JsonObject
                        {
                            ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
                            ["content"] = new JsonArray(new JsonObject
                            {
                                ["type"] = "component",
                                ["attrs"] = new JsonObject
                                {
                                    ["key"] = "q1", ["componentType"] = "quote",
                                    ["fields"] = new JsonObject
                                    {
                                        ["text"] = "Q1", ["attribution"] = "By",
                                        ["art"] = new JsonObject { ["$asset"] = "@files/dot.png", ["alt"] = "InText" },
                                        ["extraList"] = new JsonArray(),
                                    },
                                },
                            }),
                        },
                        ["gallery"] = new JsonArray(new JsonObject { ["$asset"] = "@files/dot.png", ["alt"] = "InList" }),
                    },
                }),
        }.ToJsonString(), Ct);
        (await cli.RunAsync("apply", plan)).Ok();
        var asset = AssetId(Convert.FromBase64String(Png));
        await EditAsync(cli, asset, "alt=Edited");

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var exported = JsonNode.Parse(await File.ReadAllTextAsync(plan, Ct))!.AsObject();
        var fields = exported["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["key"] == "art")["fields"]!;
        Assert.Equal("InComponent", (string?)fields["sections"]![0]!["fields"]!["art"]!["alt"]);
        Assert.Equal("InText", (string?)fields["body"]!["content"]![0]!["attrs"]!["fields"]!["art"]!["alt"]);
        Assert.Equal("Edited", (string?)fields["gallery"]![0]!["alt"]);
        Assert.All(new[] { fields["sections"]![0]!["fields"]!["art"]!, fields["body"]!["content"]![0]!["attrs"]!["fields"]!["art"]!, fields["gallery"]![0]! }, a => Assert.NotNull(a["$asset"]));
        await NothingChangesAsync(cli, plan);
        var before = (await GetAsync(cli, Id("art")))["fields"]!.ToJsonString();
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        File.Copy(plan, Path.Combine(toFolder, "plan.json"));
        (await to.RunAsync("apply", Path.Combine(toFolder, "plan.json"))).Ok();
        Assert.Equal(before, (await GetAsync(to, Id("art")))["fields"]!.ToJsonString());
        Assert.Equal("Edited", (string?)(await GetAsync(to, asset))["fields"]!["alt"]);
    }

    [Fact]
    public async Task A_field_cleared_on_the_site_is_written_null_in_the_asset_value()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal + Article("art", """{ $asset: "@files/dot.png", alt: Dot, caption: Note }""")));
        (await cli.RunAsync("apply", plan)).Ok();
        var asset = AssetId(Convert.FromBase64String(Png));
        (await cli.RunAsync("op", "entries.update", "--input",
            new JsonObject { ["entry"] = asset, ["set"] = new JsonObject { ["alt"] = null, ["caption"] = null } }.ToJsonString())).Ok();
        await ConfirmedAsync(cli, "publish", asset);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var fields = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["key"] == "art")["fields"]!;
        Assert.True(fields["hero"]!.AsObject().ContainsKey("alt"));
        Assert.Null(fields["hero"]!["alt"]);
        Assert.True(fields["hero"]!.AsObject().ContainsKey("caption"));
        Assert.Null(fields["hero"]!["caption"]);
        await NothingChangesAsync(cli, plan);
        var first = await File.ReadAllTextAsync(plan, Ct);
        (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.Equal(first, await File.ReadAllTextAsync(plan, Ct));
    }

    [Fact]
    public async Task A_field_with_a_default_is_left_out_and_kept_on_an_own_step()
    {
        await using var source = await SampleHost.StartAsync<DefaultImageModel>();
        await using var target = await SampleHost.StartAsync<DefaultImageModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal + Article("art", """{ $asset: "@files/dot.png", alt: Dot }""")));
        (await cli.RunAsync("apply", plan)).Ok();
        var asset = AssetId(Convert.FromBase64String(Png));
        Assert.Equal("Photo", (string?)(await GetAsync(cli, asset))["fields"]!["credit"]);
        var before = await File.ReadAllTextAsync(plan, Ct);
        (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));

        var sha = Sha(Convert.FromBase64String(Png));
        (await cli.RunAsync("op", "entries.update", "--input",
            new JsonObject { ["entry"] = asset, ["set"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha, ["name"] = "dot.png", ["focalPoint"] = new JsonObject { ["x"] = 0.5, ["y"] = 0.5 } } } }.ToJsonString())).Ok();
        await ConfirmedAsync(cli, "publish", asset);
        (await cli.RunAsync("export", "--into", plan)).Ok();
        var image = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["create"] == "image");
        Assert.False(image["fields"]!.AsObject().ContainsKey("credit"));
        await NothingChangesAsync(cli, plan);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        File.Copy(plan, Path.Combine(toFolder, "plan.yaml"));
        (await to.RunAsync("apply", Path.Combine(toFolder, "plan.yaml"))).Ok();
        Assert.Equal("Photo", (string?)(await GetAsync(to, asset))["fields"]!["credit"]);
    }

    [Fact]
    public async Task The_visibility_of_an_image_that_gets_its_own_step_goes_on_its_create_step()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal + Article("art", """{ $asset: "@files/dot.png", alt: Dot }""")));
        (await cli.RunAsync("apply", plan)).Ok();
        var asset = AssetId(Convert.FromBase64String(Png));
        await PostAsync(source, $"entries/{asset}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") });
        var sha = Sha(Convert.FromBase64String(Png));
        (await cli.RunAsync("op", "entries.update", "--input",
            new JsonObject { ["entry"] = asset, ["set"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha, ["name"] = "dot.png", ["focalPoint"] = new JsonObject { ["x"] = 0.5, ["y"] = 0.5 } } } }.ToJsonString())).Ok();
        await ConfirmedAsync(cli, "publish", asset);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var image = steps.Single(s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
        Assert.Equal("[\"members\"]", image["visibility"]!.ToJsonString());
        Assert.DoesNotContain(steps, s => s["set"] is JsonValue value && value.TryGetValue<string>(out var targetId) && targetId == asset);
        await NothingChangesAsync(cli, plan);
        var (to, _) = await SessionAsync(target);
        using var toSession = to;
        (await to.RunAsync("apply", plan)).Ok();
        Assert.Equal("[\"members\"]", (await GetAsync(to, asset))["sys"]!["visibility"]!.ToJsonString());
    }

    [Fact]
    public async Task Noncanonical_scalar_values_keep_an_unchanged_plan_unchanged()
    {
        await using var host = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: landingPage\n    key: front\n    site: main\n    fields:\n"
            + "      slug: home\n      heading: Home\n      publishedOn: 2026-01-02\n"
            + "      opensAt: \"09:30\"\n"
            + "      eventStart: \"2026-01-02T03:04:05+01:00\"\n"
            + "      price: \"1.50\"\n"
            + "      readingMinutes: 5.0\n"
            + "      rating: 1.50\n"
            + "      status: live\n"
            + "      scores: [1.0, 2.0]\n"
            + "      history: [live]\n"
            + "      extra: { a: null, b: 1.0 }\n"));
        (await cli.RunAsync("apply", plan)).Ok();
        var before = await File.ReadAllTextAsync(plan, Ct);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));
        await NothingChangesAsync(cli, plan);
    }
}
