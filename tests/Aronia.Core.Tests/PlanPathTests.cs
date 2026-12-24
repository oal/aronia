using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Plans;

namespace Aronia.Core.Tests;

/// <summary>The places a plan check reports: written, compared and told apart as the JSON Pointers they stand for.</summary>
public sealed class PlanPathTests
{
    private static readonly string[] Pointers =
    [
        "", "/steps", "/steps/0", "/steps/0/fields", "/steps/0/fields/a", "/steps/0/fields/a/b", "/steps/0/fields/a!", "/steps/0/fields/a0", "/steps/0/fields/ab",
        "/steps/0/fields/a~1b", "/steps/0/fields/a~0b", "/steps/0/fields/", "/steps/0/fields//a", "/steps/1", "/steps/10/fields", "/steps/2",
    ];

    [Fact]
    public void A_pointer_is_written_as_it_was_given()
    {
        Assert.All(Pointers, p => Assert.Equal(p, PlanPath.Root.Append(p).ToString()));
        Assert.Equal("/steps/3/a~1b~0c", PlanPath.Root.Property("steps").Item(3).Property("a/b~c").ToString());
    }

    [Fact]
    public void Places_are_ordered_as_their_pointers_are()
    {
        foreach (var a in Pointers)
        {
            foreach (var b in Pointers)
            {
                Assert.Equal(Math.Sign(string.CompareOrdinal(a, b)), Math.Sign(PlanPath.Compare(PlanPath.Root.Append(a), PlanPath.Root.Append(b))));
            }
        }
    }

    [Fact]
    public void Places_are_the_same_by_their_whole_names_however_they_were_reached()
    {
        Assert.Equal(PlanPath.Root.Append("/steps/3/a~1b").Hash, PlanPath.Root.Property("steps").Item(3).Property("a/b").Hash);
        var name = new string('n', 300);
        var (one, two) = (PlanPath.Root.Property(name + "1"), PlanPath.Root.Property(name + "2"));
        Assert.Equal(one.ToString(), two.ToString());
        Assert.NotEqual(one.Hash, two.Hash);
        Assert.NotEqual(one.HashWith("ab", "c"), one.HashWith("a", "bc"));
    }

    [Fact]
    public void A_long_text_is_shortened_between_whole_characters()
    {
        Assert.Equal("abc", PlanPath.Shorten("abc", 3));
        Assert.Equal("abc…", PlanPath.Shorten("abcd", 3));
        Assert.Equal("ab…", PlanPath.Shorten("ab😀", 3));
        Assert.Equal("ab…", PlanPath.Shorten("ab~1", 3));
    }

    [Fact]
    public void Reading_a_value_stops_when_the_caller_has_gone()
    {
        using var gone = new CancellationTokenSource();
        gone.Cancel();
        var normalizer = new ValueNormalizer(TestSchemas.Schema) { Cancellation = gone.Token };
        Assert.Throws<OperationCanceledException>(() => normalizer.Normalize(TestSchemas.Article.Fields[0], JsonValue.Create("x"), "/fields/x"));
    }
}
