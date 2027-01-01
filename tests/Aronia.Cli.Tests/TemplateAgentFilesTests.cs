using System.Text.Json;
using Aronia.Cli;
using Aronia.Cli.Output;
using Aronia.Cli.Skill;

namespace Aronia.Cli.Tests;

/// <summary>
/// The template's files for coding agents (docs/spec/11-dx-testing.md#project-template): a short handwritten AGENTS.md
/// with the generated block, CLAUDE.md importing it, and one stored skill copied into both folders.
/// </summary>
public sealed class TemplateAgentFilesTests
{
    private const string Template = "templates/Aronia.Templates/content/aronia";

    private static string FilePath(params string[] parts) => Repo.PathOf([Template, .. parts]);

    [Fact]
    public void The_template_has_a_short_handwritten_agents_file_followed_by_the_current_block()
    {
        var agents = File.ReadAllText(FilePath("AGENTS.md"));
        // The block was generated for a .NET tool (`dotnet aronia …`) at the placeholder version the template stamps.
        Invocation.Use(new CliContext { Out = TextWriter.Null, Error = TextWriter.Null, IsTerminal = false, WorkingDirectory = Repo.Root, ProcessPath = "/usr/lib/dotnet/dotnet" });
        var generated = AgentsDocument.Generate();
        var normalized = agents.Replace("0.0.0-aronia", CliOutput.Version, StringComparison.Ordinal);
        Assert.Equal(AgentsBlockState.Current, AgentsDocument.State(normalized, generated).State);
        Assert.True(agents.IndexOf("<!-- aronia:begin", StringComparison.Ordinal) > 0, "the handwritten part comes before the block");
        foreach (var marker in new[] { "<!--#elseif (tanstack) -->", "<!--#elseif (astro) -->", "<!--#if (razor) -->", "<!--#if (sqlite) -->", "<!--#if (blog) -->" })
        {
            Assert.Contains(marker, agents, StringComparison.Ordinal);
        }
        foreach (var word in new[] { "AroniaStarter.Model/", "AroniaStarter.Cms/", "AroniaStarter.Tests/", "AroniaStarter.AppHost/", "seed/plan.yaml", "dotnet tool restore", "dotnet aronia dev", "dotnet test" })
        {
            Assert.Contains(word, agents, StringComparison.Ordinal);
        }
        foreach (var frontend in new[] { "tanstack", "astro", "razor", "none" })
        {
            foreach (var starter in new[] { "minimal", "blog" })
            {
                foreach (var storage in new[] { "postgres", "sqlite" })
                {
                    var resolved = Resolve(agents, frontend, starter, storage);
                    Assert.DoesNotContain("<!--#", resolved, StringComparison.Ordinal);
                    Assert.True(System.Text.Encoding.UTF8.GetByteCount(resolved) < 7000,
                        $"the template's AGENTS.md for {frontend}/{starter}/{storage} is {System.Text.Encoding.UTF8.GetByteCount(resolved)} bytes");
                    Assert.Equal(AgentsBlockState.Current,
                        AgentsDocument.State(resolved.Replace("0.0.0-aronia", CliOutput.Version, StringComparison.Ordinal), generated).State);
                    Assert.Contains("dotnet aronia docs search", resolved, StringComparison.Ordinal);
                }
            }
        }
        Assert.Equal("@AGENTS.md\n", File.ReadAllText(FilePath("CLAUDE.md")));
    }

    private static string Resolve(string text, string frontend, string starter, string storage)
    {
        var symbols = new HashSet<string> { frontend, starter, storage };
        if (frontend == "none")
        {
            symbols.Add("none");
        }
        var lines = new List<string>();
        var active = new Stack<(bool ParentActive, bool BranchActive)>();
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("<!--#if ", StringComparison.Ordinal))
            {
                var parent = active.Count == 0 || (active.Peek().ParentActive && active.Peek().BranchActive);
                var condition = Condition(trimmed, "<!--#if ", symbols);
                active.Push((parent, condition));
            }
            else if (trimmed.StartsWith("<!--#elseif ", StringComparison.Ordinal))
            {
                var top = active.Pop();
                active.Push((top.ParentActive, !top.BranchActive && Condition(trimmed, "<!--#elseif ", symbols)));
            }
            else if (trimmed == "<!--#else -->")
            {
                var top = active.Pop();
                active.Push((top.ParentActive, !top.BranchActive));
            }
            else if (trimmed == "<!--#endif -->")
            {
                active.Pop();
            }
            else if (active.Count == 0 || (active.Peek().ParentActive && active.Peek().BranchActive))
            {
                lines.Add(line);
            }
        }
        return string.Join("\n", lines);
    }

    private static bool Condition(string line, string prefix, HashSet<string> symbols)
    {
        var expression = line[prefix.Length..];
        expression = expression[..expression.IndexOf(')')];
        expression = expression.TrimStart('(').Trim();
        if (expression.StartsWith('!'))
        {
            return !symbols.Contains(expression[1..]);
        }
        return symbols.Contains(expression);
    }

    [Fact]
    public void The_template_stamps_the_block_and_copies_the_one_stored_skill_to_both_folders()
    {
        var csproj = File.ReadAllText(FilePath("..", "..", "Aronia.Templates.csproj"));
        Assert.Contains("content/aronia/AGENTS.md", csproj, StringComparison.Ordinal);
        Assert.Contains("StampTo=\"aronia/AGENTS.md\"", csproj, StringComparison.Ordinal);

        using var json = JsonDocument.Parse(File.ReadAllText(FilePath(".template.config", "template.json")));
        var symbols = json.RootElement.GetProperty("symbols");
        Assert.Equal("true", symbols.GetProperty("skill").GetProperty("defaultValue").GetString());
        Assert.Contains("AGENTS.md", symbols.GetProperty("skill").GetProperty("description").GetString(), StringComparison.Ordinal);
        var sources = json.RootElement.GetProperty("sources").EnumerateArray().ToList();
        Assert.Contains(sources, source =>
            source.TryGetProperty("source", out var from) && from.GetString() == "./.claude/skills/aronia/"
            && source.GetProperty("target").GetString() == "./.agents/skills/aronia/"
            && source.TryGetProperty("condition", out var condition) && condition.GetString()!.Contains("skill", StringComparison.Ordinal));
        Assert.Contains(sources, source =>
            source.TryGetProperty("source", out var from) && from.GetString() == "./starters/blog/.claude/skills/aronia/"
            && source.GetProperty("target").GetString() == "./.agents/skills/aronia/"
            && source.TryGetProperty("condition", out var condition) && condition.GetString()!.Contains("blog", StringComparison.Ordinal));
        Assert.False(Directory.Exists(FilePath(".agents")), "the template stores the skill only in .claude/skills/aronia and copies it");
        Assert.True(File.Exists(FilePath(".claude", "skills", "aronia", "SKILL.md")));
        Assert.True(File.Exists(FilePath("starters", "blog", ".claude", "skills", "aronia", "SKILL.md")));
    }
}
