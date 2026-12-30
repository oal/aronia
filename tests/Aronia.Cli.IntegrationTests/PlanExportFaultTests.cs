using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Cli.Content;
using Aronia.Cli.Plans;
using Aronia.Testing;
using Example.Model;

namespace Aronia.Cli.IntegrationTests;

/// <summary>
/// Faults of <c>aronia export</c> and <c>aronia export --into</c> (issues 849 to 858): an export leaves the folder as it was
/// when it fails, exports every file and translation the host has, and writes a plan an empty host takes and the host it
/// came from changes nothing under.
/// </summary>
public sealed class PlanExportFaultTests
{
    private const string Namespace = "7a1f4c2d-9b3e-4f8a-b6d5-0c1e2f3a4b5c";
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";
    private const string Png2 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Id(string key) => Aronia.Plans.DeterministicId.Create(Guid.Parse(Namespace), key).ToString();

    private static string Sha(byte[] file) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(file));

    private static string AssetId(byte[] file) => Id("asset:" + Sha(file));

    private static string Plan(string steps, bool publish = true) =>
        $"version: 1\nnamespace: {Namespace}\nchangeset: {{ title: Faults }}\nsteps:\n{steps}publish: {(publish ? "true" : "false")}\n";

    private static string Page(string key, string rest = "", string parent = "front") =>
        $"  - create: landingPage\n    key: {key}\n    site: main\n{(key == parent ? "" : $"    parent: {{ $key: {parent} }}\n")}{rest}    fields: {{ slug: {key}, heading: {key} }}\n";

    private static readonly string Journal =
        "  - create: newsPage\n    key: news\n    site: main\n    parent: { $key: front }\n    fields: { slug: news, heading: News }\n"
        + "  - create: siteSettings\n    key: settings\n    site: main\n    fields: { newsPage: { $key: news } }\n";

    private static string DocsPage(string key, string rest = "", string parent = "front") =>
        $"  - create: landingPage\n    key: {key}\n    site: docs\n{(key == parent ? "" : $"    parent: {{ $key: {parent} }}\n")}{rest}    fields: {{ slug: {key}, heading: {key}, publishedOn: 2026-01-01 }}\n";

    private const string KariCreate = "  - create: author\n    key: kari\n    fields: { name: Kari }\n";

    private static string DocsArticle(string key, string locale, string hero) =>
        $"  - create: article\n    key: {key}\n    site: docs\n    parent: {{ $key: front }}\n    locale: {locale}\n    fields: {{ slug: {key}, heading: {key}, publishedOn: 2026-01-02, author: {{ $key: kari }}, hero: {hero} }}\n";

    private static string TranslationWarning(string kind, string id, string locale) =>
        $"The {kind} {id} has a '{locale}' translation that the plan doesn't make.";

    private static List<string> Warnings(CliRun run) =>
        [.. (run.Envelope["meta"]?["warnings"]?.AsArray().Select(w => (string)w!) ?? [])];

    private static List<string> TranslationWarnings(CliRun run) =>
        [.. Warnings(run).Where(w => w.Contains("translation", StringComparison.Ordinal))];

    private static List<string> Locales(JsonNode entry) =>
        [.. entry["sys"]?["locales"]?.AsArray().Select(l => (string)l!) ?? []];

    private static string Article(string key, string hero) =>
        $"  - create: article\n    key: {key}\n    site: main\n    fields: {{ slug: {key}, heading: {key}, publishedOn: 2026-01-02, hero: {hero} }}\n";

    private static async Task ConfirmedAsync(CliSession cli, params string[] args)
    {
        var first = await cli.RunAsync(args);
        if (first.Exit != 0)
        {
            (await cli.RunAsync([.. args, "--confirm", (string)first.Problem["details"]!["confirmToken"]!])).Ok();
        }
    }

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
        await File.WriteAllBytesAsync(Path.Combine(folder, "files", "two.png"), Convert.FromBase64String(Png2), Ct);
        return (cli, folder);
    }

    private static async Task<string> WriteAsync(string folder, string name, string text)
    {
        var path = Path.Combine(folder, name);
        await File.WriteAllTextAsync(path, text, Ct);
        return path;
    }

    private static async Task ApplyAndPublishAsync(CliSession cli, string plan)
    {
        var applied = await cli.RunAsync("apply", plan);
        if (applied.Exit != 0 && applied.Problem["details"]?["confirmToken"] is JsonValue token && token.TryGetValue<string>(out var confirm))
        {
            applied = await cli.RunAsync("apply", plan, "--confirm", confirm);
        }
        applied.Ok();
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

    private static async Task<JsonNode> GetAsync(CliSession cli, string id, string? locale = null)
    {
        var args = locale is null ? new[] { "get", id, "--full" } : ["get", id, "--locale", locale, "--full"];
        return (await cli.RunAsync(args)).Ok().Data!;
    }

    private static async Task<JsonObject> ReadPlanAsync(string path) =>
        Yaml.Parse(await File.ReadAllTextAsync(path, Ct), path)!.AsObject();

    private static async Task UpdateAsync(CliSession cli, string id, JsonObject set, string? locale = null)
    {
        var input = new JsonObject { ["entry"] = id, ["set"] = set.DeepClone() };
        if (locale is not null)
        {
            input["locale"] = locale;
        }
        (await cli.RunAsync("op", "entries.update", "--input", input.ToJsonString())).Ok();
    }

    private static async Task<Dictionary<string, byte[]>> SnapshotAsync(string folder)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
        {
            result[Path.GetRelativePath(folder, file).Replace('\\', '/')] = await File.ReadAllBytesAsync(file, Ct);
        }
        return result;
    }

    private static void AssertSameFiles(Dictionary<string, byte[]> before, Dictionary<string, byte[]> after, string message)
    {
        Assert.True(before.Keys.Order(StringComparer.Ordinal).SequenceEqual(after.Keys.Order(StringComparer.Ordinal)),
            $"{message}: files changed: before [{string.Join(", ", before.Keys)}], after [{string.Join(", ", after.Keys)}]");
        foreach (var (name, bytes) in before)
        {
            Assert.True(bytes.AsSpan().SequenceEqual(after[name]), $"{message}: {name} changed");
        }
    }

    private static void SetMode(string path, UnixFileMode mode)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, mode);
        }
    }

    // #849: a failed export leaves the folder as it was.
    [Fact]
    public async Task A_failed_export_removes_the_file_it_downloaded_and_keeps_the_files_that_were_there()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(Page("front") + Journal + Article("art", """{ $asset: "@files/dot.png", alt: Dot }""")));
        await ApplyAndPublishAsync(cli, plan);
        var asset = AssetId(Convert.FromBase64String(Png));
        var outFolder = Directory.CreateDirectory(Path.Combine(folder, "out")).FullName;
        Directory.CreateDirectory(Path.Combine(outFolder, "files"));
        var oldFile = Path.Combine(outFolder, "files", $"{Sha(Convert.FromBase64String(Png))[..8]}-dot.png");
        await File.WriteAllTextAsync(oldFile, "old", Ct);
        await File.WriteAllTextAsync(Path.Combine(outFolder, "keep.txt"), "keep", Ct);
        var before = await SnapshotAsync(outFolder);

        var export = await cli.RunAsync("export", asset, "no-such-entry", "-o", outFolder);

        Assert.NotEqual(0, export.Exit);
        AssertSameFiles(before, await SnapshotAsync(outFolder), "failed export --out");
        Assert.False(File.Exists(Path.Combine(outFolder, "plan.yaml")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_failed_export_into_leaves_the_plan_the_texts_and_the_files_as_they_were(bool textWriteFails)
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        Directory.CreateDirectory(Path.Combine(folder, "texts"));
        await File.WriteAllTextAsync(Path.Combine(folder, "texts", "body.md"), "Original line.\n", Ct);
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + Article("art", """{ $asset: "@files/dot.png", alt: Dot }""")
            + "  - set: { $key: art }\n    fields: { body: { $markdown: \"@texts/body.md\" } }\n"));
        await ApplyAndPublishAsync(cli, plan);
        await EditAsync(cli, AssetId(Convert.FromBase64String(Png)), "alt=Edited");
        // Change the blob in the shared draft so the export downloads a new file, and change the text so it writes the file.
        (await cli.RunAsync("upload", Path.Combine(folder, "files", "two.png"))).Ok();
        await UpdateAsync(cli, AssetId(Convert.FromBase64String(Png)), new JsonObject
        {
            ["blob"] = new JsonObject { ["sha256"] = Sha(Convert.FromBase64String(Png2)), ["name"] = "two.png" },
        });
        await ConfirmedAsync(cli, "publish", AssetId(Convert.FromBase64String(Png)));
        (await cli.RunAsync("set", Id("art"), "body=New text", "--shared")).Ok();
        await File.WriteAllTextAsync(Path.Combine(folder, "files", $"{Sha(Convert.FromBase64String(Png2))[..8]}-two.png"), "old", Ct);
        var before = await SnapshotAsync(folder);
        if (textWriteFails)
        {
            var texts = Path.Combine(folder, "texts");
            SetMode(Path.Combine(texts, "body.md"), UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            SetMode(texts, UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
        else
        {
            var readOnly = Path.Combine(folder, "files");
            // The plan folder can't take the new plan, while the files folder can still take a download.
            SetMode(plan, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            SetMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
        try
        {
            var export = await cli.RunAsync("export", "--into", plan);
            Assert.NotEqual(0, export.Exit);
            AssertSameFiles(before, await SnapshotAsync(folder), textWriteFails ? "text write failed" : "plan write failed");
        }
        finally
        {
            SetMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            SetMode(Path.Combine(folder, "texts"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            SetMode(Path.Combine(folder, "texts", "body.md"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
            SetMode(plan, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private static async Task CopyPlanAsync(string sourceFolder, string planName, string targetFolder)
    {
        foreach (var directory in Directory.GetDirectories(sourceFolder, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(sourceFolder, directory);
            if (relative == "out" || relative.StartsWith("out" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                continue;
            }
            Directory.CreateDirectory(Path.Combine(targetFolder, relative));
        }
        foreach (var file in Directory.GetFiles(sourceFolder, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(sourceFolder, file);
            if (relative == "out" || relative.StartsWith("out" + Path.DirectorySeparatorChar, StringComparison.Ordinal) || relative == planName)
            {
                continue;
            }
            File.Copy(file, Path.Combine(targetFolder, relative), overwrite: true);
        }
        File.Copy(Path.Combine(sourceFolder, planName), Path.Combine(targetFolder, "plan.yaml"), overwrite: true);
    }

    private static async Task CopyOutAsync(string outFolder, string targetFolder)
    {
        foreach (var directory in Directory.GetDirectories(outFolder, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(targetFolder, Path.GetRelativePath(outFolder, directory)));
        }
        foreach (var file in Directory.GetFiles(outFolder, "*", SearchOption.AllDirectories))
        {
            File.Copy(file, Path.Combine(targetFolder, Path.GetRelativePath(outFolder, file)), overwrite: true);
        }
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Two_image_entries_with_the_same_blob_export_without_leaving_a_backup()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: image\n    key: one\n    fields: { blob: { $blob: \"@files/dot.png\" }, alt: One }\n"
            + "  - create: image\n    key: two\n    fields: { blob: { $blob: \"@files/dot.png\" }, alt: Two }\n"));
        await ApplyAndPublishAsync(cli, plan);
        var outFolder = Directory.CreateDirectory(Path.Combine(folder, "out")).FullName;
        Directory.CreateDirectory(Path.Combine(outFolder, "files"));
        var sha = Sha(Convert.FromBase64String(Png));
        var file = Path.Combine(outFolder, "files", $"{sha[..8]}-dot.png");
        await File.WriteAllTextAsync(file, "old", Ct);

        (await cli.RunAsync("export", "-o", outFolder)).Ok();

        Assert.Equal(Convert.FromBase64String(Png), await File.ReadAllBytesAsync(file, Ct));
        Assert.DoesNotContain(Directory.GetFiles(outFolder, "*", SearchOption.AllDirectories),
            f => f.Contains(".partial", StringComparison.Ordinal) || f.Contains(".backup", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failed_move_of_a_text_file_restores_the_plan_and_leaves_no_backup()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        Directory.CreateDirectory(Path.Combine(folder, "texts"));
        await File.WriteAllTextAsync(Path.Combine(folder, "texts", "body.md"), "Original line.\n", Ct);
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + Article("art", """{ $asset: "@files/dot.png", alt: Dot }""")
            + "  - set: { $key: art }\n    fields: { body: { $markdown: \"@texts/body.md\" } }\n"));
        await ApplyAndPublishAsync(cli, plan);
        (await cli.RunAsync("set", Id("art"), "body=New text", "--shared")).Ok();
        (await cli.RunAsync("set", Id("art"), "heading=New heading", "--shared")).Ok();
        var body = Path.Combine(folder, "texts", "body.md");
        File.Delete(body);
        Directory.CreateDirectory(body);
        var marker = Path.Combine(body, "keep.txt");
        await File.WriteAllTextAsync(marker, "keep", Ct);
        var before = await File.ReadAllTextAsync(plan, Ct);

        var export = await cli.RunAsync("export", "--into", plan);

        Assert.NotEqual(0, export.Exit);
        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));
        Assert.Equal("keep", await File.ReadAllTextAsync(marker, Ct));
        Assert.DoesNotContain(Directory.GetFiles(folder, "*", SearchOption.AllDirectories),
            f => f.Contains(".partial", StringComparison.Ordinal) || f.Contains(".backup", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Two_visibility_steps_about_an_image_stay_as_written_and_in_order()
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: landingPage\n    key: front\n    site: docs\n    fields: { slug: front, heading: Front, publishedOn: 2026-01-01 }\n"
            + "  - create: author\n    key: kari\n    fields: { name: Kari }\n"
            + "  - create: article\n    key: art\n    site: docs\n    parent: { $key: front }\n    fields: { slug: art, heading: Art, publishedOn: 2026-01-02, author: { $key: kari }, hero: { $asset: \"@files/dot.png\", alt: Dot } }\n"
            + $"  - set: {asset}\n    visibility: [members, staff]\n"
            + $"  - set: {asset}\n    visibility: [members]\n"));
        await ApplyAndPublishAsync(cli, plan);
        var before = await File.ReadAllTextAsync(plan, Ct);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));
    }

    [Fact]
    public async Task Set_steps_that_precede_an_images_maker_move_after_it_in_their_order()
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        await using var target = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        const string Head = "  - create: landingPage\n    key: front\n    site: docs\n    fields: { slug: front, heading: Front, publishedOn: 2026-01-01 }\n"
            + "  - create: author\n    key: kari\n    fields: { name: Kari }\n";
        const string Article = "  - create: article\n    key: art\n    site: docs\n    parent: { $key: front }\n    fields: { slug: art, heading: Art, publishedOn: 2026-01-02, author: { $key: kari }, hero: { $asset: \"@files/dot.png\", alt: Dot } }\n";
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Head + Article
            + $"  - set: {asset}\n    visibility: [members]\n"
            + $"  - set: {asset}\n    fields: {{ caption: One }}\n"));
        await ApplyAndPublishAsync(cli, plan);
        await File.WriteAllTextAsync(plan, Plan(
            Head
            + $"  - set: {asset}\n    visibility: [members]\n"
            + $"  - set: {asset}\n    fields: {{ caption: One }}\n"
            + Article), Ct);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var exported = await ReadPlanAsync(plan);
        var steps = exported["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var article = steps.FindIndex(s => (string?)s["create"] == "article");
        var visibility = steps.FindIndex(s => string.Equals((string?)s["set"], asset, StringComparison.OrdinalIgnoreCase) && s["visibility"] is not null);
        var fields = steps.FindIndex(s => string.Equals((string?)s["set"], asset, StringComparison.OrdinalIgnoreCase) && s["fields"] is not null);
        Assert.True(article >= 0 && visibility > article && fields > visibility, $"order: {article}, {visibility}, {fields}");
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal(
            (await GetAsync(cli, asset))["fields"]!.ToJsonString(),
            (await GetAsync(to, asset))["fields"]!.ToJsonString());
    }

    [Fact]
    public async Task An_unchanged_export_into_reuses_a_create_steps_blob_file_without_downloading_another()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: image\n    key: pic\n    fields: { blob: { $blob: \"@files/dot.png\" }, alt: Dot }\n"));
        await ApplyAndPublishAsync(cli, plan);
        var beforePlan = await File.ReadAllTextAsync(plan, Ct);
        var before = await SnapshotAsync(folder);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Equal(beforePlan, await File.ReadAllTextAsync(plan, Ct));
        AssertSameFiles(before, await SnapshotAsync(folder), "unchanged export of an image create step");
    }

    [Fact]
    public async Task Converting_a_created_image_after_a_locale_edit_keeps_its_later_visibility_step()
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        await using var target = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: landingPage\n    key: front\n    site: docs\n    fields: { slug: front, heading: Front, publishedOn: 2026-01-01 }\n"
            + "  - create: author\n    key: kari\n    fields: { name: Kari }\n"
            + $"  - create: image\n    id: {asset}\n    locale: nb\n    visibility: [members]\n    fields: {{ blob: {{ $blob: \"@files/dot.png\" }} }}\n"
            + "  - create: article\n    key: art\n    site: docs\n    parent: { $key: front }\n    locale: en\n    fields: { slug: art, heading: Art, publishedOn: 2026-01-02, author: { $key: kari }, hero: { $asset: \"@files/dot.png\", caption: Cap } }\n"
            + $"  - set: {asset}\n    locale: en\n    fields: {{ alt: Alt }}\n    visibility: [public]\n"));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, asset, new JsonObject { ["alt"] = "Nb alt" }, "nb");

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var first = await File.ReadAllTextAsync(plan, Ct);
        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var visibility = steps.Last(s => s["visibility"] is not null && ((string?)s["create"] == "image" || string.Equals((string?)s["set"], asset, StringComparison.OrdinalIgnoreCase)));
        Assert.Equal("[\"public\"]", visibility["visibility"]!.ToJsonString());
        (await cli.RunAsync("export", "--into", plan)).Ok();
        Assert.Equal(first, await File.ReadAllTextAsync(plan, Ct));
        var sourceContent = (await GetAsync(cli, asset))["fields"]!.ToJsonString();
        var sourceVisibility = (await GetAsync(cli, asset))["sys"]!["visibility"]!.ToJsonString();
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal(sourceContent, (await GetAsync(to, asset))["fields"]!.ToJsonString());
        Assert.Equal(sourceVisibility, (await GetAsync(to, asset))["sys"]!["visibility"]!.ToJsonString());
    }

    [Fact]
    public async Task Visibility_steps_before_a_create_step_stay_before_it_and_the_create_gets_the_site_value()
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        await using var target = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: author\n    key: kari\n    visibility: [members]\n    fields: { name: Kari }\n"));
        await ApplyAndPublishAsync(cli, plan);
        await File.WriteAllTextAsync(plan, Plan(
            "  - set: { $key: kari }\n    visibility: [staff]\n"
            + "  - set: { $key: kari }\n    visibility: [signedIn]\n"
            + "  - create: author\n    key: kari\n    visibility: [members]\n    fields: { name: Kari }\n"), Ct);
        var before = await File.ReadAllTextAsync(plan, Ct);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));
        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Equal("[\"staff\"]", steps[0]["visibility"]!.ToJsonString());
        Assert.Equal("[\"signedIn\"]", steps[1]["visibility"]!.ToJsonString());
        Assert.Equal("[\"members\"]", steps[2]["visibility"]!.ToJsonString());
        Assert.Equal("author", (string?)steps[2]["create"]);
        var visibility = (await GetAsync(cli, Id("kari")))["sys"]!["visibility"]!.ToJsonString();
        await ApplyAndPublishAsync(cli, plan);
        Assert.Equal(visibility, (await GetAsync(cli, Id("kari")))["sys"]!["visibility"]!.ToJsonString());
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal("[\"members\"]", (await GetAsync(to, Id("kari")))["sys"]!["visibility"]!.ToJsonString());
    }

    [Fact]
    public async Task Set_steps_before_a_create_step_stay_before_it_and_the_create_gets_the_site_value()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: author\n    key: kari\n    fields: { name: Kari, bio: Site }\n"));
        await ApplyAndPublishAsync(cli, plan);
        await File.WriteAllTextAsync(plan, Plan(
            "  - set: { $key: kari }\n    fields: { bio: One }\n"
            + "  - set: { $key: kari }\n    fields: { bio: Two }\n"
            + "  - create: author\n    key: kari\n    fields: { name: Kari, bio: Site }\n"), Ct);
        var before = await File.ReadAllTextAsync(plan, Ct);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));
        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Equal("One", (string?)steps[0]["fields"]!["bio"]);
        Assert.Equal("Two", (string?)steps[1]["fields"]!["bio"]);
        Assert.Equal("Site", (string?)steps[2]["fields"]!["bio"]);
        Assert.Equal("author", (string?)steps[2]["create"]);
        var site = (await GetAsync(cli, Id("kari")))["fields"]!["bio"]!.ToJsonString();
        await ApplyAndPublishAsync(cli, plan);
        Assert.Equal(site, (await GetAsync(cli, Id("kari")))["fields"]!["bio"]!.ToJsonString());
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal("Site", (string?)(await GetAsync(to, Id("kari")))["fields"]!["bio"]);
    }

    [Fact]
    public async Task Visibility_steps_before_an_images_create_step_stay_before_it_and_the_create_gets_the_site_value()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        const string Image = "  - create: image\n    id: {0}\n    visibility: [members]\n    fields: {{ blob: {{ $blob: \"@files/dot.png\" }}, alt: Dot }}\n";
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + string.Format(System.Globalization.CultureInfo.InvariantCulture, Image, asset)
            + Article("art", """{ $asset: "@files/dot.png" }""")));
        await ApplyAndPublishAsync(cli, plan);
        await File.WriteAllTextAsync(plan, Plan(
            $"  - set: {asset}\n    visibility: [public]\n"
            + $"  - set: {asset}\n    visibility: [members]\n"
            + string.Format(System.Globalization.CultureInfo.InvariantCulture, Image, asset)
            + Article("art", """{ $asset: "@files/dot.png" }""")), Ct);
        (await cli.RunAsync("export", "--into", plan)).Ok();

        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var sets = steps.Where(s => s["set"] is JsonValue value && value.TryGetValue<string>(out var id) && id == asset).ToList();
        Assert.Equal(2, sets.Count);
        Assert.Equal("[\"public\"]", sets[0]["visibility"]!.ToJsonString());
        Assert.Equal("[\"members\"]", sets[1]["visibility"]!.ToJsonString());
        Assert.Equal("[\"members\"]", steps.Single(s => (string?)s["create"] == "image")["visibility"]!.ToJsonString());
        var visibility = (await GetAsync(cli, asset))["sys"]!["visibility"]!.ToJsonString();
        await ApplyAndPublishAsync(cli, plan);
        Assert.Equal(visibility, (await GetAsync(cli, asset))["sys"]!["visibility"]!.ToJsonString());
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal("[\"members\"]", (await GetAsync(to, asset))["sys"]!["visibility"]!.ToJsonString());
    }

    [Fact]
    public async Task Set_steps_about_an_image_only_asset_values_make_move_after_its_maker_and_keep_their_order()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal + Article("art", """{ $asset: "@files/dot.png", alt: Site }""")));
        await ApplyAndPublishAsync(cli, plan);
        await File.WriteAllTextAsync(plan, Plan(
            Page("front") + Journal
            + $"  - set: {asset}\n    fields: {{ alt: One }}\n"
            + $"  - set: {asset}\n    fields: {{ alt: Two }}\n"
            + Article("art", """{ $asset: "@files/dot.png", alt: Site }""")), Ct);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var article = steps.FindIndex(s => (string?)s["create"] == "article");
        var sets = steps.Where(s => s["set"] is not null).ToList();
        Assert.Equal(2, sets.Count);
        Assert.True(article < steps.IndexOf(sets[0]) && steps.IndexOf(sets[0]) < steps.IndexOf(sets[1]));
        Assert.Equal("One", (string?)sets[0]["fields"]!["alt"]);
        Assert.Equal("Site", (string?)sets[1]["fields"]!["alt"]);
        Assert.Equal("Site", (string?)steps.Single(s => (string?)s["create"] == "article")["fields"]!["hero"]!["alt"]);
        var site = (await GetAsync(cli, asset))["fields"]!["alt"]!.ToJsonString();
        await ApplyAndPublishAsync(cli, plan);
        Assert.Equal(site, (await GetAsync(cli, asset))["fields"]!["alt"]!.ToJsonString());
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal("Site", (string?)(await GetAsync(to, asset))["fields"]!["alt"]);
    }

    // #850: an image file replaced in a draft is downloaded too, published or restricted, and no signed URL shows.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_image_file_replaced_in_a_draft_is_exported_as_complete_as_a_published_one(bool restricted)
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal + Article("art", """{ $asset: "@files/dot.png", alt: Dot }""")
            + (restricted ? $"  - set: {asset}\n    visibility: [members]\n" : "")));
        await ApplyAndPublishAsync(cli, plan);
        (await cli.RunAsync("upload", Path.Combine(folder, "files", "two.png"))).Ok();
        await UpdateAsync(cli, asset, new JsonObject
        {
            ["blob"] = new JsonObject { ["sha256"] = Sha(Convert.FromBase64String(Png2)), ["name"] = "two.png" },
        });
        var outFolder = Directory.CreateDirectory(Path.Combine(folder, "out")).FullName;

        var export = await cli.RunAsync("export", "-o", outFolder);
        export.Ok();
        Assert.DoesNotContain("access=", export.Out + export.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("sig=", export.Out + export.Error, StringComparison.Ordinal);
        var written = await ReadPlanAsync(Path.Combine(outFolder, "plan.yaml"));
        var image = written["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
        var reference = (string?)image["fields"]!["blob"]!["$blob"];
        Assert.NotNull(reference);
        Assert.Equal(Sha(Convert.FromBase64String(Png2)), Sha(await File.ReadAllBytesAsync(Path.Combine(outFolder, reference![1..]), Ct)));

        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyOutAsync(outFolder, toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        var copied = (await GetAsync(to, asset))["fields"]!;
        Assert.Equal(Sha(Convert.FromBase64String(Png2)), (string?)copied["blob"]!["sha256"]);
        Assert.Equal(
            (await GetAsync(cli, asset))["sys"]!["visibility"]!.ToJsonString(),
            (await GetAsync(to, asset))["sys"]!["visibility"]!.ToJsonString());
        Assert.Equal(restricted, (await GetAsync(to, asset))["sys"]!["visibility"]!.AsArray().Any(v => (string?)v == "members"));
    }

    // #851: a create step and an $asset value both write the image; the last one gets the edit.
    [Fact]
    public async Task An_edit_to_an_image_with_a_create_step_and_an_asset_value_goes_into_the_last_writer()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + $"  - create: image\n    key: pic\n    id: {asset}\n    fields: {{ blob: {{ $blob: \"@files/dot.png\" }}, alt: Dot }}\n"
            + Article("art", """{ $asset: "@files/dot.png", alt: Dot }""")));
        await ApplyAndPublishAsync(cli, plan);
        await EditAsync(cli, asset, "alt=Edited");

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var article = steps.Single(s => (string?)s["key"] == "art");
        Assert.Equal("Edited", (string?)article["fields"]!["hero"]!["alt"]);
        var before = (await GetAsync(cli, asset))["fields"]!.ToJsonString();
        (await cli.RunAsync("apply", plan)).Ok();
        Assert.Equal(before, (await GetAsync(cli, asset))["fields"]!.ToJsonString());
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal("Edited", (string?)(await GetAsync(to, asset))["fields"]!["alt"]);
    }

    [Fact]
    public async Task An_edit_to_an_image_whose_create_step_is_the_only_writer_goes_into_that_step()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + $"  - create: image\n    id: {asset}\n    fields: {{ blob: {{ $blob: \"@files/dot.png\" }}, alt: Dot }}\n"
            + Article("art", """{ $asset: "@files/dot.png" }""")));
        await ApplyAndPublishAsync(cli, plan);
        Assert.Equal("Dot", (string?)(await GetAsync(cli, asset))["fields"]!["alt"]);
        await EditAsync(cli, asset, "alt=Edited");

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var image = steps.Single(s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
        Assert.Equal("Edited", (string?)image["fields"]!["alt"]);
        var article = steps.Single(s => (string?)s["create"] == "article");
        Assert.False(article["fields"]!["hero"]!.AsObject().ContainsKey("alt"), article.ToJsonString());
        await NothingChangesAsync(cli, plan);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal("Edited", (string?)(await GetAsync(to, asset))["fields"]!["alt"]);
    }

    // #853: a set step about an image comes after the step that makes it, even when the plan moved the maker.
    [Theory]
    [InlineData("clear")]
    [InlineData("delete")]
    public async Task A_set_step_about_an_image_stays_after_the_step_that_makes_it(string action)
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + Article("one", """{ $asset: "@files/dot.png", alt: Dot }""")
            + $"  - set: {asset}\n    fields: {{ alt: Set }}\n"
            + Article("two", """{ $asset: "@files/dot.png", alt: Dot }""")));
        await ApplyAndPublishAsync(cli, plan);
        if (action == "clear")
        {
            await UpdateAsync(cli, Id("one"), new JsonObject { ["hero"] = null });
        }
        else
        {
            await ConfirmedAsync(cli, "delete", Id("one"));
        }

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal(
            (await GetAsync(cli, asset))["fields"]!.ToJsonString(),
            (await GetAsync(to, asset))["fields"]!.ToJsonString());
        Assert.Equal(
            (await GetAsync(cli, Id("two")))["fields"]!.ToJsonString(),
            (await GetAsync(to, Id("two")))["fields"]!.ToJsonString());
    }

    // #854: a new translation does not give an image texts it doesn't have.
    [Fact]
    public async Task A_new_translation_using_an_image_does_not_copy_texts_the_site_doesnt_have()
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        await using var target = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: landingPage\n    key: front\n    site: docs\n    fields: { slug: front, heading: Front, publishedOn: 2026-01-01 }\n"
            + "  - create: author\n    key: kari\n    fields: { name: Kari }\n"
            + "  - create: article\n    key: one\n    site: docs\n    parent: { $key: front }\n    fields: { slug: one, heading: One, publishedOn: 2026-01-02, author: { $key: kari }, hero: { $asset: \"@files/dot.png\", alt: Dot } }\n"));
        await ApplyAndPublishAsync(cli, plan);
        var asset = AssetId(Convert.FromBase64String(Png));
        (await cli.RunAsync("locale", "add", Id("one"), "nb", "--from", "en", "--shared")).Ok();
        await ConfirmedAsync(cli, "publish", Id("one"));

        (await cli.RunAsync("export", "--into", plan)).Ok();

        await NothingChangesAsync(cli, plan);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal(
            (await GetAsync(cli, asset))["fields"]!.ToJsonString(),
            (await GetAsync(to, asset))["fields"]!.ToJsonString());
        Assert.Equal(
            (await GetAsync(cli, asset))["sys"]!["locales"]!.ToJsonString(),
            (await GetAsync(to, asset))["sys"]!["locales"]!.ToJsonString());
    }

    private sealed class RenamedCaptionModel : IContentModel
    {
        private const string Hash = "sha256:renamedcaption000000000000000000";

        public static ContentModel Model { get; } = Make();

        private static ContentModel Make()
        {
            var manifest = JsonNode.Parse(Aronia.TestModel.TestModel.Model.ManifestJson)!.AsObject();
            var caption = manifest["types"]!.AsArray().Single(t => (string)t!["key"]! == "image")!["fields"]!.AsArray()
                .OfType<JsonObject>().Single(f => (string?)f["key"] == "caption");
            caption["renamedFrom"] = new JsonArray("oldCaption");
            manifest["hash"] = Hash;
            return new ContentModel(manifest.ToJsonString(), Hash, Aronia.TestModel.TestModel.Model.Types, Aronia.TestModel.TestModel.Model.Sites);
        }
    }

    [Fact]
    public async Task A_new_translation_using_an_image_omits_its_localized_fields_written_under_earlier_keys()
    {
        await using var source = await SampleHost.StartAsync<RenamedCaptionModel>();
        await using var target = await SampleHost.StartAsync<RenamedCaptionModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: landingPage\n    key: front\n    site: docs\n    fields: { slug: front, heading: Front, publishedOn: 2026-01-01 }\n"
            + "  - create: author\n    key: kari\n    fields: { name: Kari }\n"
            + "  - create: article\n    key: one\n    site: docs\n    parent: { $key: front }\n    fields: { slug: one, heading: One, publishedOn: 2026-01-02, author: { $key: kari }, hero: { $asset: \"@files/dot.png\", alt: Dot, oldCaption: Old } }\n"));
        await ApplyAndPublishAsync(cli, plan);
        var asset = AssetId(Convert.FromBase64String(Png));
        (await cli.RunAsync("locale", "add", Id("one"), "nb", "--from", "en", "--shared")).Ok();
        await ConfirmedAsync(cli, "publish", Id("one"));

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var exported = await ReadPlanAsync(plan);
        var set = exported["steps"]!.AsArray().OfType<JsonObject>()
            .Single(s => s["set"] is not null && (string?)s["locale"] == "nb");
        var hero = set["fields"]!["hero"]!.AsObject();
        Assert.False(hero.ContainsKey("oldCaption"), hero.ToJsonString());
        Assert.False(hero.ContainsKey("caption"), hero.ToJsonString());
        var localesBefore = (await GetAsync(cli, asset))["sys"]!["locales"]!.ToJsonString();
        var fieldsBefore = (await GetAsync(cli, asset))["fields"]!.ToJsonString();
        (await cli.RunAsync("apply", plan)).Ok();
        Assert.Equal(localesBefore, (await GetAsync(cli, asset))["sys"]!["locales"]!.ToJsonString());
        Assert.Equal(fieldsBefore, (await GetAsync(cli, asset))["fields"]!.ToJsonString());
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal(localesBefore, (await GetAsync(to, asset))["sys"]!["locales"]!.ToJsonString());
        Assert.Equal(fieldsBefore, (await GetAsync(to, asset))["fields"]!.ToJsonString());
    }

    private sealed class ComputedCaptionModel : IContentModel
    {
        private const string Hash = "sha256:computedcaption0000000000000000";

        public static ContentModel Model { get; } = Make();

        private static ContentModel Make()
        {
            var manifest = JsonNode.Parse(Aronia.TestModel.TestModel.Model.ManifestJson)!.AsObject();
            var image = manifest["types"]!.AsArray().Single(t => (string?)t!["key"]! == "image")!.AsObject();
            image["fields"]!.AsArray().OfType<JsonObject>().Single(f => (string?)f["key"] == "caption")!["renamedFrom"] = new JsonArray("oldCaption");
            var computed = image["computed"] as JsonArray ?? new JsonArray();
            computed.Add(new JsonObject { ["key"] = "oldCaption", ["kind"] = "text", ["format"] = null, ["nullable"] = false });
            image["computed"] = computed;
            manifest["hash"] = Hash;
            return new ContentModel(manifest.ToJsonString(), Hash, Aronia.TestModel.TestModel.Model.Types, Aronia.TestModel.TestModel.Model.Sites);
        }
    }

    [Fact]
    public async Task A_computed_values_whole_key_is_not_a_localized_field_when_an_image_is_copied_to_another_locale()
    {
        await using var source = await SampleHost.StartAsync<ComputedCaptionModel>();
        await using var target = await SampleHost.StartAsync<ComputedCaptionModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: landingPage\n    key: front\n    site: docs\n    fields: { slug: front, heading: Front, publishedOn: 2026-01-01 }\n"
            + "  - create: author\n    key: kari\n    fields: { name: Kari }\n"
            + "  - create: article\n    key: one\n    site: docs\n    parent: { $key: front }\n    fields: { slug: one, heading: One, publishedOn: 2026-01-02, author: { $key: kari }, hero: { $asset: \"@files/dot.png\", alt: Dot, oldCaption: Old } }\n"));
        await ApplyAndPublishAsync(cli, plan);
        (await cli.RunAsync("locale", "add", Id("one"), "nb", "--from", "en", "--shared")).Ok();
        await ConfirmedAsync(cli, "publish", Id("one"));

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var exported = await ReadPlanAsync(plan);
        var set = exported["steps"]!.AsArray().OfType<JsonObject>()
            .Single(s => s["set"] is not null && (string?)s["locale"] == "nb");
        var hero = set["fields"]!["hero"]!.AsObject();
        Assert.Equal("Old", (string?)hero["oldCaption"]);
        Assert.False(hero.ContainsKey("alt"), hero.ToJsonString());
        await NothingChangesAsync(cli, plan);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        var asset = AssetId(Convert.FromBase64String(Png));
        Assert.Equal(
            (await GetAsync(cli, asset))["fields"]!.ToJsonString(),
            (await GetAsync(to, asset))["fields"]!.ToJsonString());
    }

    private sealed class ComputedInfoModel : IContentModel
    {
        private const string Hash = "sha256:computedinfo0000000000000000000";

        public static ContentModel Model { get; } = Make();

        private static ContentModel Make()
        {
            var manifest = JsonNode.Parse(Aronia.TestModel.TestModel.Model.ManifestJson)!.AsObject();
            var image = manifest["types"]!.AsArray().Single(t => (string?)t!["key"]! == "image")!.AsObject();
            var imageFields = image["fields"]!.AsArray();
            var articleFields = manifest["types"]!.AsArray().Single(t => (string?)t!["key"]! == "article")!["fields"]!.AsArray();
            var info = articleFields.OfType<JsonObject>().Single(f => (string?)f["key"] == "seo").DeepClone().AsObject();
            info["key"] = "info";
            info["localized"] = false;
            info["renamedFrom"] = new JsonArray("meta");
            imageFields.Add(info);
            var computed = image["computed"] as JsonArray ?? new JsonArray();
            computed.Add(new JsonObject { ["key"] = "meta", ["kind"] = "text", ["format"] = null, ["nullable"] = false });
            image["computed"] = computed;
            manifest["hash"] = Hash;
            return new ContentModel(manifest.ToJsonString(), Hash, Aronia.TestModel.TestModel.Model.Types, Aronia.TestModel.TestModel.Model.Sites);
        }
    }

    [Theory]
    [InlineData("create")]
    [InlineData("set")]
    [InlineData("asset")]
    public async Task A_changed_whole_field_under_an_old_key_that_is_a_computed_value_is_written_under_its_current_key(string shape)
    {
        await using var source = await SampleHost.StartAsync<ComputedInfoModel>();
        await using var target = await SampleHost.StartAsync<ComputedInfoModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var dot = Convert.FromBase64String(Png);
        var asset = shape == "asset" ? AssetId(dot) : Id("pic");
        var steps = shape switch
        {
            "create" => DocsPage("front") + KariCreate
                + "  - create: image\n    key: pic\n    fields: { blob: { $blob: \"@files/dot.png\" }, \"meta.title\": Nested }\n",
            "set" => DocsPage("front") + KariCreate
                + "  - create: image\n    key: pic\n    fields: { blob: { $blob: \"@files/dot.png\" } }\n"
                + "  - set: { $key: pic }\n    fields: { \"meta.title\": Nested }\n",
            "asset" => DocsPage("front") + KariCreate
                + "  - create: article\n    key: one\n    site: docs\n    parent: { $key: front }\n    fields: { slug: one, heading: One, publishedOn: 2026-01-02, author: { $key: kari }, hero: { $asset: \"@files/dot.png\", alt: Dot, \"meta.title\": Nested } }\n",
            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };
        var plan = await WriteAsync(folder, "plan.yaml", Plan(steps));
        await ApplyAndPublishAsync(cli, plan);
        var info = (JsonObject)(await GetAsync(cli, asset))["fields"]!["info"]!.DeepClone();
        info["title"] = "Edited";
        await UpdateAsync(cli, asset, new JsonObject { ["info"] = info });
        await ConfirmedAsync(cli, "publish", asset);
        var expected = FieldsText(await GetAsync(cli, asset));

        var export = (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Empty(Warnings(export));
        var exported = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        JsonObject fields = shape switch
        {
            "create" => exported.Single(s => (string?)s["create"] == "image" && (string?)s["key"] == "pic")["fields"]!.AsObject(),
            "set" => exported.Single(s => s["set"] is JsonObject t && (string?)t["$key"] == "pic")["fields"]!.AsObject(),
            _ => exported.Single(s => (string?)s["create"] == "article" && (string?)s["key"] == "one")["fields"]!["hero"]!.AsObject(),
        };
        Assert.True(fields.ContainsKey("info"), fields.ToJsonString());
        Assert.Equal("Edited", (string?)fields["info"]!["title"]);
        Assert.False(fields.ContainsKey("meta"), fields.ToJsonString());
        Assert.False(fields.ContainsKey("meta.title"), fields.ToJsonString());
        await NothingChangesAsync(cli, plan);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal(expected, FieldsText(await GetAsync(to, asset)));
    }

    // #855: an entry that exists only outside the default locale exports as a plan an empty host takes.
    [Fact]
    public async Task An_article_only_in_other_locales_exports_as_a_plan_an_empty_host_takes()
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        await using var target = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: landingPage\n    key: front\n    site: docs\n    fields: { slug: front, heading: Front, publishedOn: 2026-01-01 }\n"
            + "  - create: author\n    key: kari\n    fields: { name: Kari }\n"
            + "  - create: article\n    key: one\n    site: docs\n    parent: { $key: front }\n    locale: nb\n    fields: { slug: one, heading: En, publishedOn: 2026-01-02, author: { $key: kari } }\n"));
        await ApplyAndPublishAsync(cli, plan);
        var outFolder = Directory.CreateDirectory(Path.Combine(folder, "out")).FullName;

        (await cli.RunAsync("export", "-o", outFolder)).Ok();

        var exported = await ReadPlanAsync(Path.Combine(outFolder, "plan.yaml"));
        var create = exported["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["create"] == "article");
        Assert.Equal("nb", (string?)create["locale"]);
        Assert.NotEqual("null", create["fields"]!["slug"]?.ToJsonString());
        Assert.NotEqual("null", create["fields"]!["heading"]?.ToJsonString());
        Assert.DoesNotContain(exported["steps"]!.AsArray().OfType<JsonObject>(), s => string.Equals((string?)s["set"], (string?)create["id"], StringComparison.OrdinalIgnoreCase) && (string?)s["locale"] == "en");
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyOutAsync(outFolder, toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        var found = (await to.RunAsync("find", "article", "--site", "docs", "--locale", "nb")).Ok();
        Assert.Single(found.Data!["items"]!.AsArray());
        Assert.Equal(
            (await GetAsync(cli, Id("one"), "nb"))["fields"]!.ToJsonString(),
            (await GetAsync(to, Id("one"), "nb"))["fields"]!.ToJsonString());
    }

    [Fact]
    public async Task A_page_only_in_another_locale_exports_as_a_plan_an_empty_host_takes()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: landingPage\n    key: one\n    site: main\n    locale: nb\n    fields: { slug: one, heading: En }\n"));
        await ApplyAndPublishAsync(cli, plan);
        var outFolder = Directory.CreateDirectory(Path.Combine(folder, "out")).FullName;

        (await cli.RunAsync("export", "-o", outFolder)).Ok();

        var exported = await ReadPlanAsync(Path.Combine(outFolder, "plan.yaml"));
        var create = exported["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["create"] == "landingPage");
        Assert.Equal("nb", (string?)create["locale"]);
        Assert.NotEqual("null", create["fields"]!["slug"]?.ToJsonString());
        Assert.NotEqual("null", create["fields"]!["heading"]?.ToJsonString());
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyOutAsync(outFolder, toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal(
            (await GetAsync(cli, Id("one"), "nb"))["fields"]!.ToJsonString(),
            (await GetAsync(to, Id("one"), "nb"))["fields"]!.ToJsonString());
    }

    [Fact]
    public async Task An_image_created_by_its_own_step_with_an_empty_translation_exports_a_warning()
    {
        await using var source = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: image\n    key: pic\n    fields: { blob: { $blob: \"@files/dot.png\" }, alt: Dot }\n"));
        await ApplyAndPublishAsync(cli, plan);
        var asset = Id("pic");
        (await cli.RunAsync("locale", "add", asset, "nb", "--shared")).Ok();
        await ConfirmedAsync(cli, "publish", asset);
        var before = await File.ReadAllTextAsync(plan, Ct);

        var export = (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Contains($"The asset {asset} has a 'nb' translation that the plan doesn't make.",
            export.Envelope["meta"]!["warnings"]!.AsArray().Select(w => (string)w!));
        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));
    }

    private sealed class ThreeLocaleModel : IContentModel
    {
        private const string Hash = "sha256:threelocales0000000000000000000";

        public static ContentModel Model { get; } = Make();

        private static ContentModel Make()
        {
            var manifest = JsonNode.Parse(Aronia.TestModel.TestModel.Model.ManifestJson)!.AsObject();
            manifest["sites"]!.AsArray().OfType<JsonObject>().Single(site => (string?)site["id"] == "docs")["locales"] = new JsonArray("en", "nb", "de");
            manifest["hash"] = Hash;
            return new ContentModel(manifest.ToJsonString(), Hash, Aronia.TestModel.TestModel.Model.Types, Aronia.TestModel.TestModel.Model.Sites);
        }
    }

    [Fact]
    public async Task A_create_step_without_locale_exports_in_a_locale_the_entry_has()
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        await using var target = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        const string Head = "  - create: landingPage\n    key: front\n    site: docs\n    fields: { slug: front, heading: Front, publishedOn: 2026-01-01 }\n"
            + "  - create: author\n    key: kari\n    fields: { name: Kari }\n";
        const string Fields = "slug: one, heading: {0}, publishedOn: 2026-01-02, author: {{ $key: kari }}";
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Head + "  - create: article\n    key: one\n    site: docs\n    parent: { $key: front }\n    locale: nb\n    fields: { "
            + string.Format(System.Globalization.CultureInfo.InvariantCulture, Fields, "Norsk") + " }\n"));
        await ApplyAndPublishAsync(cli, plan);
        var id = Id("one");
        Assert.Equal("[\"nb\"]", (await GetAsync(cli, id))["sys"]!["locales"]!.ToJsonString());
        await File.WriteAllTextAsync(plan, Plan(
            Head + "  - create: article\n    key: one\n    site: docs\n    parent: { $key: front }\n    fields: { "
            + string.Format(System.Globalization.CultureInfo.InvariantCulture, Fields, "English") + " }\n"), Ct);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var create = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["create"] == "article");
        Assert.Equal("nb", (string?)create["locale"]);
        Assert.Equal("Norsk", (string?)create["fields"]!["heading"]);
        var sourceFields = (await GetAsync(cli, id, "nb"))["fields"]!.ToJsonString();
        (await cli.RunAsync("apply", plan)).Ok();
        Assert.Equal("[\"nb\"]", (await GetAsync(cli, id))["sys"]!["locales"]!.ToJsonString());
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal("[\"nb\"]", (await GetAsync(to, id))["sys"]!["locales"]!.ToJsonString());
        Assert.Equal(sourceFields, (await GetAsync(to, id, "nb"))["fields"]!.ToJsonString());
    }

    [Fact]
    public async Task A_create_step_whose_locale_is_gone_exports_in_one_it_has_with_existing_set_steps()
    {
        await using var source = await SampleHost.StartAsync<ThreeLocaleModel>();
        await using var target = await SampleHost.StartAsync<ThreeLocaleModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        const string Head = "  - create: landingPage\n    key: front\n    site: docs\n    fields: { slug: front, heading: Front, publishedOn: 2026-01-01 }\n"
            + "  - create: author\n    key: kari\n    fields: { name: Kari }\n";
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Head + "  - create: article\n    key: one\n    site: docs\n    parent: { $key: front }\n    locale: nb\n    fields: { slug: one, heading: Norsk, publishedOn: 2026-01-02, author: { $key: kari }, summary: NB }\n"
            + "  - set: { $key: one }\n    locale: de\n    fields: { slug: eins, heading: Deutsch, summary: DE }\n"));
        await ApplyAndPublishAsync(cli, plan);
        var id = Id("one");
        Assert.Equal("[\"de\",\"nb\"]", (await GetAsync(cli, id))["sys"]!["locales"]!.ToJsonString());
        await File.WriteAllTextAsync(plan, Plan(
            Head + "  - create: article\n    key: one\n    site: docs\n    parent: { $key: front }\n    locale: en\n    fields: { slug: one, heading: English, publishedOn: 2026-01-02, author: { $key: kari }, summary: EN }\n"
            + "  - set: { $key: one }\n    locale: nb\n    fields: { slug: one, heading: Old NB, summary: Old NB }\n"
            + "  - set: { $key: one }\n    locale: de\n    fields: { slug: eins, heading: Old DE, summary: Old DE }\n"), Ct);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var create = steps.Single(s => (string?)s["create"] == "article");
        Assert.Equal("nb", (string?)create["locale"]);
        Assert.DoesNotContain(steps, s => s["set"] is not null && (string?)s["locale"] == "en");
        var sourceFields = new Dictionary<string, string>
        {
            ["nb"] = (await GetAsync(cli, id, "nb"))["fields"]!.ToJsonString(),
            ["de"] = (await GetAsync(cli, id, "de"))["fields"]!.ToJsonString(),
        };
        await NothingChangesAsync(cli, plan);
        Assert.Equal("[\"de\",\"nb\"]", (await GetAsync(cli, id))["sys"]!["locales"]!.ToJsonString());
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal("[\"de\",\"nb\"]", (await GetAsync(to, id))["sys"]!["locales"]!.ToJsonString());
        foreach (var locale in new[] { "nb", "de" })
        {
            Assert.Equal(sourceFields[locale], (await GetAsync(to, id, locale))["fields"]!.ToJsonString());
        }
    }

    [Fact]
    public async Task A_page_create_step_without_locale_exports_in_a_locale_the_page_has()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: landingPage\n    key: one\n    site: main\n    locale: nb\n    fields: { slug: one, heading: Norsk }\n"));
        await ApplyAndPublishAsync(cli, plan);
        var id = Id("one");
        Assert.Equal("[\"nb\"]", (await GetAsync(cli, id))["sys"]!["locales"]!.ToJsonString());
        await File.WriteAllTextAsync(plan, Plan(
            "  - create: landingPage\n    key: one\n    site: main\n    fields: { slug: one, heading: English }\n"), Ct);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var create = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["create"] == "landingPage");
        Assert.Equal("nb", (string?)create["locale"]);
        Assert.Equal("Norsk", (string?)create["fields"]!["heading"]);
        (await cli.RunAsync("apply", plan)).Ok();
        Assert.Equal("[\"nb\"]", (await GetAsync(cli, id))["sys"]!["locales"]!.ToJsonString());
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal("[\"nb\"]", (await GetAsync(to, id))["sys"]!["locales"]!.ToJsonString());
        Assert.Equal((await GetAsync(cli, id, "nb"))["fields"]!.ToJsonString(), (await GetAsync(to, id, "nb"))["fields"]!.ToJsonString());
    }

    // #856: an unchanged export leaves the plan byte for byte.
    [Fact]
    public async Task Visibility_on_a_set_step_stays_on_that_step()
    {
        await using var source = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: author\n    key: kari\n    fields: { name: Kari }\n"
            + "  - set: { $key: kari }\n    visibility: [members]\n"));
        await ApplyAndPublishAsync(cli, plan);
        var before = await File.ReadAllTextAsync(plan, Ct);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));
        await NothingChangesAsync(cli, plan);
    }

    [Fact]
    public async Task A_path_into_an_object_the_plan_leaves_out_stays_as_written()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + "  - create: article\n    key: one\n    site: main\n    fields:\n      slug: one\n      heading: One\n      publishedOn: 2026-01-02\n      factBox: { type: factBox, fields: { title: Facts } }\n"
            + "  - set: { $key: one }\n    fields: { factBox.source.name: Source }\n"));
        await ApplyAndPublishAsync(cli, plan);
        var before = await File.ReadAllTextAsync(plan, Ct);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));
        var fieldsBefore = (await GetAsync(cli, Id("one")))["fields"]!.ToJsonString();
        (await cli.RunAsync("apply", plan)).Ok();
        Assert.Equal(fieldsBefore, (await GetAsync(cli, Id("one")))["fields"]!.ToJsonString());
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal("Source", (string?)(await GetAsync(to, Id("one")))["fields"]!["factBox"]!["fields"]!["source"]!["name"]);
        Assert.Equal("Facts", (string?)(await GetAsync(to, Id("one")))["fields"]!["factBox"]!["fields"]!["title"]);
    }

    // #857: an image another entry still refers to keeps a step that makes it.
    [Fact]
    public async Task An_image_another_entry_refers_to_keeps_a_step_that_makes_it()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + Article("one", """{ $asset: "@files/dot.png", alt: Dot }""")
            + Article("two", asset)));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, Id("one"), new JsonObject { ["hero"] = null });

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var exported = await ReadPlanAsync(plan);
        Assert.Contains(exported["steps"]!.AsArray().OfType<JsonObject>(), s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal(
            (await GetAsync(cli, asset))["fields"]!.ToJsonString(),
            (await GetAsync(to, asset))["fields"]!.ToJsonString());
        Assert.Equal(
            (await GetAsync(cli, Id("two")))["fields"]!.ToJsonString(),
            (await GetAsync(to, Id("two")))["fields"]!.ToJsonString());
    }

    // #858: an image translation whose texts are all empty is in the plan or warned about.
    [Fact]
    public async Task An_image_translation_whose_texts_are_all_empty_exports()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal + Article("art", """{ $asset: "@files/dot.png", alt: Dot }""")));
        await ApplyAndPublishAsync(cli, plan);
        var asset = AssetId(Convert.FromBase64String(Png));
        (await cli.RunAsync("locale", "add", asset, "nb", "--shared")).Ok();
        await ConfirmedAsync(cli, "publish", asset);
        Assert.Contains("nb", (await GetAsync(cli, asset))["sys"]!["locales"]!.AsArray().Select(l => (string?)l)!);

        var export = (await cli.RunAsync("export", "--into", plan)).Ok();

        var warnings = export.Envelope["meta"]?["warnings"]?.AsArray().Select(w => (string)w!).ToList() ?? [];
        Assert.Contains($"The asset {asset} has a 'nb' translation that the plan doesn't make.", warnings);
        var sourceLocales = (await GetAsync(cli, asset))["sys"]!["locales"]!.ToJsonString();
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.NotEqual(sourceLocales, (await GetAsync(to, asset))["sys"]!["locales"]!.ToJsonString());
    }
    // 1. A set step before its entry's create step stays before it; the create step, which writes last, gets the edit.
    [Fact]
    public async Task A_set_step_before_a_create_step_keeps_an_edit_to_its_bio()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - set: { $key: kari }\n    fields: { bio: One }\n"
            + "  - create: author\n    key: kari\n    fields: { name: Kari, bio: Two }\n"));
        await ApplyAndPublishAsync(cli, plan);
        await EditAsync(cli, Id("kari"), "bio=Edited");

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Equal("One", (string?)steps[0]["fields"]!["bio"]);
        Assert.Equal("Edited", (string?)steps[1]["fields"]!["bio"]);
        var beforeApply = (await GetAsync(cli, Id("kari")))["fields"]!.ToJsonString();
        await ApplyAndPublishAsync(cli, plan);
        Assert.Equal(beforeApply, (await GetAsync(cli, Id("kari")))["fields"]!.ToJsonString());
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal("Edited", (string?)(await GetAsync(to, Id("kari")))["fields"]!["bio"]);
    }

    [Fact]
    public async Task A_set_step_before_an_images_create_step_keeps_an_edit_to_its_caption()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            $"  - set: {asset}\n    fields: {{ caption: One }}\n"
            + $"  - create: image\n    id: {asset}\n    locale: en\n    fields: {{ blob: {{ $blob: \"@files/dot.png\" }}, alt: Dot, caption: Two }}\n"));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, asset, new JsonObject { ["caption"] = "Edited" });
        await ConfirmedAsync(cli, "publish", asset);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Equal("One", (string?)steps[0]["fields"]!["caption"]);
        Assert.Equal("Edited", (string?)steps[1]["fields"]!["caption"]);
        var beforeApply = (await GetAsync(cli, asset))["fields"]!.ToJsonString();
        await ApplyAndPublishAsync(cli, plan);
        Assert.Equal(beforeApply, (await GetAsync(cli, asset))["fields"]!.ToJsonString());
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal("Edited", (string?)(await GetAsync(to, asset))["fields"]!["caption"]);
    }

    [Fact]
    public async Task A_set_step_in_another_locale_before_a_create_step_keeps_an_edit_to_an_invariant_field()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - set: { $key: kari }\n    locale: nb\n    fields: { name: One }\n"
            + "  - create: author\n    key: kari\n    locale: en\n    fields: { name: Kari, bio: Two }\n"));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, Id("kari"), new JsonObject { ["name"] = "Edited" });
        await ConfirmedAsync(cli, "publish", Id("kari"));

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Equal("One", (string?)steps[0]["fields"]!["name"]);
        Assert.Equal("Edited", (string?)steps[1]["fields"]!["name"]);
        var beforeApply = (await GetAsync(cli, Id("kari")))["fields"]!.ToJsonString();
        await ApplyAndPublishAsync(cli, plan);
        Assert.Equal(beforeApply, (await GetAsync(cli, Id("kari")))["fields"]!.ToJsonString());
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal("Edited", (string?)(await GetAsync(to, Id("kari")))["fields"]!["name"]);
    }

    // 2. The set step moved after its maker gets the blob the site has, whether it names a focal point or a file name.
    [Theory]
    [InlineData("clear", "focalPoint")]
    [InlineData("delete", "focalPoint")]
    [InlineData("clear", "name")]
    [InlineData("delete", "name")]
    public async Task A_set_step_about_an_image_that_moves_after_its_maker_takes_the_sites_blob(string action, string changed)
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var setBlob = changed == "focalPoint"
            ? """{ $blob: "@files/dot.png", focalPoint: { x: 0.2, y: 0.3 } }"""
            : """{ $blob: "@files/dot.png", name: set.png }""";
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + Article("one", """{ $asset: "@files/dot.png" }""")
            + $"  - set: {asset}\n    fields: {{ blob: {setBlob} }}\n"
            + Article("two", """{ $asset: "@files/dot.png" }""")));
        await ApplyAndPublishAsync(cli, plan);
        if (action == "clear")
        {
            await UpdateAsync(cli, Id("one"), new JsonObject { ["hero"] = null });
            await ConfirmedAsync(cli, "publish", Id("one"));
        }
        else
        {
            await ConfirmedAsync(cli, "delete", Id("one"));
        }
        var sourceFields = (await GetAsync(cli, asset))["fields"]!.ToJsonString();

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var article = steps.FindIndex(s => (string?)s["key"] == "two");
        var set = steps.FindIndex(s => s["set"] is JsonValue value && value.TryGetValue<string>(out var id) && id == asset);
        Assert.True(article >= 0 && set > article, $"order: {article}, {set}");
        var writtenBlob = steps[set]["fields"]!["blob"]!.AsObject();
        Assert.False(writtenBlob.ContainsKey("focalPoint") && writtenBlob["focalPoint"] is not null, writtenBlob.ToJsonString());
        Assert.NotEqual("set.png", (string?)writtenBlob["name"]);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal(sourceFields, (await GetAsync(to, asset))["fields"]!.ToJsonString());
    }

    // 3. A set step about an image with its own create step does not move, and an unchanged export keeps the plan.
    [Fact]
    public async Task A_set_step_before_an_images_create_step_leaves_an_unchanged_plan_byte_for_byte()
    {
        await using var source = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + $"  - set: {asset}\n    fields: {{ alt: First }}\n"
            + $"  - create: image\n    id: {asset}\n    locale: en\n    fields: {{ blob: {{ $blob: \"@files/dot.png\" }}, alt: Second }}\n"
            + Article("art", """{ $asset: "@files/dot.png" }""")));
        await ApplyAndPublishAsync(cli, plan);
        var before = await File.ReadAllTextAsync(plan, Ct);
        var files = await SnapshotAsync(folder);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));
        AssertSameFiles(files, await SnapshotAsync(folder), "unchanged export");
        var beforeApply = (await GetAsync(cli, asset))["fields"]!.ToJsonString();
        await ApplyAndPublishAsync(cli, plan);
        Assert.Equal(beforeApply, (await GetAsync(cli, asset))["fields"]!.ToJsonString());
    }

    // 5. An image only in nb is read in nb: its own step gets nb and the file replaced in its draft is downloaded.
    [Fact]
    public async Task An_image_only_in_nb_is_read_in_nb_and_its_draft_file_is_downloaded()
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        await using var target = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: landingPage\n    key: front\n    site: docs\n    fields: { slug: front, heading: Front, publishedOn: 2026-01-01 }\n"
            + "  - create: author\n    key: kari\n    locale: en\n    fields: { name: Kari }\n"
            + "  - create: article\n    key: one\n    site: docs\n    parent: { $key: front }\n    locale: nb\n    fields: { slug: one, heading: En, publishedOn: 2026-01-02, author: { $key: kari }, hero: { $asset: \"@files/dot.png\", alt: Norsk } }\n"));
        await ApplyAndPublishAsync(cli, plan);
        Assert.Equal("[\"nb\"]", (await GetAsync(cli, asset))["sys"]!["locales"]!.ToJsonString());
        var two = Convert.FromBase64String(Png2);
        (await cli.RunAsync("upload", Path.Combine(folder, "files", "two.png"))).Ok();
        await UpdateAsync(cli, asset, new JsonObject { ["blob"] = new JsonObject { ["sha256"] = Sha(two), ["name"] = "two.png" } });

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var image = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
        Assert.Equal("nb", (string?)image["locale"]);
        var reference = (string?)image["fields"]!["blob"]!["$blob"];
        Assert.NotNull(reference);
        Assert.Equal(Sha(two), Sha(await File.ReadAllBytesAsync(Path.Combine(folder, reference![1..]), Ct)));
        var sourceFields = (await GetAsync(cli, asset))["fields"]!["blob"]!.ToJsonString();
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal(sourceFields, (await GetAsync(to, asset))["fields"]!["blob"]!.ToJsonString());
        Assert.Equal("[\"nb\"]", (await GetAsync(to, asset))["sys"]!["locales"]!.ToJsonString());
    }

    // 6a. Naming only the two articles still makes the image another entry refers to.
    [Fact]
    public async Task An_export_naming_only_some_entries_still_makes_the_image_they_refer_to()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + Article("one", """{ $asset: "@files/dot.png", alt: Dot }""")
            + Article("two", asset)));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, Id("one"), new JsonObject { ["hero"] = null });
        await ConfirmedAsync(cli, "publish", Id("one"));

        var export = (await cli.RunAsync("export", Id("one"), Id("two"), "--into", plan)).Ok();

        Assert.DoesNotContain(export.Envelope["meta"]?["warnings"]?.AsArray().Select(w => (string)w!) ?? [],
            w => w.Contains("No step of the plan makes or names", StringComparison.OrdinalIgnoreCase));
        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Contains(steps, s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal((await GetAsync(cli, asset))["fields"]!.ToJsonString(), (await GetAsync(to, asset))["fields"]!.ToJsonString());
        Assert.Equal((await GetAsync(cli, Id("two")))["fields"]!.ToJsonString(), (await GetAsync(to, Id("two")))["fields"]!.ToJsonString());
    }

    // 6b. A translation of any entry whose texts are all empty is warned about, not silently lost.
    [Fact]
    public async Task An_entry_translation_whose_texts_are_all_empty_exports_a_warning()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: author\n    key: kari\n    locale: en\n    fields: { name: Kari, bio: One }\n"));
        await ApplyAndPublishAsync(cli, plan);
        var author = Id("kari");
        (await cli.RunAsync("locale", "add", author, "nb", "--shared")).Ok();
        await ConfirmedAsync(cli, "publish", author);
        Assert.Equal("[\"en\",\"nb\"]", (await GetAsync(cli, author))["sys"]!["locales"]!.ToJsonString());

        var export = (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Contains($"The entry {author} has a 'nb' translation that the plan doesn't make.",
            export.Envelope["meta"]!["warnings"]!.AsArray().Select(w => (string)w!));
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal("[\"en\"]", (await GetAsync(to, author))["sys"]!["locales"]!.ToJsonString());
    }

    // 7a. An unchanged export with an explicit { sha256, name } create blob downloads nothing and leaves the plan.
    [Fact]
    public async Task An_unchanged_export_into_with_an_explicit_create_blob_downloads_nothing()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var sha = Sha(Convert.FromBase64String(Png));
        (await cli.RunAsync("upload", Path.Combine(folder, "files", "dot.png"))).Ok();
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: image\n    key: pic\n    locale: en\n    fields: { blob: { sha256: \"" + sha + "\", name: dot.png }, alt: Dot }\n"));
        await ApplyAndPublishAsync(cli, plan);
        var before = await File.ReadAllTextAsync(plan, Ct);
        var files = await SnapshotAsync(folder);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));
        AssertSameFiles(files, await SnapshotAsync(folder), "unchanged export");
        var expected = (await GetAsync(cli, Id("pic")))["fields"]!.ToJsonString();
        await ApplyAndPublishAsync(cli, plan);
        Assert.Equal(expected, (await GetAsync(cli, Id("pic")))["fields"]!.ToJsonString());
    }

    // 7b. An unchanged export where a later set step replaces the blob downloads nothing and leaves the plan.
    [Fact]
    public async Task An_unchanged_export_into_with_a_later_set_step_replacing_the_blob_downloads_nothing()
    {
        await using var host = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(host);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: image\n    key: pic\n    fields: { blob: { $blob: \"@files/dot.png\" }, alt: Dot }\n"
            + "  - set: { $key: pic }\n    fields: { blob: { $blob: \"@files/dot.png\", name: set.png, focalPoint: { x: 0.5, y: 0.5 } } }\n"));
        await ApplyAndPublishAsync(cli, plan);
        var before = await File.ReadAllTextAsync(plan, Ct);
        var files = await SnapshotAsync(folder);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));
        AssertSameFiles(files, await SnapshotAsync(folder), "unchanged export");
        var expected = (await GetAsync(cli, Id("pic")))["fields"]!.ToJsonString();
        await ApplyAndPublishAsync(cli, plan);
        Assert.Equal(expected, (await GetAsync(cli, Id("pic")))["fields"]!.ToJsonString());
    }


    // An image only $asset values make has no create step, so the host does not make it before the first step: a step
    // naming it by id before its first maker needs its own create step in the export.
    [Theory]
    [InlineData("after-create")]
    [InlineData("before-create")]
    public async Task An_image_named_by_id_before_its_asset_maker_gets_its_own_create_step(string shape)
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + Article("one", """{ $asset: "@files/dot.png", alt: Dot }""")
            + (shape == "after-create"
                ? Article("two", asset) + "  - set: { $key: two }\n    fields: { hero: { $asset: \"@files/dot.png\", caption: Cap } }\n"
                : "  - set: { $key: two }\n    fields: { hero: " + asset + " }\n" + Article("two", """{ $asset: "@files/dot.png", caption: Cap }"""))));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, Id("one"), new JsonObject { ["hero"] = null });
        await ConfirmedAsync(cli, "publish", Id("one"));

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Contains(steps, s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal((await GetAsync(cli, asset))["fields"]!.ToJsonString(), (await GetAsync(to, asset))["fields"]!.ToJsonString());
        Assert.Equal((await GetAsync(cli, Id("two")))["fields"]!.ToJsonString(), (await GetAsync(to, Id("two")))["fields"]!.ToJsonString());
    }



    // An empty translation that an $asset value in its locale creates is in the exported plan; it gets no warning.
    [Fact]
    public async Task An_image_with_an_empty_translation_created_by_its_asset_value_exports_without_a_warning()
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        await using var target = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: landingPage\n    key: front\n    site: docs\n    fields: { slug: front, heading: Front, publishedOn: 2026-01-01 }\n"
            + "  - create: author\n    key: kari\n    locale: en\n    fields: { name: Kari }\n"
            + "  - create: article\n    key: one\n    site: docs\n    parent: { $key: front }\n    locale: nb\n    fields: { slug: one, heading: En, publishedOn: 2026-01-02, author: { $key: kari }, hero: { $asset: \"@files/dot.png\" } }\n"));
        await ApplyAndPublishAsync(cli, plan);
        Assert.Contains("nb", (await GetAsync(cli, asset))["sys"]!["locales"]!.AsArray().Select(l => (string?)l)!);

        var export = (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.DoesNotContain(export.Envelope["meta"]?["warnings"]?.AsArray().Select(w => (string)w!) ?? [],
            w => w.Contains("translation", StringComparison.Ordinal));
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal((await GetAsync(cli, asset))["sys"]!["locales"]!.ToJsonString(), (await GetAsync(to, asset))["sys"]!["locales"]!.ToJsonString());
        Assert.Equal((await GetAsync(cli, asset))["fields"]!.ToJsonString(), (await GetAsync(to, asset))["fields"]!.ToJsonString());
    }

    // #858: one rule for entries and images, with and without --into. a. A locale whose set step writes only the field's default makes no variant.
    [Fact]
    public async Task A_translation_the_plan_does_not_make_warns_a()
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        await using var target = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            DocsPage("front") + KariCreate
            + DocsArticle("one", "en", """{ $asset: "@files/dot.png", alt: Dot }""")
            + $"  - set: {asset}\n    locale: nb\n    fields: {{ alt: Prikk }}\n"));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, asset, new JsonObject { ["alt"] = null }, "nb");
        await ConfirmedAsync(cli, "publish", asset);
        Assert.Contains("nb", Locales(await GetAsync(cli, asset)));

        var export = (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Equal([TranslationWarning("asset", asset, "nb")], TranslationWarnings(export));
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        var locales = Locales(await GetAsync(to, asset));
        Assert.Contains("en", locales);
        Assert.DoesNotContain("nb", locales);
    }

    // b. The image has a create step in en; nb's set step writes only the default.
    [Fact]
    public async Task A_translation_the_plan_does_not_make_warns_b()
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        await using var target = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            $"  - create: image\n    id: {asset}\n    locale: en\n    fields: {{ blob: {{ $blob: \"@files/dot.png\" }}, alt: Dot }}\n"
            + DocsPage("front") + KariCreate
            + DocsArticle("one", "en", """{ $asset: "@files/dot.png" }""")
            + $"  - set: {asset}\n    locale: nb\n    fields: {{ alt: Prikk }}\n"));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, asset, new JsonObject { ["alt"] = null }, "nb");
        await ConfirmedAsync(cli, "publish", asset);
        Assert.Contains("nb", Locales(await GetAsync(cli, asset)));

        var export = (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Equal([TranslationWarning("asset", asset, "nb")], TranslationWarnings(export));
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        var locales = Locales(await GetAsync(to, asset));
        Assert.Contains("en", locales);
        Assert.DoesNotContain("nb", locales);
    }

    // c. A plain $asset in nb writes no localized image field, though the article has an nb variant.
    [Fact]
    public async Task A_translation_the_plan_does_not_make_warns_c()
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        await using var target = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            DocsPage("front") + KariCreate
            + DocsArticle("one", "en", """{ $asset: "@files/dot.png", alt: Dot }""")
            + "  - set: { $key: one }\n    locale: nb\n    fields: { slug: one, heading: Norsk, hero: { $asset: \"@files/dot.png\" } }\n"));
        await ApplyAndPublishAsync(cli, plan);
        (await cli.RunAsync("locale", "add", asset, "nb", "--shared")).Ok();
        await ConfirmedAsync(cli, "publish", asset);
        Assert.Contains("nb", Locales(await GetAsync(cli, asset)));

        var export = (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Equal([TranslationWarning("asset", asset, "nb")], TranslationWarnings(export));
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        var locales = Locales(await GetAsync(to, asset));
        Assert.Contains("en", locales);
        Assert.DoesNotContain("nb", locales);
    }

    // d. A converted image with a create step of its own is checked too.
    [Fact]
    public async Task A_translation_the_plan_does_not_make_warns_d()
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        await using var target = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var dot = Convert.FromBase64String(Png);
        var asset = AssetId(dot);
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            DocsPage("front") + KariCreate
            + DocsArticle("one", "en", """{ $asset: "@files/dot.png", alt: Dot }""")));
        await ApplyAndPublishAsync(cli, plan);
        (await cli.RunAsync("locale", "add", asset, "nb", "--shared")).Ok();
        await UpdateAsync(cli, asset, new JsonObject
        {
            ["blob"] = new JsonObject
            {
                ["sha256"] = Sha(dot), ["name"] = "dot.png",
                ["focalPoint"] = new JsonObject { ["x"] = 0.5, ["y"] = 0.5 },
            },
        });
        await ConfirmedAsync(cli, "publish", asset);
        Assert.Contains("nb", Locales(await GetAsync(cli, asset)));

        var export = (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Equal([TranslationWarning("asset", asset, "nb")], TranslationWarnings(export));
        Assert.Contains((await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>(), s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        var locales = Locales(await GetAsync(to, asset));
        Assert.Contains("en", locales);
        Assert.DoesNotContain("nb", locales);
    }

    // e. The first $asset that makes the image is in nb, so en is the missing one.
    [Fact]
    public async Task A_translation_the_plan_does_not_make_warns_e()
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        await using var target = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            DocsPage("front") + KariCreate
            + DocsArticle("one", "nb", """{ $asset: "@files/dot.png", alt: Norsk }""")));
        await ApplyAndPublishAsync(cli, plan);
        (await cli.RunAsync("locale", "add", asset, "en", "--shared")).Ok();
        await ConfirmedAsync(cli, "publish", asset);
        Assert.Contains("en", Locales(await GetAsync(cli, asset)));

        var export = (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Equal([TranslationWarning("asset", asset, "en")], TranslationWarnings(export));
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        var locales = Locales(await GetAsync(to, asset));
        Assert.Contains("nb", locales);
        Assert.DoesNotContain("en", locales);
    }

    // f. An entry created in nb does not make an empty en variant.
    [Fact]
    public async Task A_translation_the_plan_does_not_make_warns_f()
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        await using var target = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var author = Id("ola");
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: author\n    key: ola\n    locale: nb\n    fields: { name: Ola, bio: Hei }\n"));
        await ApplyAndPublishAsync(cli, plan);
        (await cli.RunAsync("locale", "add", author, "en", "--shared")).Ok();
        await ConfirmedAsync(cli, "publish", author);
        Assert.Contains("en", Locales(await GetAsync(cli, author)));

        var export = (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Equal([TranslationWarning("entry", author, "en")], TranslationWarnings(export));
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        var locales = Locales(await GetAsync(to, author));
        Assert.Contains("nb", locales);
        Assert.DoesNotContain("en", locales);
    }

    // g. A set step in en writing a localized value differs from the default, so en is made.
    [Fact]
    public async Task A_translation_the_plan_does_not_make_does_not_warn_g()
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        await using var target = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var author = Id("ola");
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: author\n    key: ola\n    locale: nb\n    fields: { name: Ola }\n"
            + "  - set: { $key: ola }\n    locale: en\n    fields: { bio: Hi }\n"));
        await ApplyAndPublishAsync(cli, plan);
        var sourceLocales = Locales(await GetAsync(cli, author));
        Assert.Contains("en", sourceLocales);
        Assert.Contains("nb", sourceLocales);

        var export = (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Empty(TranslationWarnings(export));
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal(sourceLocales.Order(StringComparer.Ordinal), Locales(await GetAsync(to, author)).Order(StringComparer.Ordinal));
    }

    // h. An image created in nb with only a blob, then an en set step: made locales are not missing ones.
    [Theory]
    [InlineData("id", true)]
    [InlineData("key", true)]
    [InlineData("id", false)]
    [InlineData("key", false)]
    public async Task A_translation_the_plan_does_not_make_does_not_warn_h(string targetKind, bool withAlt)
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        await using var target = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var imageId = targetKind == "id" ? asset : Id("pic");
        var create = targetKind == "id"
            ? $"  - create: image\n    id: {asset}\n    locale: nb\n"
            : "  - create: image\n    key: pic\n    locale: nb\n";
        var setTarget = targetKind == "id" ? asset : "{ $key: pic }";
        var setFields = withAlt ? "alt: Dot" : """blob: { $blob: "@files/dot.png" }""";
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            create + "    fields: { blob: { $blob: \"@files/dot.png\" } }\n"
            + $"  - set: {setTarget}\n    locale: en\n    fields: {{ {setFields} }}\n"));
        await ApplyAndPublishAsync(cli, plan);
        var sourceLocales = Locales(await GetAsync(cli, imageId));
        Assert.Contains("nb", sourceLocales);
        Assert.Equal(withAlt, sourceLocales.Contains("en"));

        var export = (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Empty(TranslationWarnings(export));
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal(sourceLocales.Order(StringComparer.Ordinal), Locales(await GetAsync(to, imageId)).Order(StringComparer.Ordinal));
    }

    // #857: exporting only the entry that let go of the image still makes it for the unselected step that names it.
    [Fact]
    public async Task An_export_of_only_the_entry_that_let_go_of_an_image_still_makes_it()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + Article("one", """{ $asset: "@files/dot.png", alt: Dot }""")
            + Article("two", asset)));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, Id("one"), new JsonObject { ["hero"] = null });
        await ConfirmedAsync(cli, "publish", Id("one"));

        var export = (await cli.RunAsync("export", Id("one"), "--into", plan)).Ok();

        Assert.DoesNotContain("No step of the plan makes or names", string.Join(" ", export.Envelope["meta"]?["warnings"]?.AsArray().Select(w => (string)w!) ?? []), StringComparison.OrdinalIgnoreCase);
        Assert.Contains((await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>(), s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal((await GetAsync(cli, asset))["fields"]!.ToJsonString(), (await GetAsync(to, asset))["fields"]!.ToJsonString());
        Assert.Equal((await GetAsync(cli, Id("two")))["fields"]!.ToJsonString(), (await GetAsync(to, Id("two")))["fields"]!.ToJsonString());
    }

    // The image a remaining set step names by its id also gets its create step.
    [Fact]
    public async Task An_export_whose_remaining_set_step_names_the_image_keeps_making_it()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + Article("one", """{ $asset: "@files/dot.png", alt: Dot }""")
            + $"  - set: {asset}\n    fields: {{ alt: Renamed }}\n"));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, Id("one"), new JsonObject { ["hero"] = null });
        await ConfirmedAsync(cli, "publish", Id("one"));

        var export = (await cli.RunAsync("export", Id("one"), "--into", plan)).Ok();

        Assert.DoesNotContain("No step of the plan makes or names", string.Join(" ", export.Envelope["meta"]?["warnings"]?.AsArray().Select(w => (string)w!) ?? []), StringComparison.OrdinalIgnoreCase);
        Assert.Contains((await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>(), s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal((await GetAsync(cli, asset))["fields"]!.ToJsonString(), (await GetAsync(to, asset))["fields"]!.ToJsonString());
    }

    // A nested reference in a remaining step names the image too.
    [Fact]
    public async Task An_export_whose_remaining_step_refers_to_the_image_nested_keeps_making_it()
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        await using var target = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var nested = $$"""{ type: hero, fields: { headline: Nested, background: "{{asset}}" } }""";
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            DocsPage("front") + KariCreate
            + DocsArticle("one", "en", """{ $asset: "@files/dot.png", alt: Dot }""")
            + $"  - create: article\n    key: two\n    site: docs\n    parent: {{ $key: front }}\n    fields: {{ slug: two, heading: Two, publishedOn: 2026-01-03, author: {{ $key: kari }}, feature: {nested} }}\n"));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, Id("one"), new JsonObject { ["hero"] = null });
        await ConfirmedAsync(cli, "publish", Id("one"));

        var export = (await cli.RunAsync("export", Id("one"), "--into", plan)).Ok();

        Assert.DoesNotContain("No step of the plan makes or names", string.Join(" ", export.Envelope["meta"]?["warnings"]?.AsArray().Select(w => (string)w!) ?? []), StringComparison.OrdinalIgnoreCase);
        Assert.Contains((await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>(), s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal((await GetAsync(cli, asset))["fields"]!.ToJsonString(), (await GetAsync(to, asset))["fields"]!.ToJsonString());
    }

    // An image no remaining step names stays gone.
    [Fact]
    public async Task An_export_that_lets_go_of_an_image_no_remaining_step_names_keeps_it_gone()
    {
        await using var source = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + Article("one", """{ $asset: "@files/dot.png", alt: Dot }""")));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, Id("one"), new JsonObject { ["hero"] = null });
        await ConfirmedAsync(cli, "publish", Id("one"));

        var export = (await cli.RunAsync("export", Id("one"), "--into", plan)).Ok();

        Assert.Empty(TranslationWarnings(export));
        Assert.DoesNotContain((await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>(), s => (string?)s["create"] == "image");
    }

    // If the image named by a remaining step can't be read, the export warns.
    [Fact]
    public async Task An_export_whose_remaining_step_names_an_unreadable_image_warns()
    {
        await using var source = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + Article("one", """{ $asset: "@files/dot.png", alt: Dot }""")
            + Article("two", asset)));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, Id("one"), new JsonObject { ["hero"] = null });
        await UpdateAsync(cli, Id("two"), new JsonObject { ["hero"] = null });
        await ConfirmedAsync(cli, "publish", Id("one"));
        await ConfirmedAsync(cli, "publish", Id("two"));
        await ConfirmedAsync(cli, "delete", asset);

        var export = (await cli.RunAsync("export", Id("one"), "--into", plan)).Ok();

        Assert.Contains(export.Envelope["meta"]?["warnings"]?.AsArray().Select(w => (string)w!) ?? [],
            w => w.Contains(asset, StringComparison.OrdinalIgnoreCase) && w.Contains("read", StringComparison.OrdinalIgnoreCase));
    }

    // The same check runs on a plain export, not only --into.
    [Fact]
    public async Task A_plain_export_warns_for_an_empty_translation_it_leaves_out()
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        await using var target = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var author = Id("ola");
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: author\n    key: ola\n    locale: en\n    fields: { name: Ola, bio: One }\n"));
        await ApplyAndPublishAsync(cli, plan);
        (await cli.RunAsync("locale", "add", author, "nb", "--shared")).Ok();
        await ConfirmedAsync(cli, "publish", author);
        var outFolder = Directory.CreateDirectory(Path.Combine(folder, "out")).FullName;
        Directory.CreateDirectory(Path.Combine(outFolder, "files"));

        var export = (await cli.RunAsync("export", author, "-o", outFolder)).Ok();

        Assert.Equal([TranslationWarning("entry", author, "nb")], TranslationWarnings(export));
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyOutAsync(outFolder, toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        var locales = Locales(await GetAsync(to, author));
        Assert.Contains("en", locales);
        Assert.DoesNotContain("nb", locales);
    }

    // Of a file's $asset values only the last to set a field in a locale writes it, so the one before makes no variant.
    [Theory]
    [InlineData("asset")]
    [InlineData("create")]
    [InlineData("set")]
    public async Task A_translation_only_an_overridden_asset_value_writes_warns(string shape)
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        await using var target = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        const string Prikk = """{ $asset: "@files/dot.png", alt: Prikk }""";
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            (shape == "create" ? $"  - create: image\n    id: {asset}\n    locale: en\n    fields: {{ blob: {{ $blob: \"@files/dot.png\" }}, alt: Dot }}\n" : "")
            + DocsPage("front") + KariCreate
            + (shape == "create" ? "" : DocsArticle("one", "en", """{ $asset: "@files/dot.png", alt: Dot }"""))
            + DocsArticle("two", "nb", Prikk)
            + (shape == "set" ? $"  - set: {{ $key: two }}\n    locale: nb\n    fields: {{ hero: {Prikk} }}\n" : DocsArticle("three", "nb", Prikk))));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, asset, new JsonObject { ["alt"] = null }, "nb");
        await ConfirmedAsync(cli, "publish", asset);
        Assert.Contains("nb", Locales(await GetAsync(cli, asset)));

        var export = (await cli.RunAsync("export", "--into", plan)).Ok();

        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal(["en"], Locales(await GetAsync(to, asset)));
        Assert.Equal([TranslationWarning("asset", asset, "nb")], TranslationWarnings(export));
    }

    private sealed class DefaultsModel : IContentModel
    {
        private const string Hash = "sha256:richtextauthor00000000000000000";

        public static ContentModel Model { get; } = Make();

        private static ContentModel Make()
        {
            var manifest = JsonNode.Parse(Aronia.TestModel.TestModel.Model.ManifestJson)!.AsObject();
            JsonArray Fields(string type) => manifest["types"]!.AsArray().Single(t => (string)t!["key"]! == type)!["fields"]!.AsArray();
            var body = Fields("article").OfType<JsonObject>().Single(f => (string?)f["key"] == "body").DeepClone();
            body["key"] = "abody";
            Fields("author").Add(body);
            var imageBody = body.DeepClone();
            imageBody["key"] = "ibody";
            Fields("image").Add(imageBody);
            JsonNode Field(string key, string kind, bool nullable, JsonNode value)
            {
                var field = Fields("author").OfType<JsonObject>().Single(f => (string?)f["key"] == "bio").DeepClone();
                field["key"] = key;
                field["kind"] = kind;
                field["nullable"] = nullable;
                field["default"] = value;
                return field;
            }
            var mood = Field("mood", "text", true, "Glad");
            var active = Field("active", "boolean", false, true);
            Fields("author").Add(mood);
            Fields("author").Add(active);
            manifest["hash"] = Hash;
            return new ContentModel(manifest.ToJsonString(), Hash, Aronia.TestModel.TestModel.Model.Types, Aronia.TestModel.TestModel.Model.Sites);
        }
    }

    // Rich text the plan writes as an empty document is its default, whichever way the plan writes it.
    [Theory]
    [InlineData("""{ $markdown: "Hei" }""", true)]
    [InlineData("""{ $html: "<p>Hei</p>" }""", true)]
    [InlineData("""{ type: doc, attrs: { schemaVersion: 1 }, content: [{ type: paragraph, content: [{ type: text, text: Hei }] }] }""", true)]
    [InlineData("""{ $markdown: "@texts/hei.md" }""", true)]
    [InlineData("""{ $markdown: "Hei" }""", false)]
    [InlineData("""{ $markdown: "@texts/hei.md" }""", false)]
    [InlineData("""{ $html: "<p>Hei</p>" }""", false)]
    public async Task A_translation_with_only_rich_text_warns_when_that_is_empty(string body, bool cleared)
    {
        await using var source = await SampleHost.StartAsync<DefaultsModel>();
        await using var target = await SampleHost.StartAsync<DefaultsModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var author = Id("ola");
        Directory.CreateDirectory(Path.Combine(folder, "texts"));
        await WriteAsync(folder, "texts/hei.md", "Hei\n");
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: author\n    key: ola\n    locale: en\n    fields: { name: Ola, bio: Hi }\n"
            + $"  - set: {{ $key: ola }}\n    locale: nb\n    fields: {{ abody: {body} }}\n"));
        await ApplyAndPublishAsync(cli, plan);
        if (cleared)
        {
            await UpdateAsync(cli, author, JsonNode.Parse("""{ "abody": { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [] } }""")!.AsObject(), "nb");
            await ConfirmedAsync(cli, "publish", author);
        }
        Assert.Contains("nb", Locales(await GetAsync(cli, author)));

        var export = (await cli.RunAsync("export", "--into", plan)).Ok();

        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal(!cleared, Locales(await GetAsync(to, author)).Contains("nb"));
        Assert.Equal(cleared ? [TranslationWarning("entry", author, "nb")] : [], TranslationWarnings(export));
    }

    // Exporting only the entry that made the image leaves a step that names it before the next step that makes it.
    [Theory]
    [InlineData("hero")]
    [InlineData("nested")]
    public async Task An_export_of_the_entry_that_let_go_of_an_image_makes_it_before_the_step_that_names_it(string shape)
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        await using var target = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var two = shape == "hero" ? DocsArticle("two", "en", asset)
            : $$$"""
                - create: article
                  key: two
                  site: docs
                  parent: { $key: front }
                  fields: { slug: two, heading: Two, publishedOn: 2026-01-03, author: { $key: kari }, feature: { type: hero, key: feat, fields: { headline: Nested, background: "{{{asset}}}" } } }

              """;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            DocsPage("front") + KariCreate
            + DocsArticle("one", "en", """{ $asset: "@files/dot.png", alt: Dot }""")
            + two
            + DocsArticle("three", "en", """{ $asset: "@files/dot.png", caption: T }""")));
        await ApplyAndPublishAsync(cli, plan);
        var written = await File.ReadAllTextAsync(plan, Ct);
        (await cli.RunAsync("export", Id("one"), "--into", plan)).Ok();
        Assert.Equal(written, await File.ReadAllTextAsync(plan, Ct));
        await UpdateAsync(cli, Id("one"), new JsonObject { ["hero"] = null });
        await ConfirmedAsync(cli, "publish", Id("one"));

        (await cli.RunAsync("export", Id("one"), "--into", plan)).Ok();

        await NothingChangesAsync(cli, plan);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        foreach (var id in new[] { asset, Id("one"), Id("two"), Id("three") })
        {
            Assert.Equal((await GetAsync(cli, id))["fields"]!.ToJsonString(), (await GetAsync(to, id))["fields"]!.ToJsonString());
        }
    }

    // The check counts the text this export writes to a file, not the one the file held before.
    [Fact]
    public async Task A_translation_whose_text_file_gets_its_first_text_does_not_warn()
    {
        await using var source = await SampleHost.StartAsync<DefaultsModel>();
        await using var target = await SampleHost.StartAsync<DefaultsModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var author = Id("ola");
        Directory.CreateDirectory(Path.Combine(folder, "texts"));
        await WriteAsync(folder, "texts/hei.md", "");
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: author\n    key: ola\n    locale: en\n    fields: { name: Ola, bio: Hi }\n"
            + "  - set: { $key: ola }\n    locale: nb\n    fields: { active: false, abody: { $markdown: \"@texts/hei.md\" } }\n"));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, author, JsonNode.Parse("""
            { "active": true, "abody": { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [{ "type": "paragraph", "content": [{ "type": "text", "text": "Ny" }] }] } }
            """)!.AsObject(), "nb");
        await ConfirmedAsync(cli, "publish", author);

        var export = (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Equal("Ny\n", await File.ReadAllTextAsync(Path.Combine(folder, "texts", "hei.md"), Ct));
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Contains("nb", Locales(await GetAsync(to, author)));
        Assert.Empty(TranslationWarnings(export));
    }

    // Null is a value of its own for a field whose default is something else.
    [Theory]
    [InlineData("null", false)]
    [InlineData("Sur", true)]
    public async Task A_translation_with_only_a_null_where_the_default_is_a_value_does_not_warn(string mood, bool cleared)
    {
        await using var source = await SampleHost.StartAsync<DefaultsModel>();
        await using var target = await SampleHost.StartAsync<DefaultsModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var author = Id("ola");
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: author\n    key: ola\n    locale: en\n    fields: { name: Ola, bio: Hi }\n"
            + $"  - set: {{ $key: ola }}\n    locale: nb\n    fields: {{ mood: {mood} }}\n"));
        await ApplyAndPublishAsync(cli, plan);
        if (cleared)
        {
            await UpdateAsync(cli, author, new JsonObject { ["mood"] = null }, "nb");
            await ConfirmedAsync(cli, "publish", author);
        }

        var export = (await cli.RunAsync("export", "--into", plan)).Ok();

        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        var nb = await GetAsync(to, author, "nb");
        Assert.Contains("nb", Locales(nb));
        Assert.Null(nb["fields"]!["mood"]);
        Assert.Empty(TranslationWarnings(export));
    }

    // An image's rich text the plan never mentions is its default, so nothing is written for it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_unchanged_plan_stays_as_written_when_images_have_rich_text(bool createStep)
    {
        await using var source = await SampleHost.StartAsync<DefaultsModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            (createStep ? $"  - create: image\n    id: {asset}\n    locale: en\n    fields: {{ blob: {{ $blob: \"@files/dot.png\" }}, alt: Dot }}\n" : "")
            + DocsPage("front") + KariCreate
            + DocsArticle("one", "en", """{ $asset: "@files/dot.png" }""")));
        await ApplyAndPublishAsync(cli, plan);
        var written = await File.ReadAllTextAsync(plan, Ct);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Equal(written, await File.ReadAllTextAsync(plan, Ct));
    }

    private static string FieldsText(JsonNode entry) => Stable(entry["fields"]);

    private static string Stable(JsonNode? node) => StableNode(node)?.ToJsonString() ?? "null";

    private static JsonNode? StableNode(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj.Where(p => p.Key != "key").Select(p => KeyValuePair.Create(p.Key, StableNode(p.Value)))),
        JsonArray array => new JsonArray([.. array.Select(StableNode)]),
        _ => node?.DeepClone(),
    };

    private static string Ref(string form, string assetId, string dotSha) => form switch
    {
        "id" => assetId,
        "other-spelling" => assetId.Replace("-", "", StringComparison.Ordinal).ToUpperInvariant(),
        "id-object" => $"{{ id: {assetId} }}",
        "key-asset" => $"{{ $key: \"asset:{dotSha}\" }}",
        "nested" => $"{{ $key: \"asset:{dotSha}\" }}",
        _ => throw new ArgumentOutOfRangeException(nameof(form)),
    };

    private static string DocsRefArticle(string key, string form, string assetId, string dotSha)
    {
        if (form != "nested")
        {
            return DocsArticle(key, "en", Ref(form, assetId, dotSha));
        }
        var nested = $$"""{ type: hero, fields: { headline: Nested, background: {{Ref("key-asset", assetId, dotSha)}} } }""";
        return $"  - create: article\n    key: {key}\n    site: docs\n    parent: {{ $key: front }}\n    fields: {{ slug: {key}, heading: {key}, publishedOn: 2026-01-03, author: {{ $key: kari }}, feature: {nested} }}\n";
    }

    [Theory]
    [InlineData("lost")]
    [InlineData("reverted")]
    [InlineData("set-step")]
    public async Task A_partial_export_that_takes_away_an_images_last_writer_keeps_the_sites_value(string shape)
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var steps = shape switch
        {
            "lost" => Page("front") + Journal
                + Article("one", """{ $asset: "@files/dot.png", alt: Dot }""")
                + Article("two", """{ $asset: "@files/dot.png" }"""),
            "reverted" => Page("front") + Journal
                + Article("one", """{ $asset: "@files/dot.png", alt: First }""")
                + Article("two", """{ $asset: "@files/dot.png", alt: Second }"""),
            "set-step" => Page("front") + Journal
                + "  - create: article\n    key: one\n    site: main\n    fields: { slug: one, heading: one, publishedOn: 2026-01-02 }\n"
                + "  - set: { $key: one }\n    locale: en\n    fields: { hero: { $asset: \"@files/dot.png\", alt: Dot } }\n"
                + Article("two", """{ $asset: "@files/dot.png" }"""),
            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };
        var plan = await WriteAsync(folder, "plan.yaml", Plan(steps));
        await ApplyAndPublishAsync(cli, plan);
        var edited = shape == "reverted" ? Id("two") : Id("one");
        await UpdateAsync(cli, edited, new JsonObject { ["hero"] = null });
        await ConfirmedAsync(cli, "publish", edited);
        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [asset] = FieldsText(await GetAsync(cli, asset)),
            [Id("one")] = FieldsText(await GetAsync(cli, Id("one"))),
            [Id("two")] = FieldsText(await GetAsync(cli, Id("two"))),
        };
        var beforeExport = await File.ReadAllTextAsync(plan, Ct);
        var export = (await cli.RunAsync("export", edited, "--into", plan)).Ok();
        Assert.Empty(Warnings(export));
        Assert.NotEqual(beforeExport, await File.ReadAllTextAsync(plan, Ct));

        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        foreach (var (id, fields) in expected)
        {
            Assert.Equal(fields, FieldsText(await GetAsync(to, id)));
        }
        await NothingChangesAsync(cli, plan);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("other-spelling")]
    [InlineData("id-object")]
    [InlineData("key-asset")]
    [InlineData("nested")]
    public async Task A_partial_export_that_takes_away_the_asset_value_a_remaining_reference_names_gives_the_image_its_own_step(string form)
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        await using var target = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var dot = Convert.FromBase64String(Png);
        var asset = AssetId(dot);
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            DocsPage("front") + KariCreate
            + DocsArticle("one", "en", """{ $asset: "@files/dot.png", alt: Dot }""")
            + DocsRefArticle("two", form, asset, Sha(dot))));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, Id("one"), new JsonObject { ["hero"] = null });
        await ConfirmedAsync(cli, "publish", Id("one"));
        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [asset] = FieldsText(await GetAsync(cli, asset)),
            [Id("one")] = FieldsText(await GetAsync(cli, Id("one"))),
            [Id("two")] = FieldsText(await GetAsync(cli, Id("two"))),
        };

        var export = (await cli.RunAsync("export", Id("one"), "--into", plan)).Ok();

        Assert.Empty(Warnings(export));
        Assert.Contains((await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>(), s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        foreach (var (id, fields) in expected)
        {
            Assert.Equal(fields, FieldsText(await GetAsync(to, id)));
        }
        await NothingChangesAsync(cli, plan);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("other-spelling")]
    [InlineData("id-object")]
    [InlineData("key-asset")]
    [InlineData("nested")]
    public async Task A_partial_export_of_the_entry_that_let_go_of_an_image_named_by_any_reference_still_makes_it(string form)
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        await using var target = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var dot = Convert.FromBase64String(Png);
        var asset = AssetId(dot);
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            DocsPage("front") + KariCreate
            + DocsArticle("one", "en", """{ $asset: "@files/dot.png" }""")
            + DocsRefArticle("two", form, asset, Sha(dot))));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, Id("one"), new JsonObject { ["hero"] = null });
        await ConfirmedAsync(cli, "publish", Id("one"));
        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [asset] = FieldsText(await GetAsync(cli, asset)),
            [Id("one")] = FieldsText(await GetAsync(cli, Id("one"))),
            [Id("two")] = FieldsText(await GetAsync(cli, Id("two"))),
        };

        var export = (await cli.RunAsync("export", Id("one"), "--into", plan)).Ok();

        Assert.DoesNotContain(Warnings(export), w => w.Contains("No step of the plan makes or names", StringComparison.OrdinalIgnoreCase));
        Assert.Contains((await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>(), s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        foreach (var (id, fields) in expected)
        {
            Assert.Equal(fields, FieldsText(await GetAsync(to, id)));
        }
        await NothingChangesAsync(cli, plan);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("other-spelling")]
    [InlineData("id-object")]
    [InlineData("key-asset")]
    [InlineData("nested")]
    public async Task A_full_export_makes_an_image_named_by_any_reference_before_a_later_maker_that_replaces_the_first(string form)
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        await using var target = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var dot = Convert.FromBase64String(Png);
        var asset = AssetId(dot);
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            DocsPage("front") + KariCreate
            + DocsArticle("one", "en", """{ $asset: "@files/dot.png" }""")
            + DocsRefArticle("two", form, asset, Sha(dot))
            + DocsArticle("three", "en", """{ $asset: "@files/dot.png", caption: T }""")));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, Id("one"), new JsonObject { ["hero"] = null });
        await ConfirmedAsync(cli, "publish", Id("one"));
        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [asset] = FieldsText(await GetAsync(cli, asset)),
            [Id("one")] = FieldsText(await GetAsync(cli, Id("one"))),
            [Id("two")] = FieldsText(await GetAsync(cli, Id("two"))),
            [Id("three")] = FieldsText(await GetAsync(cli, Id("three"))),
        };

        var export = (await cli.RunAsync("export", "--into", plan)).Ok();

        Assert.Empty(Warnings(export));
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        foreach (var (id, fields) in expected)
        {
            Assert.Equal(fields, FieldsText(await GetAsync(to, id)));
        }
        await NothingChangesAsync(cli, plan);
    }

    [Fact]
    public async Task A_partial_export_that_takes_away_an_earlier_writer_leaves_the_image_untouched()
    {
        await using var source = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + Article("one", """{ $asset: "@files/dot.png", alt: First }""")
            + Article("two", """{ $asset: "@files/dot.png", alt: Second }""")));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, asset, new JsonObject { ["alt"] = "Edited" });
        await ConfirmedAsync(cli, "publish", asset);
        await UpdateAsync(cli, Id("one"), new JsonObject { ["hero"] = null });
        await ConfirmedAsync(cli, "publish", Id("one"));

        (await cli.RunAsync("export", Id("one"), "--into", plan)).Ok();

        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        var two = steps.Single(s => (string?)s["key"] == "two");
        Assert.Equal("Second", (string?)two["fields"]!["hero"]!["alt"]);
        Assert.DoesNotContain(steps, s => (string?)s["create"] == "image");
    }

    [Fact]
    public async Task A_partial_export_leaves_an_unrelated_image_untouched()
    {
        await using var source = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var two = AssetId(Convert.FromBase64String(Png2));
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + Article("one", """{ $asset: "@files/dot.png", alt: Dot }""")
            + Article("two", """{ $asset: "@files/two.png", alt: Two }""")));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, two, new JsonObject { ["alt"] = "Edited" });
        await ConfirmedAsync(cli, "publish", two);
        var before = await SnapshotAsync(folder);

        (await cli.RunAsync("export", Id("one"), "--into", plan)).Ok();

        AssertSameFiles(before, await SnapshotAsync(folder), "partial export of an unrelated image");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_unchanged_export_into_leaves_the_plan_and_its_files_byte_for_byte(bool full)
    {
        await using var source = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            Page("front") + Journal
            + Article("one", """{ $asset: "@files/dot.png", alt: Dot }""")
            + Article("two", """{ $asset: "@files/dot.png" }""")));
        await ApplyAndPublishAsync(cli, plan);
        var before = await SnapshotAsync(folder);

        if (full)
        {
            (await cli.RunAsync("export", "--into", plan)).Ok();
        }
        else
        {
            (await cli.RunAsync("export", Id("one"), "--into", plan)).Ok();
        }

        AssertSameFiles(before, await SnapshotAsync(folder), full ? "unchanged full export" : "unchanged partial export");
        await NothingChangesAsync(cli, plan);
    }

    private static string MarkdownLink(string form, string sha, string assetId) => form switch
    {
        "asset-key" => $"[it](aronia:$asset:{sha})",
        "asset-key-anchor" => $"[it](aronia:$asset:{sha}#top)",
        "asset-key-auto" => $"<aronia:$asset:{sha}>",
        "id" => $"[it](aronia:{assetId})",
        "id-upper" => $"[it](aronia:{assetId.ToUpperInvariant()})",
        "id-query-anchor" => $"[it](aronia:{assetId}?tab=news#top)",
        "id-auto" => $"<aronia:{assetId}>",
        _ => throw new ArgumentOutOfRangeException(nameof(form)),
    };

    private static string MarkdownValue(string markdown) => "{ $markdown: " + JsonSerializer.Serialize(markdown) + " }";

    private static async Task PartialExportKeepsMarkdownLinkedImageAsync(string place, string form)
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        await using var target = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var dot = Convert.FromBase64String(Png);
        var (sha, asset) = (Sha(dot), AssetId(dot));
        var link = MarkdownLink(form, sha, asset);
        var oneBody = place == "exported" ? $", body: {MarkdownValue(link)}" : "";
        var twoFields = place switch
        {
            "inline" or "exported" or "localized" => $", body: {MarkdownValue(link)}",
            "file" => ", body: { $markdown: \"@texts/body.md\" }",
            "component" => $", sections: [ {{ type: faq, fields: {{ items: [ {{ type: faqItem, fields: {{ question: Q, answer: {MarkdownValue(link)} }} }} ] }} }} ]",
            _ => throw new ArgumentOutOfRangeException(nameof(place)),
        };
        if (place == "file")
        {
            Directory.CreateDirectory(Path.Combine(folder, "texts"));
            await File.WriteAllTextAsync(Path.Combine(folder, "texts", "body.md"), link + "\n", Ct);
        }
        var twoLocale = place == "localized" ? "nb" : null;
        var twoStep =
            $"  - create: article\n    key: two\n    site: docs\n    parent: {{ $key: front }}\n"
            + (twoLocale is null ? "" : $"    locale: {twoLocale}\n")
            + $"    fields: {{ slug: two, heading: Two, publishedOn: 2026-01-03, author: {{ $key: kari }}{twoFields} }}\n";
        var steps =
            DocsPage("front") + KariCreate
            + $"  - create: article\n    key: one\n    site: docs\n    parent: {{ $key: front }}\n    fields: {{ slug: one, heading: One, publishedOn: 2026-01-02, author: {{ $key: kari }}, hero: {{ $asset: \"@files/dot.png\", alt: Dot }}{oneBody} }}\n"
            + twoStep;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(steps));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, Id("one"), new JsonObject { ["hero"] = null });
        await ConfirmedAsync(cli, "publish", Id("one"));
        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [asset] = FieldsText(await GetAsync(cli, asset)),
            [Id("one")] = FieldsText(await GetAsync(cli, Id("one"))),
            [Id("two")] = FieldsText(await GetAsync(cli, Id("two"), twoLocale)),
        };

        var export = (await cli.RunAsync("export", Id("one"), "--into", plan)).Ok();

        Assert.Empty(Warnings(export));
        Assert.Contains((await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>(), s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal(expected[asset], FieldsText(await GetAsync(to, asset)));
        Assert.Equal(expected[Id("one")], FieldsText(await GetAsync(to, Id("one"))));
        Assert.Equal(expected[Id("two")], FieldsText(await GetAsync(to, Id("two"), twoLocale)));
        await NothingChangesAsync(cli, plan);
    }

    [Theory]
    [InlineData("asset-key")]
    [InlineData("asset-key-anchor")]
    [InlineData("asset-key-auto")]
    [InlineData("id")]
    [InlineData("id-upper")]
    [InlineData("id-query-anchor")]
    [InlineData("id-auto")]
    public async Task A_partial_export_keeps_an_image_named_only_by_a_markdown_link_in_each_address_form(string form)
    {
        await PartialExportKeepsMarkdownLinkedImageAsync("inline", form);
    }

    [Theory]
    [InlineData("file")]
    [InlineData("component")]
    [InlineData("localized")]
    [InlineData("exported")]
    public async Task A_partial_export_keeps_an_image_named_only_by_a_markdown_link_wherever_the_text_stands(string place)
    {
        await PartialExportKeepsMarkdownLinkedImageAsync(place, "asset-key");
    }

    [Theory]
    [InlineData("code-block")]
    [InlineData("escaped")]
    [InlineData("image-alt")]
    public async Task A_partial_export_ignores_an_image_address_that_is_not_a_markdown_link(string kind)
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        await using var target = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var dot = Convert.FromBase64String(Png);
        var sha = Sha(dot);
        var text = kind switch
        {
            "code-block" => $"[it](aronia:$asset:{sha})",
            "escaped" => $"\\[it](aronia:$asset:{sha})",
            _ => $"[x](aronia:$asset:{sha})",
        };
        var markdown = kind switch
        {
            "code-block" => $"```\n{text}\n```",
            "image-alt" => $"![alt {text}](https://example.com/a.png)",
            _ => text,
        };
        var steps =
            DocsPage("front") + KariCreate
            + "  - create: article\n    key: one\n    site: docs\n    parent: { $key: front }\n    fields: { slug: one, heading: One, publishedOn: 2026-01-02, author: { $key: kari }, hero: { $asset: \"@files/dot.png\", alt: Dot } }\n"
            + $"  - create: article\n    key: two\n    site: docs\n    parent: {{ $key: front }}\n    fields: {{ slug: two, heading: Two, publishedOn: 2026-01-03, author: {{ $key: kari }}, body: {MarkdownValue(markdown)} }}\n";
        var plan = await WriteAsync(folder, "plan.yaml", Plan(steps));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, Id("one"), new JsonObject { ["hero"] = null });
        await ConfirmedAsync(cli, "publish", Id("one"));

        (await cli.RunAsync("export", Id("one"), "--into", plan)).Ok();

        Assert.DoesNotContain((await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>(), s => (string?)s["create"] == "image");
        await NothingChangesAsync(cli, plan);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal(FieldsText(await GetAsync(cli, Id("two"))), FieldsText(await GetAsync(to, Id("two"))));
        Assert.Equal(FieldsText(await GetAsync(cli, Id("one"))), FieldsText(await GetAsync(to, Id("one"))));
    }

    private sealed class RichTextFieldsModel : IContentModel
    {
        private const string Hash = "sha256:richtextfields0000000000000000";

        public static ContentModel Model { get; } = Make();

        private static ContentModel Make()
        {
            var manifest = JsonNode.Parse(Aronia.TestModel.TestModel.Model.ManifestJson)!.AsObject();
            JsonArray Fields(string type) => manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == type)!["fields"]!.AsArray();
            var template = Fields("article").OfType<JsonObject>().Single(f => (string?)f["key"] == "body").DeepClone().AsObject();
            JsonObject RichText(string key)
            {
                var field = template.DeepClone().AsObject();
                field["key"] = key;
                field["localized"] = false;
                field["required"] = false;
                field["nullable"] = true;
                return field;
            }
            Fields("hero").Add(RichText("note"));
            var seo = Fields("article").OfType<JsonObject>().Single(f => (string?)f["key"] == "seo").DeepClone().AsObject();
            seo["localized"] = false;
            Fields("hero").Add(seo.DeepClone());
            var imageFields = Fields("image");
            imageFields.Add(RichText("note"));
            imageFields.Add(seo.DeepClone());
            Fields("tag").Add(RichText("note"));
            Fields("file").Add(RichText("fileNote"));
            var docFile = Fields("article").OfType<JsonObject>().Single(f => (string?)f["key"] == "hero").DeepClone().AsObject();
            docFile["key"] = "docFile";
            docFile["localized"] = false;
            docFile["targets"] = new JsonArray("file");
            Fields("article").Add(docFile);
            var jsonTemplate = Fields("landingPage").OfType<JsonObject>().Single(f => (string?)f["key"] == "extra").DeepClone().AsObject();
            jsonTemplate["key"] = "raw";
            imageFields.Add(jsonTemplate);
            Fields("article").Add(jsonTemplate.DeepClone());
            var data = jsonTemplate.DeepClone().AsObject();
            data["key"] = "data";
            imageFields.Add(data);
            Fields("file").Add(RichText("data"));
            var seoFields = manifest["objects"]!.AsArray().Single(o => (string?)o!["name"] == "SeoMeta")!["fields"]!.AsArray();
            seoFields.Add(RichText("note"));
            manifest["hash"] = Hash;
            return new ContentModel(manifest.ToJsonString(), Hash, Aronia.TestModel.TestModel.Model.Types, Aronia.TestModel.TestModel.Model.Sites);
        }
    }

    private static string MarkdownArticleTwo(string extra)
    {
        return $"  - create: article\n    key: two\n    site: docs\n    parent: {{ $key: front }}\n    fields: {{ slug: two, heading: Two, publishedOn: 2026-01-03, author: {{ $key: kari }}{extra} }}\n";
    }

    [Theory]
    [InlineData("object")]
    [InlineData("component")]
    [InlineData("asset")]
    public async Task A_partial_export_reads_markdown_only_in_rich_text_fields_of_the_type(string place)
    {
        await using var source = await SampleHost.StartAsync<RichTextFieldsModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var dot = Convert.FromBase64String(Png);
        var (sha, asset) = (Sha(dot), AssetId(dot));
        var link = $"[it](aronia:$asset:{sha})";
        var twoExtra = place switch
        {
            "object" => $", seo: {{ title: Seo, noIndex: false, note: {MarkdownValue(link)} }}",
            "component" => $", feature: {{ type: hero, fields: {{ headline: Hero, note: {MarkdownValue(link)} }} }}",
            "asset" => $", hero: {{ $asset: \"@files/two.png\", alt: Two, note: {MarkdownValue(link)} }}",
            _ => throw new ArgumentOutOfRangeException(nameof(place)),
        };
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            DocsPage("front") + KariCreate
            + DocsArticle("one", "en", """{ $asset: "@files/dot.png", alt: Dot }""")
            + MarkdownArticleTwo(twoExtra)));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, Id("one"), new JsonObject { ["hero"] = null });
        await ConfirmedAsync(cli, "publish", Id("one"));

        var export = (await cli.RunAsync("export", Id("one"), "--into", plan)).Ok();

        Assert.Empty(Warnings(export));
        Assert.Contains((await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>(), s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
    }

    [Theory]
    [InlineData("json")]
    [InlineData("asset-json")]
    public async Task A_partial_export_ignores_markdown_outside_rich_text_fields_of_the_type(string place)
    {
        await using var source = await SampleHost.StartAsync<RichTextFieldsModel>();
        await using var target = await SampleHost.StartAsync<RichTextFieldsModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var dot = Convert.FromBase64String(Png);
        var sha = Sha(dot);
        var link = $"[it](aronia:$asset:{sha})";
        var twoExtra = place == "json"
            ? $", raw: {MarkdownValue(link)}"
            : $", hero: {{ $asset: \"@files/two.png\", alt: Two, raw: {MarkdownValue(link)} }}";
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            DocsPage("front") + KariCreate
            + DocsArticle("one", "en", """{ $asset: "@files/dot.png", alt: Dot }""")
            + MarkdownArticleTwo(twoExtra)));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, Id("one"), new JsonObject { ["hero"] = null });
        await ConfirmedAsync(cli, "publish", Id("one"));

        var export = (await cli.RunAsync("export", Id("one"), "--into", plan)).Ok();

        Assert.DoesNotContain((await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>(), s => (string?)s["create"] == "image");
        await NothingChangesAsync(cli, plan);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal(FieldsText(await GetAsync(cli, Id("two"))), FieldsText(await GetAsync(to, Id("two"))));
    }

    private static async Task ExportWithUnreadableOrLongTextFileAsync(string kind)
    {
        if (kind == "unreadable" && OperatingSystem.IsWindows())
        {
            return;
        }
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        Directory.CreateDirectory(Path.Combine(folder, "texts"));
        var dot = Convert.FromBase64String(Png);
        var sha = Sha(dot);
        var link = $"[it](aronia:$asset:{sha})";
        var path = Path.Combine(folder, "texts", "body.md");
        await File.WriteAllTextAsync(path, link + "\n", Ct);
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            DocsPage("front") + KariCreate
            + DocsArticle("one", "en", """{ $asset: "@files/dot.png", alt: Dot }""")
            + MarkdownArticleTwo(", body: { $markdown: \"@texts/body.md\" }")));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, Id("one"), new JsonObject { ["hero"] = null });
        await ConfirmedAsync(cli, "publish", Id("one"));
        if (kind == "unreadable")
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.None);
            }
        }
        else if (kind == "long")
        {
            await File.WriteAllTextAsync(path, link + "\n" + new string('x', Markdown.MaxLength), Ct);
        }
        else if (kind == "directory")
        {
            File.Delete(path);
            Directory.CreateDirectory(path);
        }
        try
        {
            var export = (await cli.RunAsync("export", Id("one"), "--into", plan)).Ok();

            Assert.DoesNotContain((await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>(), s => (string?)s["create"] == "image");
        }
        finally
        {
            if (kind == "unreadable" && File.Exists(path) && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
    }

    [Theory]
    [InlineData("unreadable")]
    [InlineData("long")]
    [InlineData("directory")]
    public async Task A_partial_export_ignores_a_markdown_file_it_cannot_read_or_that_is_too_long(string kind)
    {
        await ExportWithUnreadableOrLongTextFileAsync(kind);
    }

    [Theory]
    [InlineData("no-link")]
    [InlineData("link")]
    public async Task A_partial_export_sees_the_pending_markdown_file_content_when_it_names_an_image(string change)
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        await using var target = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        Directory.CreateDirectory(Path.Combine(folder, "texts"));
        var dot = Convert.FromBase64String(Png);
        var (sha, asset) = (Sha(dot), AssetId(dot));
        var link = $"[it](aronia:$asset:{sha})";
        var idLink = $"[it](aronia:{asset})";
        var oldText = change == "no-link" ? link : "No link";
        var newText = change == "no-link" ? "No link" : idLink;
        var path = Path.Combine(folder, "texts", "body.md");
        await File.WriteAllTextAsync(path, oldText + "\n", Ct);
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            DocsPage("front") + KariCreate
            + "  - create: article\n    key: one\n    site: docs\n    parent: { $key: front }\n    fields: { slug: one, heading: One, publishedOn: 2026-01-02, author: { $key: kari }, body: { $markdown: \"@texts/body.md\" }, hero: { $asset: \"@files/dot.png\", alt: Dot } }\n"));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, Id("one"), new JsonObject { ["hero"] = null, ["body"] = new JsonObject { ["$markdown"] = newText } });
        await ConfirmedAsync(cli, "publish", Id("one"));
        var expected = FieldsText(await GetAsync(cli, Id("one")));

        var export = (await cli.RunAsync("export", Id("one"), "--into", plan)).Ok();

        var exported = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Empty(Warnings(export));
        if (change == "no-link")
        {
            Assert.Equal("No link", (await File.ReadAllTextAsync(path, Ct)).TrimEnd('\n'));
            Assert.DoesNotContain(exported, s => (string?)s["create"] == "image");
            await NothingChangesAsync(cli, plan);
            var (to, toFolder) = await SessionAsync(target);
            using var toSession = to;
            await CopyPlanAsync(folder, "plan.yaml", toFolder);
            await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
            Assert.Equal(expected, FieldsText(await GetAsync(to, Id("one"))));
        }
        else
        {
            Assert.DoesNotContain("No link", await File.ReadAllTextAsync(path, Ct), StringComparison.Ordinal);
            var image = Assert.Single(exported, s => (string?)s["create"] == "image");
            Assert.Equal(asset, (string?)image["id"]);
            await NothingChangesAsync(cli, plan);
            var (to, toFolder) = await SessionAsync(target);
            using var toSession = to;
            await CopyPlanAsync(folder, "plan.yaml", toFolder);
            await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
            Assert.Equal(expected, FieldsText(await GetAsync(to, Id("one"))));
            Assert.Equal(FieldsText(await GetAsync(cli, asset)), FieldsText(await GetAsync(to, asset)));
        }
    }

    [Theory]
    [InlineData("single-component")]
    [InlineData("component-key")]
    [InlineData("component-item")]
    [InlineData("component-index")]
    [InlineData("nested-components")]
    [InlineData("object-in-component")]
    [InlineData("localized")]
    [InlineData("asset-field")]
    public async Task A_partial_export_reads_markdown_along_component_paths(string place)
    {
        await using var source = await SampleHost.StartAsync<RichTextFieldsModel>();
        await using var target = await SampleHost.StartAsync<RichTextFieldsModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var dot = Convert.FromBase64String(Png);
        var (sha, asset) = (Sha(dot), AssetId(dot));
        var link = $"[it](aronia:$asset:{sha})";
        var md = MarkdownValue(link);
        var twoExtra = place switch
        {
            "single-component" => $", feature: {{ type: hero, fields: {{ headline: Hero }} }}, \"feature.note\": {md}",
            "component-key" => $", sections: [ {{ type: hero, key: h1, fields: {{ headline: Hero }} }} ], \"sections[k:h1].note\": {md}",
            "component-item" => $", sections: [ {{ type: hero, key: h1, fields: {{ headline: Hero }} }} ], \"sections[k:h1]\": {{ type: hero, fields: {{ headline: Hero, note: {md} }} }}",
            "component-index" => $", sections: [ {{ type: hero, key: h1, fields: {{ headline: Hero, note: {md} }} }} ]",
            "nested-components" => $", sections: [ {{ type: faq, key: f1, fields: {{ items: [ {{ type: faqItem, key: q1, fields: {{ question: Q, answer: {{ $markdown: Base }} }} }} ] }} }} ], \"sections[k:f1].items[k:q1].answer\": {md}",
            "object-in-component" => $", feature: {{ type: hero, fields: {{ headline: Hero, seo: {{ title: Search, noIndex: false }} }} }}, \"feature.seo.note\": {md}",
            "localized" => "",
            "asset-field" => $", hero: {{ $asset: \"@files/two.png\", alt: Two, \"seo.note\": {md} }}",
            _ => throw new ArgumentOutOfRangeException(nameof(place)),
        };
        var steps = DocsPage("front") + KariCreate
            + DocsArticle("one", "en", """{ $asset: "@files/dot.png", alt: Dot }""")
            + MarkdownArticleTwo(twoExtra)
            + (place == "localized"
                ? $"  - set: {{ $key: two }}\n    locale: nb\n    fields: {{ slug: two, heading: Two, feature: {{ type: hero, fields: {{ headline: Hero }} }}, \"feature.note\": {md} }}\n"
                : "");
        var plan = await WriteAsync(folder, "plan.yaml", Plan(steps));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, Id("one"), new JsonObject { ["hero"] = null });
        await ConfirmedAsync(cli, "publish", Id("one"));
        var locale = place == "localized" ? "nb" : null;
        var expectedTwo = FieldsText(await GetAsync(cli, Id("two"), locale));

        var export = (await cli.RunAsync("export", Id("one"), "--into", plan)).Ok();

        Assert.Empty(Warnings(export));
        Assert.Contains((await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>(), s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
        await NothingChangesAsync(cli, plan);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal(expectedTwo, FieldsText(await GetAsync(to, Id("two"), locale)));
    }

    // Case a: a component item's type changes between steps.
    [Fact]
    public async Task A_partial_export_reads_markdown_when_a_component_item_changes_type_between_steps()
    {
        await using var source = await SampleHost.StartAsync<RichTextFieldsModel>();
        await using var target = await SampleHost.StartAsync<RichTextFieldsModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var dot = Convert.FromBase64String(Png);
        var (sha, asset) = (Sha(dot), AssetId(dot));
        var md = MarkdownValue($"[it](aronia:$asset:{sha})");
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            DocsPage("front") + KariCreate
            + DocsArticle("one", "en", """{ $asset: "@files/dot.png", alt: Dot }""")
            + "  - create: article\n    key: two\n    site: docs\n    parent: { $key: front }\n    fields: { slug: two, heading: Two, publishedOn: 2026-01-03, author: { $key: kari }, sections: [ { type: faq, key: a1, fields: { items: [] } } ] }\n"
            + "  - set: { $key: two }\n    fields: { sections: [ { type: hero, key: a1, fields: { headline: Hero } } ] }\n"
            + $"  - set: {{ $key: two }}\n    fields: {{ \"sections[k:a1].note\": {md} }}\n"));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, Id("one"), new JsonObject { ["hero"] = null });
        await ConfirmedAsync(cli, "publish", Id("one"));
        var expectedTwo = FieldsText(await GetAsync(cli, Id("two")));

        var export = (await cli.RunAsync("export", Id("one"), "--into", plan)).Ok();

        Assert.Empty(Warnings(export));
        Assert.Contains((await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>(), s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal(expectedTwo, FieldsText(await GetAsync(to, Id("two"))));
    }

    // Case b: the same component key has another type per locale.
    [Fact]
    public async Task A_partial_export_reads_markdown_when_a_component_item_has_another_type_in_a_locale()
    {
        await using var source = await SampleHost.StartAsync<RichTextFieldsModel>();
        await using var target = await SampleHost.StartAsync<RichTextFieldsModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var dot = Convert.FromBase64String(Png);
        var (sha, asset) = (Sha(dot), AssetId(dot));
        var md = MarkdownValue($"[it](aronia:$asset:{sha})");
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            DocsPage("front") + KariCreate
            + DocsArticle("one", "en", """{ $asset: "@files/dot.png", alt: Dot }""")
            + "  - create: article\n    key: two\n    site: docs\n    parent: { $key: front }\n    fields: { slug: two, heading: Two, publishedOn: 2026-01-03, author: { $key: kari }, sections: [ { type: faq, key: a1, fields: { items: [] } } ] }\n"
            + "  - set: { $key: two }\n    locale: nb\n    fields: { slug: to, heading: To, sections: [ { type: hero, key: a1, fields: { headline: Hero } } ] }\n"
            + $"  - set: {{ $key: two }}\n    locale: nb\n    fields: {{ \"sections[k:a1].note\": {md} }}\n"));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, Id("one"), new JsonObject { ["hero"] = null });
        await ConfirmedAsync(cli, "publish", Id("one"));
        var expectedTwo = FieldsText(await GetAsync(cli, Id("two"), "nb"));

        var export = (await cli.RunAsync("export", Id("one"), "--into", plan)).Ok();

        Assert.Empty(Warnings(export));
        Assert.Contains((await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>(), s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal(expectedTwo, FieldsText(await GetAsync(to, Id("two"), "nb")));
    }

    // Case c: a set step by id on an entry the plan neither creates nor exports.
    [Fact]
    public async Task A_partial_export_reads_markdown_in_a_set_by_id_step_for_an_entry_outside_the_plan()
    {
        await using var source = await SampleHost.StartAsync<RichTextFieldsModel>();
        await using var target = await SampleHost.StartAsync<RichTextFieldsModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var setup = Plan("  - create: tag\n    key: other\n    fields: { label: Other }\n");
        var plan = await WriteAsync(folder, "plan.yaml", setup);
        await ApplyAndPublishAsync(cli, plan);
        var dot = Convert.FromBase64String(Png);
        var (sha, asset) = (Sha(dot), AssetId(dot));
        var md = MarkdownValue($"[it](aronia:$asset:{sha})");
        var other = Id("other");
        await File.WriteAllTextAsync(plan, Plan(
            DocsPage("front") + KariCreate
            + DocsArticle("one", "en", """{ $asset: "@files/dot.png", alt: Dot }""")
            + $"  - set: {other}\n    fields: {{ note: {md} }}\n"), Ct);
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, Id("one"), new JsonObject { ["hero"] = null });
        await ConfirmedAsync(cli, "publish", Id("one"));
        var expectedOther = FieldsText(await GetAsync(cli, other));

        var export = (await cli.RunAsync("export", Id("one"), "--into", plan)).Ok();

        Assert.Empty(Warnings(export));
        Assert.Contains((await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>(), s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
        await NothingChangesAsync(cli, plan);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        var otherPlan = await WriteAsync(toFolder, "other.yaml", setup);
        await ApplyAndPublishAsync(to, otherPlan);
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal(expectedOther, FieldsText(await GetAsync(to, other)));
    }

    // Case d: a type named by its earlier key.
    [Fact]
    public async Task A_partial_export_reads_markdown_in_a_step_of_a_type_named_by_its_earlier_key()
    {
        await using var source = await SampleHost.StartAsync<RichTextFieldsModel>();
        await using var target = await SampleHost.StartAsync<RichTextFieldsModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var dot = Convert.FromBase64String(Png);
        var (sha, asset) = (Sha(dot), AssetId(dot));
        var md = MarkdownValue($"[it](aronia:$asset:{sha})");
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            DocsPage("front") + KariCreate
            + DocsArticle("one", "en", """{ $asset: "@files/dot.png", alt: Dot }""")
            + $"  - create: label\n    key: t\n    fields: {{ label: Label, note: {md} }}\n"));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, Id("one"), new JsonObject { ["hero"] = null });
        await ConfirmedAsync(cli, "publish", Id("one"));
        var expectedTag = FieldsText(await GetAsync(cli, Id("t")));

        var export = (await cli.RunAsync("export", Id("one"), "--into", plan)).Ok();

        Assert.Empty(Warnings(export));
        Assert.Contains((await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>(), s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal(expectedTag, FieldsText(await GetAsync(to, Id("t"))));
    }

    // Case e: a $asset file that isn't an image, without a type.
    [Fact]
    public async Task A_partial_export_reads_markdown_in_the_fields_of_a_typed_by_kind_asset_value()
    {
        await using var source = await SampleHost.StartAsync<RichTextFieldsModel>();
        await using var target = await SampleHost.StartAsync<RichTextFieldsModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var dot = Convert.FromBase64String(Png);
        var (sha, asset) = (Sha(dot), AssetId(dot));
        var md = MarkdownValue($"[it](aronia:$asset:{sha})");
        await WriteAsync(folder, "files/a.txt", "A text file.");
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            DocsPage("front") + KariCreate
            + DocsArticle("one", "en", """{ $asset: "@files/dot.png", alt: Dot }""")
            + $"  - create: article\n    key: two\n    site: docs\n    parent: {{ $key: front }}\n    fields: {{ slug: two, heading: Two, publishedOn: 2026-01-03, author: {{ $key: kari }}, docFile: {{ $asset: \"@files/a.txt\", fileNote: {md} }} }}\n"));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, Id("one"), new JsonObject { ["hero"] = null });
        await ConfirmedAsync(cli, "publish", Id("one"));
        var expectedTwo = FieldsText(await GetAsync(cli, Id("two")));

        var export = (await cli.RunAsync("export", Id("one"), "--into", plan)).Ok();

        Assert.Empty(Warnings(export));
        Assert.Contains((await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>(), s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
        await NothingChangesAsync(cli, plan);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal(expectedTwo, FieldsText(await GetAsync(to, Id("two"))));
    }

    // A key is a name, even when its text looks like the image's id.
    [Theory]
    [InlineData("reference")]
    [InlineData("step")]
    public async Task A_key_whose_text_is_an_images_id_does_not_name_the_image(string shape)
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        await using var target = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var asset = AssetId(Convert.FromBase64String(Png));
        var other = DocsArticle("other", "en", "null");
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            DocsPage("front") + KariCreate
            + (shape == "step" ? other.Replace("key: other", $"key: \"{asset}\"", StringComparison.Ordinal)
                : other.Replace("key: other", $"key: other\n    id: {Id(asset)}", StringComparison.Ordinal))
            + DocsArticle("one", "en", """{ $asset: "@files/dot.png", alt: Dot }""")
            + (shape == "step" ? "" : DocsArticle("two", "en", $"null, related: {{ $key: \"{asset}\" }}"))));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, Id("one"), new JsonObject { ["hero"] = null });
        await ConfirmedAsync(cli, "publish", Id("one"));

        (await cli.RunAsync("export", Id("one"), "--into", plan)).Ok();

        Assert.DoesNotContain((await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>(), s => (string?)s["create"] == "image");
        await NothingChangesAsync(cli, plan);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
    }

    private const string BodyArticle = "  - create: article\n    key: two\n    site: docs\n    parent: {{ $key: front }}\n    fields: {{ slug: two, heading: Two, publishedOn: 2026-01-03, author: {{ $key: kari }}, body: {0} }}\n";

    [Fact]
    public async Task A_partial_export_leaves_a_step_whose_text_file_is_outside_the_plan_folder_alone()
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var head = DocsPage("front") + KariCreate + DocsArticle("one", "en", """{ $asset: "@files/dot.png", alt: Dot }""");
        var plan = await WriteAsync(folder, "plan.yaml", Plan(head + string.Format(System.Globalization.CultureInfo.InvariantCulture, BodyArticle, "{ $markdown: \"Hello.\" }")));
        await ApplyAndPublishAsync(cli, plan);
        await WriteAsync(folder, "plan.yaml", Plan(head + string.Format(System.Globalization.CultureInfo.InvariantCulture, BodyArticle, "{ $markdown: \"@../outside.md\" }")));
        await UpdateAsync(cli, Id("one"), new JsonObject { ["heading"] = "Changed" });
        await ConfirmedAsync(cli, "publish", Id("one"));

        var export = (await cli.RunAsync("export", Id("one"), "--into", plan)).Ok();

        var warning = Assert.Single(Warnings(export));
        Assert.Contains("@../outside.md", warning, StringComparison.Ordinal);
        Assert.Contains("/steps/3", warning, StringComparison.Ordinal);
        Assert.Contains("links", warning, StringComparison.OrdinalIgnoreCase);
        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Equal("@../outside.md", (string?)steps.Single(s => (string?)s["key"] == "two")["fields"]!["body"]!["$markdown"]);
        Assert.Equal("Changed", (string?)steps.Single(s => (string?)s["key"] == "one")["fields"]!["heading"]);
    }

    [Fact]
    public async Task An_export_of_a_step_whose_text_file_is_outside_the_plan_folder_still_fails()
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var head = DocsPage("front") + KariCreate + DocsArticle("one", "en", """{ $asset: "@files/dot.png", alt: Dot }""");
        var plan = await WriteAsync(folder, "plan.yaml", Plan(head + string.Format(System.Globalization.CultureInfo.InvariantCulture, BodyArticle, "{ $markdown: \"Hello.\" }")));
        await ApplyAndPublishAsync(cli, plan);
        await WriteAsync(folder, "plan.yaml", Plan(head + string.Format(System.Globalization.CultureInfo.InvariantCulture, BodyArticle, "{ $markdown: \"@../outside.md\" }")));
        var before = await File.ReadAllTextAsync(plan, Ct);

        var export = await cli.RunAsync("export", Id("two"), "--into", plan);

        Assert.Equal(("usage", "badInput"), ((string?)export.Problem["code"], (string?)export.Problem["reason"]));
        Assert.Equal(before, await File.ReadAllTextAsync(plan, Ct));
    }

    [Fact]
    public async Task An_export_into_with_an_uncovered_unreadable_text_file_writes_the_same_plan_twice()
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        Directory.CreateDirectory(Path.Combine(folder, "texts"));
        await File.WriteAllTextAsync(Path.Combine(folder, "texts", "body.md"), "Hello.\n", Ct);
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            DocsPage("front") + KariCreate
            + DocsArticle("one", "en", """{ $asset: "@files/dot.png", alt: Dot }""")
            + string.Format(System.Globalization.CultureInfo.InvariantCulture, BodyArticle, "{ $markdown: \"@texts/body.md\" }")));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, Id("one"), new JsonObject { ["heading"] = "Changed" });
        await ConfirmedAsync(cli, "publish", Id("one"));
        File.Delete(Path.Combine(folder, "texts", "body.md"));

        var first = (await cli.RunAsync("export", Id("one"), "--into", plan)).Ok();
        var afterFirst = await File.ReadAllTextAsync(plan, Ct);
        var second = (await cli.RunAsync("export", Id("one"), "--into", plan)).Ok();
        var afterSecond = await File.ReadAllTextAsync(plan, Ct);

        Assert.Equal(afterFirst, afterSecond);
        var warning = Assert.Single(Warnings(first));
        Assert.Contains("@texts/body.md", warning, StringComparison.Ordinal);
        Assert.Contains("/steps/3", warning, StringComparison.Ordinal);
        Assert.Equal(["The text file '@texts/body.md' named by /steps/3 can't be read, so its links weren't counted."], Warnings(second));
    }

    [Fact]
    public async Task A_plan_exported_with_an_uncovered_unreadable_text_file_applies_once_the_file_is_back()
    {
        await using var source = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        await using var target = await SampleHost.StartAsync<Aronia.TestModel.TestModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        Directory.CreateDirectory(Path.Combine(folder, "texts"));
        var body = Path.Combine(folder, "texts", "body.md");
        await File.WriteAllTextAsync(body, "Hello.\n", Ct);
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            DocsPage("front") + KariCreate
            + DocsArticle("one", "en", """{ $asset: "@files/dot.png", alt: Dot }""")
            + string.Format(System.Globalization.CultureInfo.InvariantCulture, BodyArticle, "{ $markdown: \"@texts/body.md\" }")));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, Id("one"), new JsonObject { ["heading"] = "Changed" });
        await ConfirmedAsync(cli, "publish", Id("one"));
        File.Delete(body);

        (await cli.RunAsync("export", Id("one"), "--into", plan)).Ok();
        await File.WriteAllTextAsync(body, "Hello.\n", Ct);

        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal(FieldsText(await GetAsync(cli, Id("one"))), FieldsText(await GetAsync(to, Id("one"))));
        Assert.Equal(FieldsText(await GetAsync(cli, Id("two"))), FieldsText(await GetAsync(to, Id("two"))));
    }

    [Theory]
    [InlineData("value")]
    [InlineData("set-step")]
    public async Task A_partial_export_reads_a_markdown_link_in_an_untyped_assets_field_that_is_json_on_image(string shape)
    {
        await using var source = await SampleHost.StartAsync<RichTextFieldsModel>();
        await using var target = await SampleHost.StartAsync<RichTextFieldsModel>();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var dot = Convert.FromBase64String(Png);
        var (sha, asset) = (Sha(dot), AssetId(dot));
        var link = $"[it](aronia:$asset:{sha})";
        await WriteAsync(folder, "files/a.txt", "A text file.");
        var fileAsset = AssetId(await File.ReadAllBytesAsync(Path.Combine(folder, "files", "a.txt"), Ct));
        var two = shape == "value"
            ? $"  - create: article\n    key: two\n    site: docs\n    parent: {{ $key: front }}\n    fields: {{ slug: two, heading: Two, publishedOn: 2026-01-03, author: {{ $key: kari }}, docFile: {{ $asset: \"@files/a.txt\", data: {MarkdownValue(link)} }} }}\n"
            : "  - create: article\n    key: two\n    site: docs\n    parent: { $key: front }\n    fields: { slug: two, heading: Two, publishedOn: 2026-01-03, author: { $key: kari }, docFile: { $asset: \"@files/a.txt\" } }\n"
                + $"  - set: {fileAsset}\n    fields: {{ data: {MarkdownValue(link)} }}\n";
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            DocsPage("front") + KariCreate
            + DocsArticle("one", "en", """{ $asset: "@files/dot.png", alt: Dot }""")
            + two));
        await ApplyAndPublishAsync(cli, plan);
        await UpdateAsync(cli, Id("one"), new JsonObject { ["hero"] = null });
        await ConfirmedAsync(cli, "publish", Id("one"));
        var expectedTwo = FieldsText(await GetAsync(cli, Id("two")));
        var expectedFile = FieldsText(await GetAsync(cli, fileAsset));

        var export = (await cli.RunAsync("export", Id("one"), "--into", plan)).Ok();

        Assert.Empty(Warnings(export));
        Assert.Contains((await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>(), s => (string?)s["create"] == "image" && (string?)s["id"] == asset);
        await NothingChangesAsync(cli, plan);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal(expectedTwo, FieldsText(await GetAsync(to, Id("two"))));
        Assert.Equal(expectedFile, FieldsText(await GetAsync(to, fileAsset)));
        Assert.Equal(FieldsText(await GetAsync(cli, asset)), FieldsText(await GetAsync(to, asset)));
    }
}
