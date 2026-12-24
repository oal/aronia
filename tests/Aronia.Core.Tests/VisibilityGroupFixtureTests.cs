using System.Text.Json;
using Aronia.Content;
using Aronia.Operations.Tokens;

namespace Aronia.Core.Tests;

/// <summary>
/// The shared names in tests/fixtures/visibility, also run by the client's tests (<c>packages/client/test/visibility.test.ts</c>):
/// what the client sends in <c>Aronia-Visitor-Groups</c> is what a read token can be given.
/// </summary>
public sealed class VisibilityGroupFixtureTests
{
    [Fact]
    public void A_read_token_takes_the_groups_the_client_sends()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "Aronia.slnx")))
        {
            root = root.Parent ?? throw new InvalidOperationException("The repository root (Aronia.slnx) wasn't found.");
        }
        using var names = JsonDocument.Parse(File.ReadAllText(Path.Combine(root.FullName, "tests", "fixtures", "visibility", "groups.json")));
        foreach (var (kind, valid) in new[] { ("valid", true), ("invalid", false) })
        {
            foreach (var name in names.RootElement.GetProperty(kind).EnumerateArray().Select(n => n.GetString()!))
            {
                var token = new CreateToken { Kind = "read", Name = "Site server", Site = "main", Groups = [name] };
                Assert.True(valid == !token.Validate().Any(), JsonSerializer.Serialize(name));
            }
        }
    }

    [Theory]
    [InlineData("medlemmør")]
    [InlineData("会員")]
    public void A_visibility_refuses_a_name_outside_ascii_and_names_it(string name)
    {
        var refused = Assert.Throws<ArgumentException>(() => VisibilityRule.Of([name]));
        Assert.Contains($"'{name}'", refused.Message, StringComparison.Ordinal);
    }

}
