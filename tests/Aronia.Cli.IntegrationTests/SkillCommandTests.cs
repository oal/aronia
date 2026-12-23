using Aronia.Cli.Skill;
using Aronia.Testing;

namespace Aronia.Cli.IntegrationTests;

/// <summary>The skill command's project-specific parts: the front-end example chosen from the project and the warning when the project is below its git root.</summary>
public sealed class SkillCommandTests
{
    private const string Local = """
        { "environments": { "local": { "url": "http://localhost" } }, "model": "Site.Model" }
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

    [Fact]
    public async Task The_front_end_example_matches_the_project_and_is_only_the_projects_own()
    {
        await using var host = await SampleHost.StartAsync(module: false);
        using var cli = new CliSession(host);
        await cli.LoginAsync();

        var tanstack = Project(cli, "tanstack", """
            { "environments": { "local": { "url": "http://localhost" } }, "model": "Site.Model", "codegen": { "output": "web/src/aronia.gen.ts" }, "dev": { "web": "web" } }
            """, ("web/package.json", """{ "dependencies": { "@aronia-cms/tanstack-start": "0.0.0-aronia" } }"""));
        var react = await SkillAsync(cli, tanstack);
        Assert.Contains("In this TanStack Start / React project", react, StringComparison.Ordinal);
        Assert.Contains("usePage()", react, StringComparison.Ordinal);
        Assert.Contains("useEditable()", react, StringComparison.Ordinal);
        Assert.Contains("ComponentViews<", react, StringComparison.Ordinal);
        Assert.Contains("componentEdit(of, field, key, sys, active)", react, StringComparison.Ordinal);
        Assert.Contains("sys.alternates", react, StringComparison.Ordinal);
        Assert.Contains("client.q.singleton(\"menu\"", react, StringComparison.Ordinal);
        Assert.Contains("siteSettings", react, StringComparison.Ordinal);
        Assert.DoesNotContain("pageOf(Astro.locals)", react, StringComparison.Ordinal);
        Assert.DoesNotContain("@inherits ComponentView<", react, StringComparison.Ordinal);

        var reactProject = Project(cli, "react", """
            { "environments": { "local": { "url": "http://localhost" } }, "model": "Site.Model", "codegen": { "output": "web/src/aronia.gen.ts" }, "dev": { "web": "web" } }
            """, ("web/package.json", """{ "dependencies": { "@aronia-cms/react": "0.0.0-aronia" } }"""));
        var reactSkill = await SkillAsync(cli, reactProject);
        Assert.Contains("from \"@aronia-cms/react\"", reactSkill, StringComparison.Ordinal);
        Assert.Contains("usePage()", reactSkill, StringComparison.Ordinal);
        Assert.DoesNotContain("from \"@aronia-cms/tanstack-start\"", reactSkill, StringComparison.Ordinal);

        var astro = Project(cli, "astro", """
            { "environments": { "local": { "url": "http://localhost" } }, "model": "Site.Model", "codegen": { "output": "web/src/aronia.gen.ts" }, "dev": { "web": "web" } }
            """, ("web/package.json", """{ "dependencies": { "@aronia-cms/astro": "0.0.0-aronia" } }"""));
        var astroSkill = await SkillAsync(cli, astro);
        Assert.Contains("In this Astro project", astroSkill, StringComparison.Ordinal);
        Assert.Contains("pageOf(Astro.locals)", astroSkill, StringComparison.Ordinal);
        Assert.Contains("editableFor(Astro.locals.aronia.preview)", astroSkill, StringComparison.Ordinal);
        Assert.Contains("ComponentViews<", astroSkill, StringComparison.Ordinal);
        Assert.Contains("componentEdit(of, field, key, sys, active)", astroSkill, StringComparison.Ordinal);
        Assert.Contains("sys.alternates", astroSkill, StringComparison.Ordinal);
        Assert.Contains("client.q.singleton(\"menu\"", astroSkill, StringComparison.Ordinal);
        Assert.Contains("siteSettings", astroSkill, StringComparison.Ordinal);
        Assert.DoesNotContain("usePage()", astroSkill, StringComparison.Ordinal);
        Assert.DoesNotContain("@inherits ComponentView<", astroSkill, StringComparison.Ordinal);

        var razor = Project(cli, "razor", """
            { "environments": { "local": { "url": "http://localhost" } }, "model": "Site.Model", "dev": { "host": "Site.Cms" } }
            """, ("Site.Cms/Site.Cms.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web"><ItemGroup><PackageReference Include="Aronia.Razor" /></ItemGroup></Project>"""));
        var razorSkill = await SkillAsync(cli, razor);
        Assert.Contains("In this Razor project", razorSkill, StringComparison.Ordinal);
        Assert.Contains("@inherits ComponentView<", razorSkill, StringComparison.Ordinal);
        Assert.Contains("Edit(v => v.", razorSkill, StringComparison.Ordinal);
        Assert.Contains("Page?.Page.Id", razorSkill, StringComparison.Ordinal);
        Assert.Contains("Request.Site.SingletonAsync<Menu>(\"main\")", razorSkill, StringComparison.Ordinal);
        Assert.Contains("Request.Site.SingletonAsync<SiteSettings>()", razorSkill, StringComparison.Ordinal);
        Assert.DoesNotContain("usePage()", razorSkill, StringComparison.Ordinal);
        Assert.DoesNotContain("pageOf(Astro.locals)", razorSkill, StringComparison.Ordinal);

        var headless = Project(cli, "headless", """
            { "environments": { "local": { "url": "http://localhost" } }, "model": "Site.Model", "dev": { "host": "Site.Cms" } }
            """, ("Site.Cms/Site.Cms.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web" />"""));
        var headlessSkill = await SkillAsync(cli, headless);
        Assert.Contains("## The front end", headlessSkill, StringComparison.Ordinal);
        Assert.DoesNotContain("```tsx", headlessSkill, StringComparison.Ordinal);
        Assert.DoesNotContain("```astro", headlessSkill, StringComparison.Ordinal);
        Assert.DoesNotContain("```razor", headlessSkill, StringComparison.Ordinal);

        var unknown = Project(cli, "unknown", """
            { "environments": { "local": { "url": "http://localhost" } }, "model": "Site.Model", "codegen": { "output": "web/src/aronia.gen.ts" }, "dev": { "web": "web" } }
            """, ("web/package.json", """{ "dependencies": { "@aronia-cms/client": "0.0.0-aronia" } }"""));
        var unknownSkill = await SkillAsync(cli, unknown);
        Assert.Contains("## The front end", unknownSkill, StringComparison.Ordinal);
        Assert.DoesNotContain("```tsx", unknownSkill, StringComparison.Ordinal);
        Assert.DoesNotContain("```astro", unknownSkill, StringComparison.Ordinal);
        Assert.DoesNotContain("```razor", unknownSkill, StringComparison.Ordinal);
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
        var warnings = installed.Envelope["meta"]!["warnings"]!.AsArray();
        var warning = Assert.Single(warnings);
        Assert.Contains("agent started at the repository root won't find", (string)warning!, StringComparison.Ordinal);
        Assert.Contains("dotnet aronia skill install --out ../.claude/skills/aronia", (string)warning!, StringComparison.Ordinal);

        // The exact command it names writes the skill at the repository's root.
        var atRoot = (await cli.RunAsync("skill", "install", "--out", "../.claude/skills/aronia")).Ok();
        Assert.True(File.Exists(Path.Combine(repo, ".claude", "skills", "aronia", "SKILL.md")));
        Assert.DoesNotContain(atRoot.Envelope["meta"]!["warnings"]!.AsArray().Select(w => (string?)w), w => w?.Contains("won't find", StringComparison.Ordinal) == true);

        // A project at the repository root has no such warning.
        var root = Project(cli, "own", Local);
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        cli.WorkingDirectory = root;
        var own = (await cli.RunAsync("skill", "install")).Ok();
        Assert.DoesNotContain(own.Envelope["meta"]!["warnings"]!.AsArray().Select(w => (string?)w), w => w?.Contains("won't find", StringComparison.Ordinal) == true);

        // --out names the folder itself, so it conflicts with --user and --repo.
        var conflict = await cli.RunAsync("skill", "install", "--out", "x", "--user");
        Assert.Equal(1, conflict.Exit);
        Assert.Equal("usage", (string?)conflict.Problem["code"]);
    }
}
