using System.Text.Json.Nodes;
using Aronia.Cli.Plans;

namespace Aronia.Cli.Tests;

/// <summary><c>export --into</c> keeps a YAML plan's text for the steps that didn't change (<see cref="PlanText"/>).</summary>
public sealed class PlanTextTests
{
    private static JsonArray Steps(string yaml) => (JsonArray)((JsonObject)Yaml.Parse(yaml, "plan.yaml")!)["steps"]!;

    [Theory]
    [InlineData("version: 1\nsteps:\n  # First.\n  - create: a   # inline\n    fields: { x: \"1, 2\" }\n\n  # Second.\n  - create: b\n# Trailing.\npublish: true\n")]
    [InlineData("steps:\n- create: a\n  fields: { x: 1 }\n- create: b\npublish: true")]
    public void Unchanged_steps_are_written_as_they_were_and_changed_ones_under_their_comments(string yaml)
    {
        var steps = Steps(yaml);
        var text = PlanText.Split(yaml, steps, "plan.yaml")!;
        Assert.Equal(yaml.EndsWith('\n') ? yaml : yaml + "\n", text.Write([((JsonObject)steps[0]!, 0), ((JsonObject)steps[1]!, 1)], out var dropped));
        Assert.False(dropped);

        // b changed, a new step after it, a dropped: a's comments go with it.
        var changed = new JsonObject { ["create"] = "b", ["fields"] = new JsonObject { ["y"] = 2 } };
        var written = text.Write([(changed, 1), (new JsonObject { ["create"] = "c" }, null)], out _);
        Assert.DoesNotContain("create: a", written, StringComparison.Ordinal);
        Assert.Equal(changed.ToJsonString(), Steps(written)[0]!.ToJsonString());
        Assert.Equal("c", (string?)Steps(written)[1]!["create"]);
        Assert.Contains("publish: true", written, StringComparison.Ordinal);
        if (yaml.Contains("# Second.", StringComparison.Ordinal))
        {
            Assert.Contains("  # Second.\n  - create: b\n    fields: { y: 2 }\n  - create: c\n# Trailing.\n", written, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_comment_inside_a_changed_step_is_reported_and_text_it_cant_split_is_refused()
    {
        var yaml = "steps:\n  - create: a\n    # Why a.\n    fields:\n      body: |\n        # A heading, not a comment\n";
        var steps = Steps(yaml);
        PlanText.Split(yaml, steps, "plan.yaml")!.Write([(new JsonObject { ["create"] = "a" }, 0)], out var dropped);
        Assert.True(dropped);
        var literal = "steps:\n  - create: a\n    fields:\n      body: |\n        # A heading, not a comment\n";
        PlanText.Split(literal, Steps(literal), "plan.yaml")!.Write([(new JsonObject { ["create"] = "a" }, 0)], out var none);
        Assert.False(none);
        Assert.Null(PlanText.Split("steps: [{ create: a }]\n", Steps("steps: [{ create: a }]\n"), "plan.yaml"));
    }
}
