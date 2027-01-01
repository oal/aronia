using Aronia.Cli.Output;
using Aronia.Cli.Skill;

namespace Aronia.Cli.Tests;

/// <summary>
/// The template's AGENTS.md (docs/spec/11-dx-testing.md#project-template): the generated block is current. Everything
/// else about the template's agent files is checked by check_skills in scripts/e2e-template.sh.
/// </summary>
public sealed class TemplateAgentFilesTests
{
    private const string Template = "templates/Aronia.Templates/content/aronia";

    [Fact]
    public void The_template_agents_file_ends_with_the_current_block()
    {
        var agents = File.ReadAllText(Repo.PathOf(Template, "AGENTS.md"));
        var generated = AgentsDocument.Generate();
        var normalized = agents.Replace("0.0.0-aronia", CliOutput.Version, StringComparison.Ordinal);
        Assert.Equal(AgentsBlockState.Current, AgentsDocument.State(normalized, generated).State);
        Assert.True(agents.IndexOf("<!-- aronia:begin", StringComparison.Ordinal) > 0, "the handwritten part comes before the block");
    }
}
