using System.Net;
using System.Text;
using System.Text.Json.Nodes;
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
    public async Task Moved_set_steps_take_the_visibility_of_a_later_create_step()
    {
        await using var source = await SampleHost.StartAsync();
        await using var target = await SampleHost.StartAsync();
        var (cli, folder) = await SessionAsync(source);
        using var session = cli;
        var plan = await WriteAsync(folder, "plan.yaml", Plan(
            "  - create: author\n    key: kari\n    visibility: [members]\n    fields: { name: Kari }\n"));
        await ApplyAndPublishAsync(cli, plan);
        await File.WriteAllTextAsync(plan, Plan(
            "  - set: { $key: kari }\n    visibility: [staff]\n"
            + "  - set: { $key: kari }\n    visibility: [signedIn]\n"
            + "  - create: author\n    key: kari\n    visibility: [members]\n    fields: { name: Kari }\n"), Ct);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.All(steps, s => Assert.Equal("[\"members\"]", s["visibility"]!.ToJsonString()));
        await NothingChangesAsync(cli, plan);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal("[\"members\"]", (await GetAsync(to, Id("kari")))["sys"]!["visibility"]!.ToJsonString());
    }

    [Fact]
    public async Task Moved_set_steps_take_the_field_of_a_later_create_step()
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

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.All(steps.Where(s => s["fields"] is not null), s => Assert.Equal("Site", (string?)s["fields"]!["bio"]));
        await NothingChangesAsync(cli, plan);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal("Site", (string?)(await GetAsync(to, Id("kari")))["fields"]!["bio"]);
    }

    [Fact]
    public async Task Moved_set_steps_take_the_visibility_of_a_later_image_create_step()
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
            $"  - set: {asset}\n    visibility: [staff]\n"
            + $"  - set: {asset}\n    visibility: [signedIn]\n"
            + string.Format(System.Globalization.CultureInfo.InvariantCulture, Image, asset)
            + Article("art", """{ $asset: "@files/dot.png" }""")), Ct);

        (await cli.RunAsync("export", "--into", plan)).Ok();

        var steps = (await ReadPlanAsync(plan))["steps"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.All(steps.Where(s => s["visibility"] is not null), s => Assert.Equal("[\"members\"]", s["visibility"]!.ToJsonString()));
        await NothingChangesAsync(cli, plan);
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.Equal("[\"members\"]", (await GetAsync(to, asset))["sys"]!["visibility"]!.ToJsonString());
    }

    [Fact]
    public async Task Moved_set_steps_take_the_field_of_a_later_image_maker()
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
        var sets = steps.Where(s => s["set"] is not null).ToList();
        Assert.Equal(2, sets.Count);
        Assert.All(sets, s => Assert.Equal("Site", (string?)s["fields"]!["alt"]));
        Assert.Equal("Site", (string?)steps.Single(s => (string?)s["create"] == "article")["fields"]!["hero"]!["alt"]);
        await NothingChangesAsync(cli, plan);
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

        Assert.Contains($"The asset {asset} has a 'nb' translation with no text, which a plan only creates with a value, so the plan leaves it out.",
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
        Assert.Contains($"The asset {asset} has a 'nb' translation with no text, which a plan only creates with a value, so the plan leaves it out.", warnings);
        var sourceLocales = (await GetAsync(cli, asset))["sys"]!["locales"]!.ToJsonString();
        var (to, toFolder) = await SessionAsync(target);
        using var toSession = to;
        await CopyPlanAsync(folder, "plan.yaml", toFolder);
        await ApplyAndPublishAsync(to, Path.Combine(toFolder, "plan.yaml"));
        Assert.NotEqual(sourceLocales, (await GetAsync(to, asset))["sys"]!["locales"]!.ToJsonString());
    }
}
