using Aronia.Cli.Skill;
using Aronia.Testing;

namespace Aronia.Cli.IntegrationTests;

/// <summary>The skill command's project-specific parts: the fixed front-end example chosen from the project, the subfolder warning and the root copy doctor checks.</summary>
public sealed class SkillCommandTests
{
    private const string Local = """
        { "environments": { "local": { "url": "http://localhost" } } }
        """;

    private const string WebProject = """
        { "environments": { "local": { "url": "http://localhost" } }, "model": "Site.Model", "codegen": { "output": "web/src/aronia.gen.ts" }, "dev": { "web": "web" } }
        """;

    private const string RazorProject = """
        { "environments": { "local": { "url": "http://localhost" } }, "model": "Site.Model", "dev": { "host": "Site.Cms" } }
        """;

    private static string Project(CliSession cli, string name, string config, params (string Path, string Text)[] files)
    {
        var directory = Directory.CreateDirectory(Path.Combine(cli.Home, name)).FullName;
        File.WriteAllText(Path.Combine(directory, "aronia.json"), config);
        foreach (var (path, text) in files)
        {
            var full = Path.Combine(directory, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }
        return directory;
    }

    private static async Task<string> SkillAsync(CliSession cli, string directory)
    {
        cli.WorkingDirectory = directory;
        var printed = (await cli.RunAsync("skill", "print")).Ok();
        return (string)printed.Data!["skill"]!;
    }

    private static void AssertShortPointer(string skill)
    {
        Assert.Contains("## The front end", skill, StringComparison.Ordinal);
        Assert.DoesNotContain("```tsx", skill, StringComparison.Ordinal);
        Assert.DoesNotContain("```astro", skill, StringComparison.Ordinal);
        Assert.DoesNotContain("```razor", skill, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_front_end_example_matches_the_project_and_is_only_the_projects_own()
    {
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host);
        await cli.LoginAsync();

        var tanstack = Project(cli, "tanstack", WebProject, ("web/package.json", """{ "dependencies": { "@aronia-cms/tanstack-start": "0.0.0-aronia" } }"""));
        var reactSkill = await SkillAsync(cli, tanstack);
        Assert.Contains("In this TanStack Start / React project", reactSkill, StringComparison.Ordinal);
        Assert.Contains("from \"@aronia-cms/react\"", reactSkill, StringComparison.Ordinal);
        Assert.Contains("// Example: made-up types", reactSkill, StringComparison.Ordinal);
        Assert.Contains("ComponentViews<", reactSkill, StringComparison.Ordinal);
        Assert.Contains("usePage()", reactSkill, StringComparison.Ordinal);
        Assert.Contains("useEditable()", reactSkill, StringComparison.Ordinal);
        Assert.Contains("componentEdit", reactSkill, StringComparison.Ordinal);
        Assert.Contains("client.q.singleton(\"menu\"", reactSkill, StringComparison.Ordinal);
        Assert.Contains("siteSettings", reactSkill, StringComparison.Ordinal);
        Assert.DoesNotContain("pageOf(Astro.locals)", reactSkill, StringComparison.Ordinal);
        Assert.DoesNotContain("@inherits ComponentView<", reactSkill, StringComparison.Ordinal);

        var react = Project(cli, "react", WebProject, ("web/package.json", """{ "dependencies": { "@aronia-cms/react": "0.0.0-aronia" } }"""));
        Assert.Equal(reactSkill, await SkillAsync(cli, react));

        var astro = Project(cli, "astro", WebProject, ("web/package.json", """{ "dependencies": { "@aronia-cms/astro": "0.0.0-aronia" } }"""));
        var astroSkill = await SkillAsync(cli, astro);
        Assert.Contains("In this Astro project", astroSkill, StringComparison.Ordinal);
        Assert.Contains("pageOf(Astro.locals)", astroSkill, StringComparison.Ordinal);
        Assert.Contains("editableFor(Astro.locals.aronia.preview)", astroSkill, StringComparison.Ordinal);
        Assert.Contains("ComponentViews<", astroSkill, StringComparison.Ordinal);
        Assert.Contains("componentEdit", astroSkill, StringComparison.Ordinal);
        Assert.Contains("client.q.singleton(\"menu\"", astroSkill, StringComparison.Ordinal);
        Assert.Contains("siteSettings", astroSkill, StringComparison.Ordinal);
        Assert.DoesNotContain("usePage()", astroSkill, StringComparison.Ordinal);
        Assert.DoesNotContain("@inherits ComponentView<", astroSkill, StringComparison.Ordinal);

        var razor = Project(cli, "razor", RazorProject,
            ("Site.Cms/Site.Cms.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web"><ItemGroup><PackageReference Include="Aronia.Razor" /></ItemGroup></Project>"""));
        var razorSkill = await SkillAsync(cli, razor);
        Assert.Contains("In this Razor project", razorSkill, StringComparison.Ordinal);
        Assert.Contains("@inherits ComponentView<Hero>", razorSkill, StringComparison.Ordinal);
        Assert.Contains("@inherits PageTemplate<Article>", razorSkill, StringComparison.Ordinal);
        Assert.Contains("@using Aronia.Navigation", razorSkill, StringComparison.Ordinal);
        Assert.Contains("@nameof(Entry.Sections)", razorSkill, StringComparison.Ordinal);
        Assert.Contains("Page?.Page.Id", razorSkill, StringComparison.Ordinal);
        Assert.Contains("Request.Site.SingletonAsync<Menu>(\"main\")", razorSkill, StringComparison.Ordinal);
        Assert.Contains("Request.Site.SingletonAsync<SiteSettings>()", razorSkill, StringComparison.Ordinal);
        Assert.DoesNotContain("usePage()", razorSkill, StringComparison.Ordinal);
        Assert.DoesNotContain("pageOf(Astro.locals)", razorSkill, StringComparison.Ordinal);

        var headless = Project(cli, "headless", RazorProject, ("Site.Cms/Site.Cms.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web" />"""));
        AssertShortPointer(await SkillAsync(cli, headless));

        var unknown = Project(cli, "unknown", WebProject, ("web/package.json", """{ "dependencies": { "@aronia-cms/client": "0.0.0-aronia" } }"""));
        AssertShortPointer(await SkillAsync(cli, unknown));
    }

    [Fact]
    public async Task Detection_reads_package_dependencies_as_json_and_project_reference_items_and_does_not_guess()
    {
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host);
        await cli.LoginAsync();

        // Text in a package.json value isn't a dependency.
        var mentioned = Project(cli, "mentioned", WebProject,
            ("web/package.json", """{ "description": "\"@aronia-cms/astro\"", "dependencies": { "@aronia-cms/react": "0.0.0-aronia" } }"""));
        var mentionedSkill = await SkillAsync(cli, mentioned);
        Assert.Contains("In this TanStack Start / React project", mentionedSkill, StringComparison.Ordinal);
        Assert.DoesNotContain("In this Astro project", mentionedSkill, StringComparison.Ordinal);

        // A malformed package.json is "can't tell", never a command error; the skill still prints.
        var malformed = Project(cli, "malformed", WebProject, ("web/package.json", """{ "dependencies": { """));
        AssertShortPointer(await SkillAsync(cli, malformed));

        // A commented-out package or a prose string in a csproj isn't a Razor reference.
        var commented = Project(cli, "commented", RazorProject,
            ("Site.Cms/Site.Cms.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web"><ItemGroup><!-- <PackageReference Include="Aronia.Razor" /> --></ItemGroup><PropertyGroup><Description>Aronia.Razor</Description></PropertyGroup></Project>"""));
        AssertShortPointer(await SkillAsync(cli, commented));

        var reference = Project(cli, "reference", RazorProject,
            ("Site.Cms/Site.Cms.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web"><ItemGroup><ProjectReference Include="../../src/Aronia.Razor/Aronia.Razor.csproj" /></ItemGroup></Project>"""));
        Assert.Contains("In this Razor project", await SkillAsync(cli, reference), StringComparison.Ordinal);

        // More than one front end in the project is the short pointer, not a silent choice.
        var twoPackages = Project(cli, "two-packages", WebProject,
            ("web/package.json", """{ "dependencies": { "@aronia-cms/astro": "0.0.0-aronia", "@aronia-cms/react": "0.0.0-aronia" } }"""));
        AssertShortPointer(await SkillAsync(cli, twoPackages));
        var twoKinds = Project(cli, "two-kinds", RazorProject,
            ("web/package.json", """{ "dependencies": { "@aronia-cms/astro": "0.0.0-aronia" } }"""),
            ("Site.Cms/Site.Cms.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web"><ItemGroup><PackageReference Include="Aronia.Razor" /></ItemGroup></Project>"""));
        AssertShortPointer(await SkillAsync(cli, twoKinds));
    }

    [Fact]
    public async Task Skill_install_in_a_subfolder_warns_with_the_command_that_writes_at_the_git_root_and_does_not_write_there_unasked()
    {
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host);
        var repo = Directory.CreateDirectory(Path.Combine(cli.Home, "repo")).FullName;
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        var project = Project(cli, Path.Combine("repo", "site"), Local);
        cli.WorkingDirectory = project;
        await cli.LoginAsync();
        cli.ProcessPath = "/usr/lib/dotnet/dotnet";

        var installed = (await cli.RunAsync("skill", "install")).Ok();
        Assert.True(File.Exists(Path.Combine(project, ".claude", "skills", "aronia", "SKILL.md")));
        Assert.False(Directory.Exists(Path.Combine(repo, ".claude")));
        var warning = Assert.Single(installed.Envelope["meta"]!["warnings"]!.AsArray());
        Assert.Contains("agent started at the repository root won't find", (string)warning!, StringComparison.Ordinal);
        Assert.Contains("dotnet aronia skill install --out ../.claude/skills/aronia", (string)warning!, StringComparison.Ordinal);

        // The exact command it names writes the skill at the repository's root; a trailing slash is the same folder.
        var atRoot = (await cli.RunAsync("skill", "install", "--out", "../.claude/skills/aronia/")).Ok();
        Assert.True(File.Exists(Path.Combine(repo, ".claude", "skills", "aronia", "SKILL.md")));
        Assert.Empty(atRoot.Envelope["meta"]!["warnings"]!.AsArray());

        // With a skill already at the root there is nothing to warn about; doctor checks that copy too.
        var again = (await cli.RunAsync("skill", "install")).Ok();
        Assert.Empty(again.Envelope["meta"]!["warnings"]!.AsArray());
        var current = (await cli.RunAsync("doctor", "--env", "local")).Ok().Data!["findings"]!.AsArray();
        var rootFinding = current.Single(f => (string?)f!["check"] == "skillRoot")!;
        Assert.Equal("ok", (string?)rootFinding["severity"]);

        var rootSkill = Path.Combine(repo, ".claude", "skills", "aronia", "SKILL.md");
        File.AppendAllText(rootSkill, "\nOur own notes.\n");
        var stale = (await cli.RunAsync("doctor", "--env", "local")).Ok().Data!["findings"]!.AsArray();
        rootFinding = stale.Single(f => (string?)f!["check"] == "skillRoot")!;
        Assert.Equal("warning", (string?)rootFinding["severity"]);
        Assert.Contains("skill install --out", (string?)rootFinding["fix"]!["command"], StringComparison.Ordinal);
        Assert.Contains("--force", (string?)rootFinding["fix"]!["command"], StringComparison.Ordinal);

        // A project at the repository root has no subfolder warning.
        var root = Project(cli, "own", Local);
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        cli.WorkingDirectory = root;
        var own = (await cli.RunAsync("skill", "install")).Ok();
        Assert.Empty(own.Envelope["meta"]!["warnings"]!.AsArray());

        // --out is the folder; it conflicts with --user/--repo and an empty folder is bad input.
        var conflict = await cli.RunAsync("skill", "install", "--out", "x", "--user");
        Assert.Equal((1, "usage"), (conflict.Exit, (string?)conflict.Problem["code"]));
        var empty = await cli.RunAsync("skill", "install", "--out", "");
        Assert.Equal((1, "usage"), (empty.Exit, (string?)empty.Problem["code"]));
    }
}
