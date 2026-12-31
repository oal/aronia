using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Identity;
using Aronia.Testing;
using Aronia.TestStorage;
using System.Text.Json.Nodes;

namespace Aronia.Cli.IntegrationTests;

/// <summary>The CLI's verbs against a host (docs/spec/08-agents.md#cli): sign-in, reads and writes, confirmations, op and ops.</summary>
public sealed class CliCommandTests
{
    [Fact]
    public async Task Commands_name_a_page_by_its_path()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var home = (string)(await cli.RunAsync("create", "landingPage", "slug=home", "heading=Home", "--site", "main", "--shared")).Ok().Data!["entry"]!["id"]!;
        var dry = await cli.RunAsync("publish", home);
        (await cli.RunAsync("publish", home, "--confirm", (string)dry.Problem["details"]!["confirmToken"]!)).Ok();
        var about = (string)(await cli.RunAsync("create", "landingPage", "slug=about", "heading=About", "--parent", "/", "--site", "main", "--shared")).Ok().Data!["entry"]!["id"]!;
        Assert.NotNull(about);
        Assert.Equal(home, (string?)(await cli.RunAsync("get", "/")).Ok().Data!["id"]);
        var missing = await cli.RunAsync("get", "/nowhere");
        Assert.Equal("route", (string?)missing.Problem["reason"]);
    }

    [Fact]
    public async Task Create_fills_in_the_type_starting_content()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var author = (string)(await cli.RunAsync("create", "author", "name=Kari", "--shared")).Ok().Data!["entry"]!["id"]!;
        var created = (await cli.RunAsync("create", "article", "slug=guide", "heading=Guide", "publishedOn=2027-03-01", $"author={author}", "--site", "main", "--shared")).Ok();
        var fields = created.Data!["entry"]!["fields"]!;
        Assert.Equal("Overview", (string?)fields["body"]!["content"]![0]!["content"]![0]!["text"]);
        Assert.Equal("Details", (string?)fields["body"]!["content"]![1]!["content"]![0]!["text"]);
        Assert.Null(fields["summary"]);
        Assert.Empty(fields["sections"]!.AsArray());
    }

    [Fact]
    public async Task Publish_says_when_only_the_entries_with_it_had_something_to_publish()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var home = (string)(await cli.RunAsync("create", "landingPage", "slug=home", "heading=Home", "--site", "main", "--shared")).Ok().Data!["entry"]!["id"]!;
        (await cli.RunAsync("publish", home, "--confirm", await ConfirmTokenAsync(cli, "publish", home))).Ok();
        var about = (string)(await cli.RunAsync("create", "landingPage", "slug=about", "heading=About", "--parent", "/", "--site", "main", "--shared")).Ok().Data!["entry"]!["id"]!;
        var text = (await cli.RunAsync("publish", home, "--with", about, "--text", "--confirm", await ConfirmTokenAsync(cli, "publish", home, "--with", about))).Ok().Out;
        Assert.Contains("the shared draft  (nothing to publish)", text, StringComparison.Ordinal);
        Assert.DoesNotContain("(unchanged)", text, StringComparison.Ordinal);
        Assert.Contains($"with {about}  landingPage", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_slug_with_an_underscore_and_repeated_hyphens_is_created_and_published()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var home = (string)(await cli.RunAsync("create", "landingPage", "slug=home", "heading=Home", "--site", "main", "--shared")).Ok().Data!["entry"]!["id"]!;
        (await cli.RunAsync("publish", home, "--confirm", await ConfirmTokenAsync(cli, "publish", home))).Ok();
        var id = (string)(await cli.RunAsync("create", "landingPage", "slug=reports_2023--q4", "heading=Reports", "--parent", "/", "--site", "main", "--shared")).Ok().Data!["entry"]!["id"]!;
        (await cli.RunAsync("publish", id, "--confirm", await ConfirmTokenAsync(cli, "publish", id))).Ok();
        Assert.Equal(id, (string?)(await cli.RunAsync("get", "/reports_2023--q4")).Ok().Data!["id"]);
    }

    [Fact]
    public async Task Login_stores_a_token_readable_by_the_user_only_and_logout_revokes_it()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        var login = (await cli.RunAsync("login")).Ok();
        Assert.Equal("local", (string?)login.Envelope["meta"]!["environment"]!["name"]);
        Assert.Equal("development", (string?)login.Envelope["meta"]!["environment"]!["kind"]);
        var credentials = Path.Combine(cli.ConfigDirectory, "credentials.json");
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(credentials));
        }
        var whoami = (await cli.RunAsync("whoami")).Ok();
        Assert.Equal("aronia-cli", (string?)whoami.Data!["actor"]!["client"]);
        Assert.False((bool)whoami.Data["actor"]!["agent"]!);
        Assert.Contains("(aronia-cli)", (string?)whoami.Envelope["meta"]!["actor"]);
        var token = (string)JsonNode.Parse(File.ReadAllText(credentials))!["hosts"]!.AsObject().First().Value!["user"]!["token"]!;

        var logout = (await cli.RunAsync("logout")).Ok();
        Assert.True((bool)logout.Data!["removed"]![0]!["revoked"]!);
        Assert.False(File.Exists(credentials) && File.ReadAllText(credentials).Contains(token, StringComparison.Ordinal));
        // The revoked token no longer signs in.
        using var client = host.CreateAuthoringClient(token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("meta", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task Redirects_are_listed_and_an_address_is_followed_to_its_end()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        (await cli.RunAsync("seed")).Ok();

        var list = (await cli.RunAsync("redirects", "ls", "--site", "main", "--q", "blog")).Ok().Data!["items"]!.AsArray();
        Assert.Contains(list, i => (string?)i!["from"] == "/blog/*" && (int)i["status"]! == 308 && (string?)i["origin"] == "manual");
        Assert.DoesNotContain(list, i => (string?)i!["from"] == "/about-us");
        var first = (await cli.RunAsync("redirects", "ls", "--site", "main", "--limit", "1")).Ok();
        Assert.NotNull(first.Envelope["meta"]!["next"]);
        Assert.Equal("badInput", (string?)(await cli.RunAsync("redirects", "ls")).Problem["reason"]);

        var check = (await cli.RunAsync("redirects", "check", "/about-us", "--site", "main")).Ok().Data!;
        Assert.Equal(("page", 2), ((string?)check["outcome"], check["steps"]!.AsArray().Count));
        Assert.Equal("nothing", (string?)(await cli.RunAsync("redirects", "check", "/nowhere", "--site", "main")).Ok().Data!["outcome"]);

        // For a person: from → to, and the way there line by line.
        var text = (await cli.RunAsync("redirects", "check", "/about-us", "--site", "main", "--text")).Out;
        Assert.Contains("/about-us  301 (manual, ", text, StringComparison.Ordinal);
        Assert.EndsWith("Ends at a page.", text.TrimEnd(), StringComparison.Ordinal);
        Assert.Contains("/about-us → ", (await cli.RunAsync("redirects", "ls", "--site", "main", "--text")).Out, StringComparison.Ordinal);

        // Another letter case says so, and which address it found.
        var caseCheck = (await cli.RunAsync("redirects", "check", "/ABOUT-US", "--site", "main")).Ok().Data!;
        Assert.Equal(("page", "letterCase", "/about-us", "/about"), ((string?)caseCheck["outcome"], (string?)caseCheck["steps"]![0]!["redirect"]!["origin"],
            (string?)caseCheck["steps"]![0]!["redirect"]!["from"], (string?)caseCheck["steps"]![0]!["redirect"]!["location"]));
        var caseText = (await cli.RunAsync("redirects", "check", "/ABOUT-US", "--site", "main", "--text")).Out;
        Assert.Contains("/ABOUT-US  301 (letterCase, from /about-us, ", caseText, StringComparison.Ordinal);
        Assert.EndsWith("Ends at a page.", caseText.TrimEnd(), StringComparison.Ordinal);

        // A 410 (gone) has no target: listed without one, and followed to a gone answer.
        var goneId = (string)(await cli.RunAsync("create", "redirect", "from=/gone-forever", "status=410", "--site", "main", "--shared")).Ok().Data!["entry"]!["id"]!;
        (await cli.RunAsync("publish", goneId, "--confirm", await ConfirmTokenAsync(cli, "publish", goneId))).Ok();
        var goneList = (await cli.RunAsync("redirects", "ls", "--site", "main", "--q", "/gone-forever", "--text")).Ok();
        Assert.Contains($"/gone-forever → gone (410), no target  410  published  {goneId}", goneList.Out, StringComparison.Ordinal);
        var goneCheck = (await cli.RunAsync("redirects", "check", "/gone-forever", "--site", "main")).Ok();
        Assert.Equal("gone", (string?)goneCheck.Data!["outcome"]);
        Assert.Null(goneCheck.Data!["steps"]![0]!["redirect"]!["location"]);
        var goneText = (await cli.RunAsync("redirects", "check", "/gone-forever", "--site", "main", "--text")).Out;
        Assert.Contains($"/gone-forever  410 (manual, {goneId})", goneText, StringComparison.Ordinal);
        Assert.EndsWith("Gone for good: it answers 410 Gone, and nothing is served there.", goneText.TrimEnd(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Verbs_read_and_write_through_operations_and_an_agents_publish_needs_a_confirmation()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        (await cli.RunAsync("seed")).Ok();

        var found = (await cli.RunAsync("find", "article", "--q", "layering")).Ok();
        var article = (string)found.Data!["items"]![0]!["id"]!;
        Assert.Equal("Layering for autumn hikes", (string?)found.Data["items"]![0]!["title"]);
        Assert.Null(found.Data["items"]![0]!["fields"]);
        var withFields = (await cli.RunAsync("find", "article", "--q", "layering", "--select", "heading,summary")).Ok();
        Assert.Equal(["heading", "summary"], withFields.Data!["items"]![0]!["fields"]!.AsObject().Select(p => p.Key));
        Assert.Equal("Layering for autumn hikes", (string?)withFields.Data["items"]![0]!["fields"]!["heading"]);
        var read = (await cli.RunAsync("get", article)).Ok();
        Assert.Equal("guide", (string?)read.Data!["fields"]!["kind"]);
        Assert.Equal("Three layers, three jobs", (string?)(await cli.RunAsync("get", article, "--path", "body")).Data!["content"]![1]!["content"]![0]!["text"]);
        var selected = (await cli.RunAsync("get", article, "--select", "heading,summary")).Ok().Data!["fields"]!.AsObject();
        Assert.Equal(["heading", "summary"], selected.Select(p => p.Key));
        (await cli.RunAsync("types")).Ok().Data!["types"]!.AsArray().Let(types => Assert.Contains(types, t => (string?)t!["key"] == "article"));

        // A person's write goes to the shared draft; Markdown goes into rich text; field names are checked.
        var set = (await cli.RunAsync("set", article, "summary=Changed from the CLI", "body=# Hello\n\nFrom *Markdown*.")).Ok();
        Assert.Equal("shared", (string?)set.Data!["target"]!["kind"]);
        Assert.Equal("heading", (string?)set.Data["entry"]!["fields"]!["body"]!["content"]![0]!["type"]);
        var typo = await cli.RunAsync("set", article, "sumary=x");
        Assert.Equal("unknownField", (string?)typo.Problem["reason"]);
        Assert.Equal("summary", (string?)typo.Problem["details"]!["suggestions"]![0]);
        (await cli.RunAsync("publish", article, "--confirm", await ConfirmTokenAsync(cli, "publish", article))).Ok();

        // An agent's write goes to its per-client changeset; publishing it needs a confirmation it can't skip.
        cli.Agent = true;
        var agentSet = (await cli.RunAsync("set", article, "heading=Hello from an agent")).Ok();
        Assert.Equal("changeset", (string?)agentSet.Data!["target"]!["kind"]);
        var changeset = (string)agentSet.Envelope["meta"]!["changeset"]!;
        // Without a changeset named, the changeset commands act on the agent's own (cs list is cs ls).
        Assert.Equal(changeset, (string?)(await cli.RunAsync("cs", "show")).Ok().Data!["id"]);
        Assert.Contains((await cli.RunAsync("cs", "list")).Ok().Data!["items"]!.AsArray(), c => (string?)c!["id"] == changeset);
        // The fix starts the way the CLI was started: here as a local .NET tool (ARONIA_COMMAND stands in for the dotnet host).
        cli.Variables["ARONIA_COMMAND"] = "dotnet aronia";
        Assert.StartsWith($"dotnet aronia cs publish {changeset} --confirm ", (string?)(await cli.RunAsync("cs", "publish", changeset)).Problem["fix"]!["command"]);
        cli.Variables.Remove("ARONIA_COMMAND");
        var unconfirmed = await cli.RunAsync("cs", "publish", changeset);
        Assert.Equal(6, unconfirmed.Exit);
        Assert.Equal("confirmTokenRequired", (string?)unconfirmed.Problem["reason"]);
        Assert.NotNull(unconfirmed.Problem["details"]!["dryRun"]);
        var fix = (string)unconfirmed.Problem["fix"]!["command"]!;
        Assert.StartsWith($"aronia cs publish {changeset} --confirm ", fix);
        var resolved = await host.Query.GetAsync("sites/main/resolve?path=/journal/2026/layering-for-autumn-hikes", TestContext.Current.CancellationToken);
        Assert.Contains("Layering for autumn hikes", await resolved.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        (await cli.RunAsync([.. fix.Split(' ').Skip(1)])).Ok();
        var published = JsonNode.Parse(await host.Query.GetStringAsync("sites/main/resolve?path=/journal/2026/layering-for-autumn-hikes", TestContext.Current.CancellationToken))!;
        Assert.Equal("Hello from an agent", (string?)published["entry"]!["fields"]!["heading"]);
        Assert.Equal("Changed from the CLI", (string?)published["entry"]!["fields"]!["summary"]);
    }

    [Fact]
    public async Task Html_rich_text_comes_from_a_file_or_the_flag()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var file = Path.Combine(cli.Home, "page.html");
        File.WriteAllText(file, "<p>Hello <strong>HTML</strong> and <a href=\"javascript:alert(1)\">bad</a>.</p>");
        var created = (await cli.RunAsync("create", "landingPage", "slug=from-file", "heading=From file", $"body=@{file}", "--site", "main", "--shared")).Ok();
        var body = created.Data!["entry"]!["fields"]!["body"]!;
        Assert.Equal("Hello ", (string?)body["content"]![0]!["content"]![0]!["text"]);
        Assert.Equal("bold", (string?)body["content"]![0]!["content"]![1]!["marks"]![0]!["type"]);
        Assert.Contains(created.Data["warnings"]!.AsArray(), w => (string?)w!["code"] == "htmlUnsupported");

        var flagged = (await cli.RunAsync("create", "landingPage", "slug=from-flag", "heading=From flag", "body=<p>Flag <em>too</em>.</p>", "--html", "--site", "main", "--shared")).Ok();
        var flagBody = flagged.Data!["entry"]!["fields"]!["body"]!;
        Assert.Equal("Flag ", (string?)flagBody["content"]![0]!["content"]![0]!["text"]);
        Assert.Equal("italic", (string?)flagBody["content"]![0]!["content"]![1]!["marks"]![0]!["type"]);
    }

    [Fact]
    public async Task History_checkpoint_and_restore_version_work_through_the_catalog()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var created = (await cli.RunAsync("create", "author", "name=Kari", "--shared")).Ok();
        var author = (string)created.Data!["entry"]!["id"]!;
        (await cli.RunAsync("publish", author, "--confirm", await ConfirmTokenAsync(cli, "publish", author))).Ok();
        (await cli.RunAsync("set", author, "name=Kari Nordmann", "--shared")).Ok();

        var saved = (await cli.RunAsync("checkpoint", author, "--note", "Full name", "--shared")).Ok();
        var checkpoint = (string)saved.Data!["versions"]![0]!["id"]!;
        Assert.Equal("Full name", (string?)saved.Data["versions"]![0]!["note"]);

        // The name is invariant, so its versions are the invariant part's.
        var history = (await cli.RunAsync("history", author, "--locale", "invariant")).Ok();
        Assert.Equal(["checkpoint", "published"], history.Data!["items"]!.AsArray().Select(v => (string?)v!["kind"]));
        var published = (string)history.Data["items"]![1]!["id"]!;
        Assert.Equal("Kari Nordmann", (string?)(await cli.RunAsync("history", author, checkpoint)).Ok().Data!["fields"]!["name"]);
        Assert.Contains("save", (await cli.RunAsync("history", author, "--text")).Out, StringComparison.Ordinal);

        var restored = (await cli.RunAsync("restore-version", author, published, "--shared")).Ok();
        Assert.Equal("Kari", (string?)restored.Data!["entry"]!["fields"]!["name"]);
        Assert.Equal("shared", (string?)restored.Data["target"]!["kind"]);
        var missing = await cli.RunAsync("restore-version", author, Guid.NewGuid().ToString(), "--shared");
        Assert.Equal("version", (string?)missing.Problem["reason"]);
    }

    [Fact]
    public async Task Search_tree_duplicate_and_discard_work_through_the_catalog_and_agent_changesets_are_named_in_english()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        (await cli.RunAsync("seed")).Ok();
        await host.Services.GetRequiredService<Aronia.Search.SearchIndexer>().RunAsync(TestContext.Current.CancellationToken);

        var hits = (await cli.RunAsync("search", "layering", "--type", "article")).Ok();
        var article = (string)hits.Data!["items"]![0]!["entry"]!["id"]!;
        Assert.Contains("Layering", (await cli.RunAsync("search", "layering", "--text")).Out, StringComparison.Ordinal);

        // The tree: the seeded pages; a duplicate is a draft, so only --drafts shows it.
        var tree = (await cli.RunAsync("tree", "main")).Ok().Data!["items"]!.AsArray();
        Assert.NotEmpty(tree);
        var page = (string)tree[^1]!["id"]!;
        var copy = (string)(await cli.RunAsync("duplicate", page, "--shared")).Ok().Data!["entry"]!["id"]!;
        Assert.DoesNotContain((await cli.RunAsync("tree", "main")).Ok().Data!["items"]!.AsArray(), n => (string?)n!["id"] == copy);
        Assert.Contains((await cli.RunAsync("tree", "main", "--drafts")).Ok().Data!["items"]!.AsArray(), n => (string?)n!["id"] == copy);

        // Discard: kept as a checkpoint, so a person needs no token (an agent confirms it: it is destructive).
        (await cli.RunAsync("set", article, "summary=Not wanted", "--shared")).Ok();
        var discarded = (await cli.RunAsync("discard", article, "--shared")).Ok();
        Assert.Equal("discard", (string?)discarded.Data!["parts"]![0]!["checkpoint"]!["reason"]);
        Assert.NotEqual("Not wanted", (string?)(await cli.RunAsync("get", article)).Ok().Data!["fields"]!["summary"]);

        // An agent's changeset has no title: the CLI names it from its client and owner.
        cli.Agent = true;
        var agentSet = await cli.RunAsync("set", article, "heading=From an agent", "--text");
        Assert.Contains("'s changes", agentSet.Out, StringComparison.Ordinal);
        Assert.Contains("'s changes", (await cli.RunAsync("cs", "list", "--text")).Out, StringComparison.Ordinal);
    }

    /// <summary>A confirmable command's token, from the needs_confirmation problem the CLI returns when it isn't asked on a terminal.</summary>
    private static async Task<string> ConfirmTokenAsync(CliSession cli, params string[] command)
    {
        var run = await cli.RunAsync(command);
        Assert.Equal(6, run.Exit);
        return (string)run.Problem["details"]!["confirmToken"]!;
    }

    [Fact]
    public async Task Op_runs_any_operation_and_ops_describes_them()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var ops = (await cli.RunAsync("ops")).Ok();
        Assert.Contains(ops.Data!["items"]!.AsArray(), o => (string?)o!["name"] == "entries.find");
        Assert.Contains(ops.Data["items"]!.AsArray(), o => (string?)o!["name"] == "sample.wordCount");
        Assert.Equal("read", (string?)(await cli.RunAsync("ops", "entries.get")).Ok().Data!["effect"]);

        Assert.Equal(2, (int)(await cli.RunAsync("op", "sample.wordCount", "text=Hello world")).Ok().Data!["words"]!);
        cli.Input = """{ "type": "author", "fields": { "name": "Kari" } }""";
        var created = (await cli.RunAsync("op", "entries.create", "--input", "-")).Ok();
        var author = (string)created.Data!["entry"]!["id"]!;
        Assert.Equal("Kari", (string?)(await cli.RunAsync("op", "entries.get", $"entry={author}")).Ok().Data!["fields"]!["name"]);
        var dry = (await cli.RunAsync("op", "entries.publish", $"entry={author}", "--dry-run")).Ok();
        Assert.True((bool)dry.Envelope["meta"]!["dryRun"]!);
        Assert.NotNull((string?)dry.Envelope["meta"]!["confirmToken"]);

        var unknown = await cli.RunAsync("op", "entries.gett", $"entry={author}");
        Assert.Equal(2, unknown.Exit);
        Assert.Equal("entries.get", (string?)unknown.Problem["details"]!["suggestions"]![0]);
        var badProperty = await cli.RunAsync("op", "entries.get", "entri=x");
        Assert.Equal("unknownProperty", (string?)badProperty.Problem["reason"]);
        // A server problem keeps its code, reason, hint and fix.
        var notFound = await cli.RunAsync("get", Guid.NewGuid().ToString());
        Assert.Equal(2, notFound.Exit);
        Assert.Equal("entry", (string?)notFound.Problem["reason"]);
    }

    [Theory]
    [InlineData("single line")]
    [InlineData("several lines")]
    [InlineData("CRLF")]
    [InlineData("byte order mark")]
    public async Task Op_reads_its_input_from_a_file_named_with_at(string shape)
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var (text, bom) = shape switch
        {
            "single line" => ("""{"type":"author","limit":1}""", false),
            "several lines" => ("{\n  \"type\": \"author\",\n  \"limit\": 1\n}\n", false),
            "CRLF" => ("{\r\n  \"type\": \"author\",\r\n  \"limit\": 1\r\n}\r\n", false),
            "byte order mark" => ("""{"type":"author","limit":1}""", true),
            _ => throw new InvalidOperationException(shape),
        };
        var file = Path.Combine(cli.Home, "input.json");
        File.WriteAllText(file, text, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: bom));
        foreach (var option in new[] { new[] { "--input", "@input.json" }, new[] { "-i", $"@{file}" }, new[] { $"--input=@{file}" } })
        {
            var run = await cli.RunAsync(["op", "entries.find", .. option]);
            run.Ok();
            Assert.Empty(run.Data!["items"]!.AsArray());
        }

        var missing = await cli.RunAsync("op", "entries.find", "--input", $"@{Path.Combine(cli.Home, "missing.json")}");
        Assert.Equal(1, missing.Exit);
        Assert.Equal(("usage", "fileNotFound"), ((string?)missing.Problem["code"], (string?)missing.Problem["reason"]));
    }

    [Fact]
    public async Task Op_uploads_file_saves_the_bytes_with_output_or_streams_them_to_redirected_stdout()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var uploaded = (await cli.RunAsync("upload", Repo.PathOf("samples", "seed", "files", "autumn-fjord.jpg"))).Ok();
        var sha = (string)uploaded.Data!["sha256"]!;
        var looked = (await cli.RunAsync("op", "uploads.get", $"sha256={sha}")).Ok();
        Assert.Equal(sha, (string?)looked.Data!["sha256"]);

        var saved = await cli.RunAsync("op", "uploads.file", $"sha256={sha}", "--output", "hero.jpg", "--json");
        saved.Ok();
        Assert.Equal("hero.jpg", (string?)saved.Data!["path"]);
        Assert.Equal("image/jpeg", (string?)saved.Data!["mediaType"]);
        var bytes = await File.ReadAllBytesAsync(Path.Combine(cli.WorkingDirectory, "hero.jpg"), TestContext.Current.CancellationToken);
        Assert.Equal(sha, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)));
        Assert.Equal(bytes.Length, (long?)saved.Data!["size"]);

        var raw = await cli.RunAsync("op", "uploads.file", $"sha256={sha}");
        raw.Ok();
        Assert.Equal("", raw.Out);
        Assert.Equal(bytes, raw.Raw);

        var missing = await cli.RunAsync("op", "uploads.file", $"sha256={new string('0', 64)}", "--output", "missing.jpg");
        Assert.Equal(2, missing.Exit);
        Assert.Equal("blob", (string?)missing.Problem["reason"]);
        Assert.False(File.Exists(Path.Combine(cli.WorkingDirectory, "missing.jpg")));
    }

    [Theory]
    [InlineData("never published")]
    [InlineData("published")]
    [InlineData("drafted in the changeset")]
    public async Task An_agents_stale_base_revision_is_refused_with_a_read_that_works(string state)
    {
        await using var host = await SampleHost.StartAsync();
        using var person = new CliSession(host);
        await person.LoginAsync();
        using var agent = new CliSession(host, agent: true);
        await agent.LoginAsync(agent: true);
        var author = (string)(await person.RunAsync("create", "author", "name=Kari")).Ok().Data!["entry"]!["id"]!;
        if (state != "never published")
        {
            var token = (string)(await person.RunAsync("op", "entries.publish", $"entry={author}", "--dry-run")).Ok().Envelope["meta"]!["confirmToken"]!;
            (await person.RunAsync("op", "entries.publish", $"entry={author}", "--confirm", token)).Ok();
        }
        var other = (string)(await person.RunAsync("create", "author", "name=Per")).Ok().Data!["entry"]!["id"]!;
        (await agent.RunAsync("set", state == "drafted in the changeset" ? author : other, "name=Drafted")).Ok();
        (await person.RunAsync("set", author, "name=Shared")).Ok();

        Task<CliRun> UpdateAsync(JsonNode revision) => agent.RunAsync("op", "entries.update", $"entry={author}", """set={"name":"Proposed"}""", $"baseRevision={revision}");
        // The shared draft's revision, though the write goes to the agent's changeset.
        var problem = (await UpdateAsync((await agent.RunAsync("get", author, "--shared")).Ok().Data!["sys"]!["revision"]!)).Problem;
        Assert.Equal("revisionMismatch", (string?)problem["reason"]);
        // The fix as aronia op runs it.
        var fix = problem["fix"]!;
        var read = (await agent.RunAsync("op", (string)fix["operation"]!, "--input", fix["input"]!.ToJsonString())).Ok();
        var written = (await UpdateAsync(read.Data!["sys"]!["revision"]!)).Ok();
        Assert.Equal((string?)fix["input"]!["changeset"], (string?)written.Envelope["meta"]!["changeset"]);
    }

    [Fact]
    public async Task Changesets_take_writes_as_the_current_target_and_preview_them()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var author = (string)(await cli.RunAsync("create", "author", "name=Ola")).Ok().Data!["entry"]!["id"]!;
        (await cli.RunAsync("publish", author, "--confirm", await ConfirmTokenAsync(cli, "publish", author))).Ok();
        var cs = (string)(await cli.RunAsync("cs", "new", "Spring", "--use")).Ok().Data!["id"]!;
        var write = (await cli.RunAsync("set", author, "name=Ola Nordmann")).Ok();
        Assert.Equal(cs, (string?)write.Data!["target"]!["changeset"]!["id"]);
        Assert.Equal(cs, (string?)write.Envelope["meta"]!["changeset"]);
        var list = (await cli.RunAsync("cs", "ls")).Ok();
        Assert.Contains(list.Data!["items"]!.AsArray(), c => (string?)c!["id"] == cs);
        Assert.NotEmpty((await cli.RunAsync("cs", "diff")).Ok().Data!.ToJsonString());
        // The diff comes a page at a time; --all follows the cursors into one result.
        (await cli.RunAsync("create", "author", "name=Kari")).Ok();
        var first = (await cli.RunAsync("cs", "diff", "--limit", "1")).Ok();
        Assert.Single(first.Data!["entries"]!.AsArray());
        Assert.Equal(2, (int)first.Data["total"]!);
        Assert.NotNull((string?)first.Envelope["meta"]!["next"]);
        var all = (await cli.RunAsync("cs", "diff", "--limit", "1", "--all")).Ok();
        Assert.Equal(2, all.Data!["entries"]!.AsArray().Select(e => (string?)e!["entry"]).Distinct().Count());
        Assert.Null(all.Data["next"]);
        Assert.Null(all.Envelope["meta"]!["next"]);
        var preview = (await cli.RunAsync("cs", "preview", "--site", "main")).Ok();
        Assert.StartsWith("arp_", (string?)preview.Data!["token"]);
        // The sample site has no origin or preview address on this host: a token only.
        Assert.Null(preview.Data["url"]);
        Assert.Equal(cs, (string?)preview.Data["changesets"]![0]);
        Assert.Empty(preview.Envelope["meta"]!["warnings"]!.AsArray());
        // aronia.json's preview.url was removed: still there, it is ignored with a warning naming where previews come from now.
        var file = Path.Combine(cli.Home, "aronia.json");
        var config = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        config["preview"] = new JsonObject { ["url"] = "https://www.example.com/preview?token={token}" };
        File.WriteAllText(file, config.ToJsonString());
        var warned = (await cli.RunAsync("cs", "preview", "--site", "main")).Ok();
        Assert.Null(warned.Data!["url"]);
        var warning = (string?)Assert.Single(warned.Envelope["meta"]!["warnings"]!.AsArray());
        Assert.Contains("has \"preview\", which was removed and is ignored: the host gives preview links now", warning, StringComparison.Ordinal);
        Assert.Contains("Aronia:Sites:{site}:PreviewUrl", warning, StringComparison.Ordinal);
        (await cli.RunAsync("cs", "use", "shared")).Ok();
        Assert.Equal("shared", (string?)(await cli.RunAsync("set", author, "name=Ola N.")).Ok().Data!["target"]!["kind"]);
    }

    [Fact]
    public async Task Cs_diff_as_text_shows_each_changed_field_and_cs_ls_lists_the_changesets_under_way()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host, Repo.PathOf("samples"));
        await cli.LoginAsync();
        (await cli.RunAsync("seed")).Ok();
        string First(CliRun found) => (string)found.Ok().Data!["items"]![0]!["id"]!;
        var article = First(await cli.RunAsync("find", "article", "--q", "layering"));
        var tor = First(await cli.RunAsync("find", "author", "--q", "tor"));
        var about = First(await cli.RunAsync("find", "landingPage", "--q", "about"));
        var journal = First(await cli.RunAsync("find", "newsPage"));
        var tag = First(await cli.RunAsync("find", "tag", "--q", "field"));
        var seed = First(await cli.RunAsync("cs", "ls", "--state", "published"));

        var cs = (string)(await cli.RunAsync("cs", "new", "Spring", "--use")).Ok().Data!["id"]!;
        (await cli.RunAsync("set", article, "heading=Layering, revised", $"author={tor}", "body=New text.")).Ok();
        (await cli.RunAsync("set", article, "heading=Lag på lag, revidert", "--locale", "nb")).Ok();
        var per = (string)(await cli.RunAsync("create", "author", "name=Per")).Ok().Data!["entry"]!["id"]!;
        (await cli.RunAsync("move", about, "--parent", journal)).Ok();
        (await cli.RunAsync("delete", tag)).Ok();

        var text = (await cli.RunAsync("cs", "diff", "--text")).Ok().Out;
        Assert.Contains($"changeset {cs}  [open]  4 entries", text, StringComparison.Ordinal);
        Assert.Contains($"author \"Per\"  {per}  created\n  name: \"Per\"\n", text, StringComparison.Ordinal);
        Assert.Contains("  moved: parent Halvard Outdoor → Journal\n", text, StringComparison.Ordinal);
        // References by title, fields per locale, rich text summarised.
        Assert.Contains("  author: Ingrid Haugland → Tor Eide\n", text, StringComparison.Ordinal);
        Assert.Contains("  [en] heading: \"Layering for autumn hikes\" → \"Layering, revised\"\n", text, StringComparison.Ordinal);
        Assert.Contains("  [en] body: rich text changed (", text, StringComparison.Ordinal);
        Assert.Contains("  [nb] heading: \"Lag på lag for høstturer\" → \"Lag på lag, revidert\"\n", text, StringComparison.Ordinal);
        Assert.Contains($"tag \"Field tests\"  {tag}  deleted", text, StringComparison.Ordinal);
        // JSON is the API's result, unchanged.
        var json = (await cli.RunAsync("cs", "diff")).Ok().Data!;
        var heading = json["entries"]!.AsArray().Single(e => (string?)e!["entry"] == article)!["parts"]!.AsArray()
            .Single(p => (string?)p!["locale"] == "en")!["changes"]!.AsArray().Single(c => (string?)c!["path"] == "heading")!;
        Assert.Equal("Layering for autumn hikes", (string?)heading["before"]);
        Assert.Equal("Layering, revised", (string?)heading["after"]);

        // cs ls: the changesets under way; the published seed only with --all (or --state).
        var listed = (await cli.RunAsync("cs", "ls")).Ok().Data!["items"]!.AsArray().Select(c => (string?)c!["id"]).ToList();
        Assert.Equal([cs], listed);
        Assert.Contains(seed, (await cli.RunAsync("cs", "ls", "--all")).Ok().Data!["items"]!.AsArray().Select(c => (string?)c!["id"]));
        // Abandoning can't be undone, so it is confirmed first: the CLI runs the dry run and hands back its token.
        var unconfirmed = (await cli.RunAsync("cs", "abandon", cs)).Problem;
        Assert.Equal("confirmTokenRequired", (string?)unconfirmed["reason"]);
        Assert.Contains(cs, (await cli.RunAsync("cs", "ls")).Ok().Data!["items"]!.AsArray().Select(c => (string?)c!["id"]));
        (await cli.RunAsync("cs", "abandon", cs, "--confirm", (string)unconfirmed["details"]!["confirmToken"]!)).Ok();
        Assert.Equal("(no changesets under way; --all lists published and abandoned ones too)", (await cli.RunAsync("cs", "ls", "--text")).Ok().Out.Trim());
        Assert.Contains("abandoned", (await cli.RunAsync("cs", "ls", "--all", "--text")).Ok().Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cs_publish_clears_the_write_target_when_it_published_it_and_says_so()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var author = (string)(await cli.RunAsync("create", "author", "name=Ola")).Ok().Data!["entry"]!["id"]!;
        var other = (string)(await cli.RunAsync("cs", "new", "Other")).Ok().Data!["id"]!;
        (await cli.RunAsync("create", "author", "name=Per", "--changeset", other)).Ok();
        var target = (string)(await cli.RunAsync("cs", "new", "Spring", "--use")).Ok().Data!["id"]!;
        (await cli.RunAsync("set", author, "name=Ola Nordmann")).Ok();

        // Another changeset published, a dry run and an unconfirmed publish leave the target.
        (await cli.RunAsync("cs", "publish", other, "--confirm", await ConfirmTokenAsync(cli, "cs", "publish", other))).Ok();
        (await cli.RunAsync("cs", "publish", "--dry-run")).Ok();
        Assert.Equal("confirmTokenRequired", (string?)(await cli.RunAsync("cs", "publish")).Problem["reason"]);
        Assert.Equal(target, (string?)(await cli.RunAsync("set", author, "name=Ola N.")).Ok().Data!["target"]!["changeset"]!["id"]);

        var published = (await cli.RunAsync("cs", "publish", "--confirm", await ConfirmTokenAsync(cli, "cs", "publish"))).Ok();

        Assert.Contains("write target", Assert.Single(published.Envelope["meta"]!["warnings"]!.AsArray())!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("shared", (string?)(await cli.RunAsync("set", author, "name=Ola")).Ok().Data!["target"]!["kind"]);

        // As text it is a line under the result.
        var again = (string)(await cli.RunAsync("cs", "new", "Summer", "--use")).Ok().Data!["id"]!;
        (await cli.RunAsync("set", author, "name=Ola S.")).Ok();
        var text = (await cli.RunAsync("cs", "publish", "--confirm", await ConfirmTokenAsync(cli, "cs", "publish"), "--text")).Ok().Out;
        Assert.Contains($"{again} was the write target, so it is cleared: writes go to the shared draft.", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("publish")]
    [InlineData("abandon")]
    public async Task A_write_to_a_target_someone_else_finished_says_how_to_leave_it(string finish)
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        using var someone = new CliSession(host);
        await someone.LoginAsync();
        var author = (string)(await cli.RunAsync("create", "author", "name=Ola")).Ok().Data!["entry"]!["id"]!;
        var target = (string)(await cli.RunAsync("cs", "new", "Spring", "--use")).Ok().Data!["id"]!;
        (await cli.RunAsync("set", author, "name=Ola Nordmann")).Ok();
        (await someone.RunAsync("cs", finish, target, "--confirm", await ConfirmTokenAsync(someone, "cs", finish, target))).Ok();

        // Looking at it changes nothing: the writes after it are still refused, not made in the shared draft.
        Assert.Empty((await cli.RunAsync("cs", "show")).Ok().Envelope["meta"]?["warnings"]?.AsArray() ?? []);
        Assert.Equal("noChangeset", (string?)(await cli.RunAsync("cs", "use", "")).Problem["reason"]);
        string[][] writes = [["set", author, "name=Kari"], ["create", "author", "name=Per"], ["cs", "add", author], ["cs", "publish"]];
        JsonObject? fix = null;
        foreach (var write in writes)
        {
            var problem = (await cli.RunAsync(write)).Problem;
            Assert.Equal("changesetNotOpen", (string?)problem["reason"]);
            Assert.Contains("write target", (string?)problem["hint"], StringComparison.Ordinal);
            fix = (JsonObject)problem["fix"]!;
            Assert.Equal("aronia cs use none --env local", (string?)fix["command"]);
        }

        // A changeset that isn't the target keeps the host's own advice, whatever the target is.
        var named = (await cli.RunAsync("set", author, "name=Kari", "--changeset", target)).Problem;
        Assert.Equal("changesetNotOpen", (string?)named["reason"]);
        (await cli.RunAsync("cs", "use", "shared")).Ok();
        Assert.Null((await cli.RunAsync("set", author, "name=Kari", "--changeset", target)).Problem["fix"]);
        (await cli.RunAsync("cs", "use", target)).Ok();

        (await cli.RunAsync([.. ((string)fix!["command"]!).Split(' ').Skip(1)])).Ok();
        Assert.Equal("shared", (string?)(await cli.RunAsync("set", author, "name=Kari")).Ok().Data!["target"]!["kind"]);
    }

    [Fact]
    public async Task A_scheduled_target_is_kept_and_keeps_the_hosts_advice()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var author = (string)(await cli.RunAsync("create", "author", "name=Ola")).Ok().Data!["entry"]!["id"]!;
        var target = (string)(await cli.RunAsync("cs", "new", "Spring", "--use")).Ok().Data!["id"]!;
        (await cli.RunAsync("set", author, "name=Ola Nordmann")).Ok();
        var at = host.Clock.GetUtcNow().AddDays(1).ToString("O");
        (await cli.RunAsync("cs", "schedule", "--at", at, "--confirm", await ConfirmTokenAsync(cli, "cs", "schedule", "--at", at))).Ok();

        var problem = (await cli.RunAsync("set", author, "name=Kari")).Problem;

        Assert.Equal("changesetNotOpen", (string?)problem["reason"]);
        Assert.Contains("Unschedule", (string?)problem["hint"], StringComparison.Ordinal);
        Assert.Null(problem["fix"]);
    }

    [Fact]
    public async Task After_an_agent_publishes_its_next_write_goes_to_a_changeset_of_its_own()
    {
        await using var host = await SampleHost.StartAsync();
        using var agent = new CliSession(host, agent: true);
        await agent.LoginAsync(agent: true);
        var created = (await agent.RunAsync("create", "author", "name=Ola")).Ok();
        var author = (string)created.Data!["entry"]!["id"]!;
        var own = (string)created.Envelope["meta"]!["changeset"]!;

        // Its own changeset, with no write target.
        (await agent.RunAsync("cs", "publish", "--confirm", await ConfirmTokenAsync(agent, "cs", "publish"))).Ok();
        var next = (string)(await agent.RunAsync("set", author, "name=Ola N.")).Ok().Envelope["meta"]!["changeset"]!;
        Assert.NotEqual(own, next);

        // A write target it set, then published: its writes go back to its own changeset, not to the shared draft.
        var named = (string)(await agent.RunAsync("cs", "new", "Spring", "--use")).Ok().Data!["id"]!;
        (await agent.RunAsync("create", "author", "name=Per")).Ok();
        var published = (await agent.RunAsync("cs", "publish", "--confirm", await ConfirmTokenAsync(agent, "cs", "publish"))).Ok();
        Assert.Contains("your own changeset", published.Envelope["meta"]!["warnings"]![0]!.GetValue<string>(), StringComparison.Ordinal);
        var after = (await agent.RunAsync("set", author, "name=Ola")).Ok();
        Assert.Equal(next, (string?)after.Envelope["meta"]!["changeset"]);
        Assert.NotEqual(named, next);

        // A target someone else finished: the fix leaves the agent in its own changeset.
        using var person = new CliSession(host);
        await person.LoginAsync();
        var theirs = (string)(await agent.RunAsync("cs", "new", "Summer", "--use")).Ok().Data!["id"]!;
        (await person.RunAsync("cs", "abandon", theirs, "--confirm", await ConfirmTokenAsync(person, "cs", "abandon", theirs))).Ok();
        var fix = (string)(await agent.RunAsync("set", author, "name=Kari")).Problem["fix"]!["command"]!;
        (await agent.RunAsync([.. fix.Split(' ').Skip(1)])).Ok();
        Assert.Equal(next, (string?)(await agent.RunAsync("set", author, "name=Kari")).Ok().Envelope["meta"]!["changeset"]);
    }

    [Fact]
    public async Task An_agent_finds_its_open_changeset_behind_more_than_a_page_of_newer_finished_ones()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var author = (string)(await cli.RunAsync("create", "author", "name=Kari", "--shared")).Ok().Data!["entry"]!["id"]!;
        cli.Agent = true;
        var own = (string)(await cli.RunAsync("set", author, "name=Kari N.")).Ok().Envelope["meta"]!["changeset"]!;

        // Other agents' changesets, each abandoned after the agent's own: more than the page the CLI reads (100).
        var ct = TestContext.Current.CancellationToken;
        static StringContent Json(JsonObject body) => new(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
        for (var i = 0; i < 101; i++)
        {
            host.Clock.Advance(TimeSpan.FromSeconds(1));
            using var other = host.CreateAuthoringClient();
            other.DefaultRequestHeaders.Add("Aronia-Client", $"Bot {i}");
            other.DefaultRequestHeaders.Add("Aronia-Agent", "true");
            using var write = await other.PatchAsync($"entries/{author}", Json(new JsonObject { ["set"] = new JsonObject { ["name"] = $"Kari {i}" } }), ct);
            Assert.Equal(HttpStatusCode.OK, write.StatusCode);
            var changeset = (string)JsonNode.Parse(await write.Content.ReadAsStringAsync(ct))!["target"]!["changeset"]!["id"]!;
            using var dry = await host.Authoring.PostAsync($"changesets/{changeset}/abandon?dryRun=true", Json(new JsonObject()), ct);
            using var confirmed = new HttpRequestMessage(HttpMethod.Post, $"changesets/{changeset}/abandon") { Content = Json(new JsonObject()) };
            confirmed.Headers.Add("Aronia-Confirm-Token", dry.Headers.GetValues("Aronia-Confirm-Token").Single());
            using var abandoned = await host.Authoring.SendAsync(confirmed, ct);
            Assert.Equal(HttpStatusCode.OK, abandoned.StatusCode);
        }

        Assert.Equal(own, (string?)(await cli.RunAsync("cs", "show")).Ok().Data!["id"]);
    }

    [Fact]
    public async Task Refs_reads_the_current_targets_layer()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var cs = (string)(await cli.RunAsync("cs", "new", "Authors", "--use")).Ok().Data!["id"]!;
        var author = (string)(await cli.RunAsync("create", "author", "name=Ny")).Ok().Data!["entry"]!["id"]!;
        // Created in the changeset, it exists only there: refs finds it through the target, and --changeset names it.
        Assert.Empty((await cli.RunAsync("refs", author)).Ok().Data!["items"]!.AsArray());
        (await cli.RunAsync("cs", "use", "shared")).Ok();
        Assert.Equal(2, (await cli.RunAsync("refs", author)).Exit);
        Assert.Empty((await cli.RunAsync("refs", author, "--changeset", cs)).Ok().Data!["items"]!.AsArray());
        (await cli.RunAsync("cs", "use", cs)).Ok();
        Assert.Equal(2, (await cli.RunAsync("refs", author, "--shared")).Exit);
    }

    [Fact]
    public async Task Set_reads_and_writes_the_entries_changeset_and_history_lists_its_checkpoints()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();

        var changeset = (string)(await cli.RunAsync("cs", "new", "Launch")).Ok().Data!["id"]!;
        var created = await cli.RunAsync("create", "landingPage", "slug=draft", "heading=Draft", "--site", "main", "-c", changeset);
        var id = (string)created.Ok().Data!["entry"]!["id"]!;
        Assert.Equal("Draft", (string?)(await cli.RunAsync("get", id, "-c", changeset)).Ok().Data!["fields"]!["heading"]);

        // --changeset reads the entry in the layer it writes to.
        var set = await cli.RunAsync("set", id, "heading=Edited", "-c", changeset);
        Assert.Equal(changeset, (string?)set.Ok().Data!["target"]!["changeset"]!["id"]);
        Assert.Equal("Edited", (string?)set.Data!["entry"]!["fields"]!["heading"]);

        // The current write target does the same.
        (await cli.RunAsync("cs", "use", changeset)).Ok();
        var second = (string)(await cli.RunAsync("create", "landingPage", "slug=second", "heading=Second", "--site", "main"))
            .Ok().Data!["entry"]!["id"]!;
        var setSecond = await cli.RunAsync("set", second, "heading=Edited second");
        Assert.Equal(changeset, (string?)setSecond.Ok().Data!["target"]!["changeset"]!["id"]);
        Assert.Equal("Edited second", (string?)setSecond.Data!["entry"]!["fields"]!["heading"]);

        // --shared reads the shared draft, where the entry does not exist.
        var shared = await cli.RunAsync("set", second, "heading=Shared", "--shared");
        Assert.Equal(2, shared.Exit);
        Assert.Equal(("not_found", "entry"), ((string?)shared.Problem["code"], (string?)shared.Problem["reason"]));

        // A checkpoint in the changeset is listed and read there.
        var saved = (await cli.RunAsync("checkpoint", id, "-c", changeset, "--note", "Saved in Launch")).Ok().Data!["versions"]!.AsArray();
        var checkpoint = (string)saved.Single(v => (string?)v!["locale"] == "en")!["id"]!;
        var history = (await cli.RunAsync("history", id, "-c", changeset)).Ok();
        var listed = history.Data!["items"]!.AsArray();
        Assert.Contains(listed, v => (string?)v!["id"] == checkpoint && (string?)v["reason"] == "save" && (string?)v["note"] == "Saved in Launch");
        Assert.All(listed, v => Assert.Equal(changeset, (string?)v!["changeset"]));
        Assert.Equal("Edited", (string?)(await cli.RunAsync("history", id, checkpoint)).Ok().Data!["fields"]!["heading"]);

        // An agent with no write target reads its own open changeset for an entry it created there.
        using var agent = new CliSession(host, agent: true);
        await agent.LoginAsync(agent: true);
        var agentCreated = await agent.RunAsync("create", "landingPage", "slug=third", "heading=Third", "--site", "main");
        var agentId = (string)agentCreated.Ok().Data!["entry"]!["id"]!;
        var ownChangeset = (string)agentCreated.Envelope["meta"]!["changeset"]!;
        var agentSet = await agent.RunAsync("set", agentId, "heading=Agent edited");
        Assert.Equal(ownChangeset, (string?)agentSet.Ok().Data!["target"]!["changeset"]!["id"]);
        Assert.Equal("Agent edited", (string?)agentSet.Data!["entry"]!["fields"]!["heading"]);
        var agentNamed = await agent.RunAsync("set", agentId, "heading=Agent named", "-c", ownChangeset);
        Assert.Equal("Agent named", (string?)agentNamed.Ok().Data!["entry"]!["fields"]!["heading"]);
    }

    [Fact]
    public async Task Get_and_history_follow_the_current_target_and_an_agents_own_changeset()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();

        // A person without a target reads the shared draft, as before.
        var existing = (string)(await cli.RunAsync("create", "author", "name=Kari", "--shared")).Ok().Data!["entry"]!["id"]!;
        var plain = (await cli.RunAsync("get", existing)).Ok();
        Assert.Equal("Kari", (string?)plain.Data!["fields"]!["name"]);
        Assert.Null(plain.Envelope["meta"]!["changeset"]);
        Assert.Null((await cli.RunAsync("history", existing)).Ok().Envelope["meta"]!["changeset"]);

        // A published entry with a shared draft, its checkpoint, and a never-published shared draft entry.
        (await cli.RunAsync("publish", existing, "--confirm", await ConfirmTokenAsync(cli, "publish", existing))).Ok();
        // The invariant part's version, which holds the name: the test's clock stands still, so another part's version would
        // read it as of the same instant as a later publish.
        var published = (string)(await cli.RunAsync("history", existing)).Ok().Data!["items"]!.AsArray()
            .First(v => (string?)v!["kind"] == "published" && v["locale"] is null)!["id"]!;
        (await cli.RunAsync("set", existing, "name=Shared draft", "--shared")).Ok();
        (await cli.RunAsync("checkpoint", existing, "--note", "Shared checkpoint", "--shared")).Ok();
        var sharedOnly = (string)(await cli.RunAsync("create", "author", "name=Shared only", "--shared")).Ok().Data!["entry"]!["id"]!;

        var cs = (string)(await cli.RunAsync("cs", "new", "Launch", "--use")).Ok().Data!["id"]!;
        (await cli.RunAsync("set", existing, "name=In Launch")).Ok();
        (await cli.RunAsync("checkpoint", existing, "--note", "Launch checkpoint")).Ok();
        var created = (string)(await cli.RunAsync("create", "author", "name=Created in Launch")).Ok().Data!["entry"]!["id"]!;
        (await cli.RunAsync("checkpoint", created, "--note", "Created checkpoint")).Ok();

        // The current target: an entry created there, one edited there, and one it doesn't touch as the shared draft.
        var targetCreated = (await cli.RunAsync("get", created)).Ok();
        Assert.Equal("Created in Launch", (string?)targetCreated.Data!["fields"]!["name"]);
        Assert.Equal(cs, (string?)targetCreated.Envelope["meta"]!["changeset"]);
        var targetEdited = (await cli.RunAsync("get", existing)).Ok();
        Assert.Equal("In Launch", (string?)targetEdited.Data!["fields"]!["name"]);
        Assert.Equal(cs, (string?)targetEdited.Envelope["meta"]!["changeset"]);
        var sharedView = (await cli.RunAsync("get", sharedOnly, "--shared")).Ok();
        var targetUntouched = (await cli.RunAsync("get", sharedOnly)).Ok();
        Assert.Equal("Shared only", (string?)targetUntouched.Data!["fields"]!["name"]);
        Assert.Equal(sharedView.Data!.ToJsonString(), targetUntouched.Data!.ToJsonString());
        Assert.Null(targetUntouched.Envelope["meta"]!["changeset"]);
        Assert.Equal("Shared draft", (string?)(await cli.RunAsync("get", existing, "--shared")).Ok().Data!["fields"]!["name"]);
        Assert.Equal("In Launch", (string?)(await cli.RunAsync("get", existing, "--changeset", cs)).Ok().Data!["fields"]!["name"]);

        // --path, --select and --version keep working in the target.
        Assert.Equal("In Launch", (string?)(await cli.RunAsync("get", existing, "--path", "name")).Ok().Data);
        Assert.Equal("In Launch", (string?)(await cli.RunAsync("get", existing, "--select", "name")).Ok().Data!["fields"]!["name"]);
        var version = (await cli.RunAsync("get", existing, "--version", published)).Ok();
        Assert.Equal("Kari", (string?)version.Data!["fields"]!["name"]);
        Assert.Null(version.Envelope["meta"]!["changeset"]);
        Assert.Equal("Kari", (string?)(await cli.RunAsync("get", $"{existing}@{published}")).Ok().Data!["fields"]!["name"]);

        // History keeps published and shared versions, and the changeset's checkpoints, while a changeset is the target.
        var history = (await cli.RunAsync("history", existing)).Ok();
        var versions = history.Data!["items"]!.AsArray();
        Assert.Contains(versions, v => (string?)v!["note"] == "Shared checkpoint");
        Assert.Contains(versions, v => (string?)v!["note"] == "Launch checkpoint");
        Assert.Contains(versions, v => (string?)v!["kind"] == "published");
        var createdHistory = (await cli.RunAsync("history", created)).Ok();
        Assert.Contains(createdHistory.Data!["items"]!.AsArray(), v => (string?)v!["note"] == "Created checkpoint");
        Assert.Equal(cs, (string?)createdHistory.Envelope["meta"]!["changeset"]);

        // A published changeset stays the target, and its view would hide what the shared draft has had since.
        (await cli.RunAsync("cs", "publish", cs, "--confirm", await ConfirmTokenAsync(cli, "cs", "publish", cs))).Ok();
        (await cli.RunAsync("set", existing, "name=After the publish", "--shared")).Ok();
        var afterPublish = (await cli.RunAsync("get", existing)).Ok();
        Assert.Equal("After the publish", (string?)afterPublish.Data!["fields"]!["name"]);
        Assert.Null(afterPublish.Envelope["meta"]!["changeset"]);
        (await cli.RunAsync("set", existing, "name=Shared draft", "--shared")).Ok();
        (await cli.RunAsync("set", created, "name=Edited after the publish", "--shared")).Ok();
        var createdAfter = (await cli.RunAsync("get", created)).Ok();
        Assert.Equal("Edited after the publish", (string?)createdAfter.Data!["fields"]!["name"]);
        Assert.Null(createdAfter.Envelope["meta"]!["changeset"]);

        // An agent reads its own changeset by default, and the shared draft for entries it doesn't touch.
        using var agent = new CliSession(host, agent: true);
        await agent.LoginAsync(agent: true);
        var agentCreated = (await agent.RunAsync("create", "author", "name=Agent created")).Ok();
        var agentId = (string)agentCreated.Data!["entry"]!["id"]!;
        var own = (string)agentCreated.Envelope["meta"]!["changeset"]!;
        var agentGet = (await agent.RunAsync("get", agentId)).Ok();
        Assert.Equal("Agent created", (string?)agentGet.Data!["fields"]!["name"]);
        Assert.Equal(own, (string?)agentGet.Envelope["meta"]!["changeset"]);
        var agentHistory = (await agent.RunAsync("history", agentId)).Ok();
        Assert.Equal(own, (string?)agentHistory.Envelope["meta"]!["changeset"]);
        var agentUntouched = (await agent.RunAsync("get", sharedOnly)).Ok();
        Assert.Equal("Shared only", (string?)agentUntouched.Data!["fields"]!["name"]);
        Assert.Equal(sharedView.Data!.ToJsonString(), agentUntouched.Data!.ToJsonString());
        var agentExisting = (await agent.RunAsync("get", existing)).Ok();
        Assert.Equal("Shared draft", (string?)agentExisting.Data!["fields"]!["name"]);
        Assert.Equal((await agent.RunAsync("get", existing, "--shared")).Ok().Data!.ToJsonString(), agentExisting.Data!.ToJsonString());
        Assert.Contains((await agent.RunAsync("history", existing)).Ok().Data!["items"]!.AsArray(), v => (string?)v!["note"] == "Launch checkpoint");
        var named = (await agent.RunAsync("get", existing, "--changeset", cs)).Ok();
        Assert.Equal("In Launch", (string?)named.Data!["fields"]!["name"]);
        Assert.Equal(cs, (string?)named.Envelope["meta"]!["changeset"]);
        Assert.Equal("Kari", (string?)(await agent.RunAsync("get", existing, "--version", published)).Ok().Data!["fields"]!["name"]);
    }

    [Fact]
    public async Task Set_and_refs_follow_an_agent_token_without_an_agent_environment()
    {
        await using var host = await SampleHost.StartAsync();
        using var response = await host.Authoring.PostAsync(new Uri("tokens", UriKind.Relative), new StringContent(new JsonObject
        {
            ["name"] = "Claude", ["client"] = "Claude", ["agent"] = true, ["scopes"] = new JsonArray("content:read", "content:write"),
        }.ToJsonString(), System.Text.Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var agentToken = (string)JsonNode.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!["secret"]!;
        using var cli = new CliSession(host, agent: false);
        cli.Variables["ARONIA_TOKEN"] = agentToken;
        Assert.False(cli.CreateContext(new StringWriter(), new StringWriter()).IsAgent);

        var created = await cli.RunAsync("create", "landingPage", "slug=token-agent", "heading=Token agent", "--site", "main");
        var id = (string)created.Ok().Data!["entry"]!["id"]!;
        var ownChangeset = (string)created.Envelope["meta"]!["changeset"]!;
        Assert.Equal(ownChangeset, (string?)created.Data!["target"]!["changeset"]!["id"]);

        var set = await cli.RunAsync("set", id, "heading=Edited by token agent");
        Assert.Equal(ownChangeset, (string?)set.Ok().Data!["target"]!["changeset"]!["id"]);
        Assert.Equal("Edited by token agent", (string?)set.Data!["entry"]!["fields"]!["heading"]);
        Assert.Empty((await cli.RunAsync("refs", id)).Ok().Data!["items"]!.AsArray());
    }

    [Fact]
    public async Task Cs_commands_follow_an_agent_token_and_the_current_target_without_an_agent_environment()
    {
        await using var host = await SampleHost.StartAsync();
        async Task<string> MakeTokenAsync(bool agent)
        {
            var created = await host.ExecuteAsync(new Aronia.Operations.Tokens.CreateToken
            {
                Name = agent ? "Claude" : "Person",
                Client = "aronia-agent",
                Agent = agent,
                Scopes = ["content:read", "content:write"],
            });
            return created.Secret!;
        }

        using var cli = new CliSession(host, agent: false);
        cli.Variables["ARONIA_TOKEN"] = await MakeTokenAsync(agent: true);
        Assert.False(cli.CreateContext(new StringWriter(), new StringWriter()).IsAgent);
        var created = await cli.RunAsync("create", "landingPage", "slug=cs-token-agent", "heading=Token agent", "--site", "main");
        var entry = (string)created.Ok().Data!["entry"]!["id"]!;
        var own = (string)created.Envelope["meta"]!["changeset"]!;
        Assert.Equal(own, (string?)(await cli.RunAsync("cs", "show")).Ok().Data!["id"]);
        Assert.Contains((await cli.RunAsync("cs", "diff")).Ok().Data!["entries"]!.AsArray(), e => (string?)e!["entry"] == entry);
        Assert.True((bool)(await cli.RunAsync("cs", "validate")).Ok().Data!["valid"]!);
        Assert.Equal([own], (await cli.RunAsync("cs", "preview", "--site", "main")).Ok().Data!["changesets"]!.AsArray().Select(c => (string?)c));

        // A marker with an ordinary token doesn't make the CLI look for an agent's changeset.
        using var marked = new CliSession(host, agent: true);
        marked.Variables["ARONIA_TOKEN"] = await MakeTokenAsync(agent: false);
        Assert.True(marked.CreateContext(new StringWriter(), new StringWriter()).IsAgent);
        var refused = await marked.RunAsync("cs", "show");
        Assert.Equal(("usage", "noChangeset"), ((string?)refused.Problem["code"], (string?)refused.Problem["reason"]));
        Assert.Equal("Name the changeset, or make one the write target first.", (string?)refused.Problem["message"]);
        Assert.Empty((await marked.RunAsync("cs", "preview", "--site", "main")).Ok().Data!["changesets"]!.AsArray());
        Assert.DoesNotContain(marked.Requests, r => r.Contains("/changesets?kind=agent", StringComparison.Ordinal));

        // A current target wins over the agent's own changeset, and neither command asks for one.
        var target = (string)(await cli.RunAsync("cs", "new", "Target", "--use")).Ok().Data!["id"]!;
        Assert.NotEqual(own, target);
        var before = cli.Requests.Count;
        Assert.Equal(target, (string?)(await cli.RunAsync("cs", "show")).Ok().Data!["id"]);
        Assert.Equal([target], (await cli.RunAsync("cs", "preview", "--site", "main")).Ok().Data!["changesets"]!.AsArray().Select(c => (string?)c));
        Assert.Equal(own, (string?)(await cli.RunAsync("cs", "show", own)).Ok().Data!["id"]);
        Assert.DoesNotContain(cli.Requests.Skip(before), r => r.Contains("/changesets?kind=agent", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Upload_jobs_and_webhooks_verbs_wrap_their_operations()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var uploaded = (await cli.RunAsync("upload", Repo.PathOf("samples", "seed", "files", "autumn-fjord.jpg"))).Ok();
        Assert.Equal("image/jpeg", (string?)uploaded.Data!["mediaType"]);
        Assert.Equal(1600, (int)uploaded.Data["width"]!);
        // The same file again: already there, nothing is sent.
        Assert.Equal((string?)uploaded.Data["sha256"], (string?)(await cli.RunAsync("upload", Repo.PathOf("samples", "seed", "files", "autumn-fjord.jpg"))).Ok().Data!["sha256"]);

        var jobs = (await cli.RunAsync("jobs", "ls")).Ok();
        Assert.Contains(jobs.Data!["items"]!.AsArray(), j => (string?)j!["name"] == "blobs.collect" && (bool)j["destructive"]!);
        Assert.Equal(3, (await cli.RunAsync("jobs", "run", "blobs.collect", "--no-wait")).Exit);
        Assert.Equal("queued", (string?)(await cli.RunAsync("jobs", "run", "retention.expired", "--no-wait")).Ok().Data!["state"]);

        (await cli.RunAsync("op", "webhooks.create", "--input", """{ "name": "front-end", "url": "https://www.example.com/__aronia/revalidate", "kind": "revalidate" }""")).Ok();
        var hooks = (await cli.RunAsync("webhooks", "ls")).Ok();
        Assert.Equal("revalidate", (string?)hooks.Data!["items"]![0]!["kind"]);

        // Documents in deliveries: the options are the operation's input, checked against the model.
        var created = (await cli.RunAsync("webhooks", "create", "article-feed", "--url", "https://search.example.com/hooks/articles", "--event", "entry.published",
            "--type", "article", "--include", "document", "--where", """{ "publishedOn": { "gte": "2026-01-01" } }""", "--select", "heading,summary")).Ok();
        Assert.Equal("document", (string?)created.Data!["webhook"]!["include"]);
        Assert.StartsWith("whsec_", (string?)created.Data["secret"], StringComparison.Ordinal);
        var id = (string)created.Data["webhook"]!["id"]!;
        Assert.Equal(1, (await cli.RunAsync("webhooks", "update", id, "--select", "nope")).Exit);
        Assert.Equal(1, (await cli.RunAsync("webhooks", "update", id, "--where", "[1]")).Exit);
        var updated = (await cli.RunAsync("webhooks", "update", id, "--include", "none")).Ok();
        Assert.Null(updated.Data!["include"]);
        var events = (await cli.RunAsync("webhooks", "events")).Ok();
        Assert.Equal("draft", (string?)events.Data!["items"]!.AsArray().Single(t => (string?)t!["name"] == "entry.draftSaved")!["document"]);
    }

    [Fact]
    public async Task Webhooks_deliveries_show_what_a_test_answered()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        // Nothing listens on the port: no answer at all.
        var id = (string)(await cli.RunAsync("webhooks", "create", "build", "--url", "http://127.0.0.1:9/hook", "--event", "changeset.published")).Ok().Data!["webhook"]!["id"]!;
        var asked = await cli.RunAsync("webhooks", "test", id);
        Assert.Equal(6, asked.Exit);
        Assert.Empty((await cli.RunAsync("webhooks", "deliveries", id)).Ok().Data!["items"]!.AsArray());
        var tested = (await cli.RunAsync("webhooks", "test", id, "--confirm", (string)asked.Problem["details"]!["confirmToken"]!)).Ok().Data!;
        Assert.Equal("dead", (string?)tested["state"]);
        Assert.NotEmpty((string)tested["lastError"]!);
        var listed = Assert.Single((await cli.RunAsync("webhooks", "deliveries", id)).Ok().Data!["items"]!.AsArray())!;
        foreach (var key in new[] { "id", "state", "lastStatus", "lastResponse", "lastError", "deliveredAt" })
        {
            Assert.True(JsonNode.DeepEquals(tested[key], listed[key]), key);
        }
    }

    [Fact]
    public async Task Webhooks_create_and_update_take_headers_without_printing_their_values()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();

        var created = (await cli.RunAsync("webhooks", "create", "build", "--url", "https://build.example.com/hook", "--event", "changeset.published",
            "--header", "Authorization: Bearer top-secret", "--header", "X-Build: a:b")).Ok();
        var id = (string)created.Data!["webhook"]!["id"]!;
        Assert.Equal(["Authorization", "X-Build"], created.Data["webhook"]!["headers"]!.AsArray().Select(h => (string?)h));
        Assert.DoesNotContain("top-secret", created.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("top-secret", created.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("a:b", created.Out, StringComparison.Ordinal);
        Assert.Equal("Bearer top-secret", await StoredHeaderAsync(host, id, "Authorization"));
        Assert.Equal("a:b", await StoredHeaderAsync(host, id, "X-Build"));

        var updated = (await cli.RunAsync("webhooks", "update", id, "--header", "Authorization: Bearer next-secret")).Ok();
        Assert.Equal(["Authorization"], updated.Data!["headers"]!.AsArray().Select(h => (string?)h));
        Assert.DoesNotContain("next-secret", updated.Out + updated.Error, StringComparison.Ordinal);
        Assert.Equal("Bearer next-secret", await StoredHeaderAsync(host, id, "Authorization"));
        Assert.Null(await StoredHeaderAsync(host, id, "X-Build"));

        var cleared = (await cli.RunAsync("webhooks", "update", id, "--no-headers")).Ok();
        Assert.Empty(cleared.Data!["headers"]!.AsArray());
        Assert.Null(await StoredHeaderAsync(host, id, "Authorization"));

        var deduped = (await cli.RunAsync("webhooks", "update", id, "--header", "Authorization: Bearer one", "--header", "authorization: Bearer two")).Ok();
        var headerName = Assert.Single(deduped.Data!["headers"]!.AsArray().Select(h => (string)h!));
        Assert.Equal("Bearer two", await StoredHeaderAsync(host, id, headerName));
        (await cli.RunAsync("webhooks", "update", id, "--no-headers")).Ok();

        var refused = await cli.RunAsync("webhooks", "update", id, "--header", "Content-Type: text/plain; secret-value");
        Assert.Equal(1, refused.Exit);
        Assert.Equal("usage", (string?)refused.Problem["code"]);
        Assert.Equal("badInput", (string?)refused.Problem["reason"]);
        Assert.DoesNotContain("secret-value", refused.Out + refused.Error, StringComparison.Ordinal);
        var malformed = await cli.RunAsync("webhooks", "update", id, "--header", "NoColon secret-value");
        Assert.Equal(1, malformed.Exit);
        Assert.Equal("usage", (string?)malformed.Problem["code"]);
        Assert.DoesNotContain("secret-value", malformed.Out + malformed.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Events_lists_the_log_with_filters_and_pages_with_its_cursor()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var created = (await cli.RunAsync("create", "landingPage", "slug=events-cmd", "heading=Events command", "--site", "main", "--shared")).Ok();
        var entry = (string)created.Data!["entry"]!["id"]!;
        (await cli.RunAsync("publish", entry, "--confirm", await ConfirmTokenAsync(cli, "publish", entry))).Ok();

        var listed = (await cli.RunAsync("events", "--type", "entry.*", "--limit", "100")).Ok();
        var items = listed.Data!["items"]!.AsArray();
        Assert.Contains(items, e => (string?)e!["type"] == "entry.created" && (string?)e!["entry"] == entry && (string?)e!["retention"] == "audit");
        Assert.All(items, e => Assert.StartsWith("entry.", (string)e!["type"]!, StringComparison.Ordinal));
        var createdEvent = items.Single(e => (string?)e!["type"] == "entry.created" && (string?)e!["entry"] == entry)!;
        Assert.Equal(("Local developer", "aronia-cli"), ((string?)createdEvent["actor"]!["name"], (string?)createdEvent["actor"]!["client"]));

        // Filters combine; 'me' is the signed-in actor.
        var byEntry = (await cli.RunAsync("events", "--entry", entry, "--limit", "100")).Ok();
        Assert.All(byEntry.Data!["items"]!.AsArray(), e => Assert.Equal(entry, (string?)e!["entry"]));
        var mine = (await cli.RunAsync("events", "--actor", "me", "--type", "entry.published", "--limit", "100")).Ok();
        Assert.Contains(mine.Data!["items"]!.AsArray(), e => (string?)e!["entry"] == entry);
        var byClient = (await cli.RunAsync("events", "--client", "aronia-cli", "--type", "entry.created", "--limit", "100")).Ok();
        Assert.Contains(byClient.Data!["items"]!.AsArray(), e => (string?)e!["entry"] == entry);

        // A page at a time, and the text output names the actor with its client and prints the cursor.
        var first = (await cli.RunAsync("events", "--entry", entry, "--limit", "1")).Ok();
        Assert.Single(first.Data!["items"]!.AsArray());
        var next = (string?)first.Data!["next"];
        Assert.NotNull(next);
        var second = (await cli.RunAsync("events", "--entry", entry, "--limit", "1", "--cursor", next!)).Ok();
        Assert.Single(second.Data!["items"]!.AsArray());
        Assert.NotEqual((string?)first.Data!["items"]![0]!["id"], (string?)second.Data!["items"]![0]!["id"]);
        var text = (await cli.RunAsync("events", "--entry", entry, "--type", "entry.*", "--limit", "1", "--text")).Ok().Out;
        Assert.Contains("Local developer (aronia-cli)", text, StringComparison.Ordinal);
        Assert.Contains($"entry={entry}", text, StringComparison.Ordinal);
        Assert.Contains("changeset=-", text, StringComparison.Ordinal);
        Assert.Contains("(more: --cursor ", text, StringComparison.Ordinal);

        // A changeset's own event names the changeset instead of an entry.
        var changeset = (string)(await cli.RunAsync("cs", "new", "Event log")).Ok().Data!["id"]!;
        var changesetText = (await cli.RunAsync("events", "--type", "changeset.created", "--changeset", changeset, "--text")).Ok().Out;
        Assert.Contains("entry=-", changesetText, StringComparison.Ordinal);
        Assert.Contains($"changeset={changeset}", changesetText, StringComparison.Ordinal);

        var badCursor = await cli.RunAsync("events", "--cursor", "x");
        Assert.Equal(1, badCursor.Exit);
        Assert.Equal("badCursor", (string?)badCursor.Problem["reason"]);
    }

    private static async Task<string?> StoredHeaderAsync(AroniaTestHost host, string id, string name)
    {
        await using var database = await TestDb.OpenAsync(host);
        var text = await database.ScalarAsync("SELECT headers::text FROM aronia.webhooks WHERE id = $1", Guid.Parse(id)) as string;
        return text is null ? null : (string?)JsonNode.Parse(text)![name];
    }

    [Fact]
    public async Task Users_and_roles_verbs_wrap_their_operations()
    {
        await using var host = await Aronia.Testing.AroniaTestHost.StartAsync<Example.Model.ExampleModel>(cms => cms.AddSite<Example.Model.MainSite>().AddIdentity(), null,
            new Dictionary<string, string?> { ["Aronia:Access:Grants:ed@example.com:Roles:0"] = "editor" });
        using var cli = new CliSession(host);
        await cli.LoginAsync();

        var roles = (await cli.RunAsync("roles")).Ok();
        Assert.Contains(roles.Data!["items"]!.AsArray(), r => (string?)r!["name"] == "editor");

        var invited = (await cli.RunAsync("users", "invite", "ola@example.com", "--name", "Ola", "--role", "author")).Ok();
        Assert.Equal("ola@example.com", (string?)invited.Data!["user"]!["id"]);
        Assert.NotNull(invited.Data["expiresAt"]);
        var listed = (await cli.RunAsync("users", "ls")).Ok();
        Assert.Contains(listed.Data!["items"]!.AsArray(), u => (string?)u!["id"] == "ola@example.com");
        Assert.Equal("invited", (string?)(await cli.RunAsync("users", "show", "ola@example.com")).Ok().Data!["state"]);
        var set = (await cli.RunAsync("users", "set-roles", "ola@example.com", "editor", "viewer")).Ok();
        Assert.Equal(2, set.Data!["roles"]!.AsArray().Count);
        // Grants with limits (M21-A): --grant role,limit=value,…, lists separated by '|'.
        var limited = (await cli.RunAsync("users", "set-roles", "ola@example.com", "viewer", "--grant", "editor,site=main,types=author|tag,own")).Ok();
        var grant = limited.Data!["roles"]!.AsArray().Single(r => (string?)r!["role"] == "editor")!;
        Assert.Equal("main", (string?)grant["limits"]!["site"]);
        Assert.Equal(["author", "tag"], grant["limits"]!["types"]!.AsArray().Select(t => (string?)t));
        Assert.True((bool)grant["limits"]!["ownOnly"]!);
        Assert.Equal("usage", (string?)(await cli.RunAsync("users", "set-roles", "ola@example.com", "--grant", "site=main")).Problem["code"]);
        Assert.Equal("usage", (string?)(await cli.RunAsync("users", "set-roles", "ola@example.com", "--grant", "editor,colour=blue")).Problem["code"]);
        // The same operations with their input as JSON: a limit the input doesn't take is refused, not left out of the grant.
        foreach (var (operation, input) in new[]
        {
            ("users.invite", """{ "email": "kai@example.com", "grants": [ { "role": "editor", "limits": { "site": "main" } } ] }"""),
            ("users.setRoles", """{ "user": "ola@example.com", "roles": [], "grants": [ { "role": "editor", "limits": { "site": "main" } } ] }"""),
        })
        {
            var unlimited = (await cli.RunAsync("op", operation, "--input", input)).Problem;
            Assert.Equal(("usage", "badInput"), ((string?)unlimited["code"], (string?)unlimited["reason"]));
            Assert.Contains("'limits' isn't a property here (properties: role, site, subtree, types, locales, ownOnly)", unlimited.ToJsonString(Aronia.Json.AroniaJson.Options), StringComparison.Ordinal);
        }
        Assert.Equal("disabled", (string?)(await cli.RunAsync("users", "disable", "ola@example.com")).Ok().Data!["user"]!["state"]);
        Assert.Equal("invited", (string?)(await cli.RunAsync("users", "enable", "ola@example.com")).Ok().Data!["state"]);
        // Deleting is confirmed first: without a terminal, the CLI stops with the dry run's token, then runs with it.
        var unconfirmed = await cli.RunAsync("users", "delete", "ola@example.com");
        Assert.Equal(6, unconfirmed.Exit);
        var token = (string)unconfirmed.Problem["details"]!["confirmToken"]!;
        (await cli.RunAsync("users", "delete", "ola@example.com", "--confirm", token)).Ok();
        Assert.Equal(2, (await cli.RunAsync("users", "show", "ola@example.com")).Exit);

        // An editor manages no users: refused by the executor's policy.
        var access = host.Services.GetRequiredService<Aronia.Operations.Access.AccessOptions>();
        var editor = await host.Executor.ExecuteAsync(new Aronia.Operations.Tokens.CreateToken { Name = "ed" },
            new Aronia.Operations.ExecutionOptions(Aronia.Operations.Actor.ForUser("ed@example.com", access, ["*"])), TestContext.Current.CancellationToken);
        cli.Variables["ARONIA_TOKEN"] = editor.Secret!;
        var refused = await cli.RunAsync("users", "ls");
        Assert.Equal(3, refused.Exit);
        Assert.Equal("missingPermission", (string?)refused.Problem["reason"]);
    }

    [Fact]
    public async Task Without_an_email_sender_invite_and_recover_hand_the_link_to_a_person_after_confirming()
    {
        await using var host = await Aronia.Testing.AroniaTestHost.StartAsync<Example.Model.ExampleModel>(cms => cms.AddSite<Example.Model.MainSite>().AddIdentity(), null,
            new Dictionary<string, string?> { ["Aronia:Email:Sender"] = "none", ["Aronia:Access:Grants:owner@example.com:Roles:0"] = "admin" });
        using var cli = new CliSession(host);
        await cli.LoginAsync();

        // By email it can't go; --link is confirmed first (without a terminal: the dry run's token), then prints the link.
        Assert.Equal("emailUnavailable", (string?)(await cli.RunAsync("users", "invite", "ola@example.com")).Problem["reason"]);
        var unconfirmed = await cli.RunAsync("users", "invite", "ola@example.com", "--role", "author", "--link");
        Assert.Equal(6, unconfirmed.Exit);
        var invited = (await cli.RunAsync("users", "invite", "ola@example.com", "--role", "author", "--link", "--confirm", (string)unconfirmed.Problem["details"]!["confirmToken"]!)).Ok();
        Assert.Contains("/auth/invitation?token=", (string?)invited.Data!["link"], StringComparison.Ordinal);
        Assert.Null(invited.Data["sentTo"]);

        // --open hands it to the browser and leaves it out of the output; recover does the same for a configured administrator.
        string? opened = null;
        cli.Browser = url => (opened = url) is not null;
        unconfirmed = await cli.RunAsync("users", "recover", "owner@example.com", "--open");
        var recovered = (await cli.RunAsync("users", "recover", "owner@example.com", "--open", "--confirm", (string)unconfirmed.Problem["details"]!["confirmToken"]!)).Ok();
        Assert.Contains("/auth/recovery?token=", opened, StringComparison.Ordinal);
        Assert.True((bool)recovered.Data!["opened"]!);
        Assert.Null(recovered.Data["link"]);
        Assert.DoesNotContain(opened!, recovered.Out, StringComparison.Ordinal);

        // An agent's token is refused: the link would land in its transcript.
        cli.Agent = true;
        await cli.LoginAsync(agent: true);
        var agent = await cli.RunAsync("users", "invite", "kim@example.com", "--link");
        Assert.Equal("personRequired", (string?)agent.Problem["reason"]);
    }

    [Theory]
    [InlineData("https://elsewhere.example.org/approve")]
    [InlineData("file:///srv/approve.html")]
    [InlineData("tel:12345")]
    [InlineData("\\\\elsewhere.example.org\\approve")]
    public async Task An_approval_page_that_isnt_on_the_host_is_neither_opened_nor_printed(string page)
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var opened = new List<string>();
        cli.Browser = url => { opened.Add(url); return true; };
        var cs = (await host.ExecuteAsync(new Aronia.Operations.Changesets.CreateChangeset { Title = "Autumn" })).Id;
        await host.ExecuteAsync(new Aronia.Operations.Entries.CreateEntry { Type = "author", Changeset = cs, Fields = new JsonObject { ["name"] = "Ada" } });

        // As the host answers, its pages open.
        (await cli.RunAsync("cs", "approve", cs.ToString())).Ok();
        (await cli.RunAsync("schema", "approve")).Ok();
        Assert.Equal($"http://localhost/admin/changesets/{cs}", opened[0]);
        Assert.StartsWith("http://localhost/admin/schema/plans/", opened[1], StringComparison.Ordinal);
        opened.Clear();

        cli.WrapHandler = inner => new RewriteHandler(inner, "approvalPath", page);
        foreach (var args in new string[][] { ["cs", "approve", cs.ToString()], ["cs", "approve", cs.ToString(), "--no-browser"], ["schema", "approve"], ["schema", "approve", "--no-browser"] })
        {
            Assert.Equal("addressElsewhere", (string?)(await cli.RunAsync(args)).Problem["reason"]);
        }
        // The review was asked for all the same: only the page's address is left out.
        var review = (await cli.RunAsync("cs", "review", cs.ToString())).Ok();
        Assert.Equal("in_review", (string?)review.Data!["state"]);
        Assert.Null(review.Data["approvalUrl"]);
        Assert.Empty(opened);
    }

    [Theory]
    [InlineData("file:///srv/invitation.html")]
    [InlineData("tel:12345")]
    public async Task A_link_the_host_hands_over_is_a_web_address(string link)
    {
        await using var host = await Aronia.Testing.AroniaTestHost.StartAsync<Example.Model.ExampleModel>(cms => cms.AddSite<Example.Model.MainSite>().AddIdentity(), null,
            new Dictionary<string, string?> { ["Aronia:Sites:main:PreviewUrl"] = "https://www.example.com" });
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        // A site's preview address is the site's own, often on another host.
        Assert.StartsWith("https://www.example.com/", (string?)(await cli.RunAsync("cs", "preview", "--site", "main")).Ok().Data!["url"], StringComparison.Ordinal);

        var opened = new List<string>();
        cli.Browser = url => { opened.Add(url); return true; };
        var unconfirmed = await cli.RunAsync("users", "invite", "ola@example.com", "--open");
        cli.WrapHandler = inner => new RewriteHandler(new RewriteHandler(inner, "link", link), "url", link);
        var invited = (await cli.RunAsync("users", "invite", "ola@example.com", "--open", "--confirm", (string)unconfirmed.Problem["details"]!["confirmToken"]!)).Ok();
        Assert.Empty(opened);
        Assert.Null(invited.Data!["link"]);
        Assert.Null((await cli.RunAsync("cs", "preview", "--site", "main")).Ok().Data!["url"]);
    }

    /// <summary>A host that answers with another value for one property, wherever it is.</summary>
    private sealed class RewriteHandler(HttpMessageHandler inner, string property, string value) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (request.RequestUri!.AbsolutePath.EndsWith("/operations", StringComparison.Ordinal) || JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken)) is not { } body)
            {
                return response;
            }
            Rewrite(body);
            response.Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
            return response;
        }

        private void Rewrite(JsonNode? node)
        {
            if (node is JsonObject obj)
            {
                foreach (var name in obj.Select(p => p.Key).ToList())
                {
                    if (name == property && obj[name] is JsonValue)
                    {
                        obj[name] = value;
                    }
                    Rewrite(obj[name]);
                }
            }
            foreach (var item in node as JsonArray ?? [])
            {
                Rewrite(item);
            }
        }
    }

    [Fact]
    public async Task Cs_validate_prints_each_problem_with_its_entry_and_type()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var cs = (await host.ExecuteAsync(new Aronia.Operations.Changesets.CreateChangeset { Title = "Broken" })).Id;
        var first = (await host.ExecuteAsync(new Aronia.Operations.Entries.CreateEntry { Type = "author", Changeset = cs, Fields = new JsonObject() })).Entry.Id;
        var second = (await host.ExecuteAsync(new Aronia.Operations.Entries.CreateEntry { Type = "author", Changeset = cs, Fields = new JsonObject() })).Entry.Id;
        var run = (await cli.RunAsync("cs", "validate", cs.ToString(), "--text")).Ok();
        var firstId = first.ToString();
        var secondId = second.ToString();
        Assert.Contains($"{firstId} (author):", run.Out, StringComparison.Ordinal);
        Assert.Contains($"{secondId} (author):", run.Out, StringComparison.Ordinal);
        Assert.Contains("'name' is required to publish", run.Out, StringComparison.Ordinal);
        Assert.Equal(2, run.Out.Split('\n').Count(l => l.Contains("(author):", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Cs_validate_prints_problems_by_entry_id_when_reading_the_changeset_fails()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var cs = (await host.ExecuteAsync(new Aronia.Operations.Changesets.CreateChangeset { Title = "Broken" })).Id;
        var entry = (await host.ExecuteAsync(new Aronia.Operations.Entries.CreateEntry { Type = "author", Changeset = cs, Fields = new JsonObject() })).Entry.Id;
        cli.WrapHandler = inner => new FailChangesetViewHandler(inner, cs);
        var run = (await cli.RunAsync("cs", "validate", cs.ToString(), "--text")).Ok();
        var entryId = entry.ToString();
        Assert.Contains($"{entryId}:", run.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("(author)", run.Out, StringComparison.Ordinal);
        Assert.Contains("'name' is required to publish", run.Out, StringComparison.Ordinal);
    }

    private sealed class FailChangesetViewHandler(HttpMessageHandler inner, Guid changeset) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath.EndsWith($"/changesets/{changeset}", StringComparison.Ordinal) == true
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(
                        """{"type":"about:blank","title":"Bad request","status":400,"code":"usage","reason":"badInput","detail":"The view failed.","errors":[]}""",
                        System.Text.Encoding.UTF8, "application/problem+json"),
                })
                : base.SendAsync(request, cancellationToken);
    }
}

internal static class Extensions
{
    public static void Let<T>(this T value, Action<T> action) => action(value);

}
