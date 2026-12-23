using Aronia.Query;

namespace Aronia.Core.Tests;

/// <summary>What <see cref="QueryOptions.Budget(IEnumerable{string}, string)"/> makes of the tags an answer collected.</summary>
public sealed class CacheTagBudgetTests
{
    private static readonly QueryOptions Options = new() { MaxTags = 4 };

    [Fact]
    public void Tags_have_one_order_however_they_were_collected()
    {
        string[] expected = ["a:2", "e:10", "e:9", "l:main:Article:en"];
        Assert.Equal(expected, Options.Budget(["e:9", "l:main:Article:en", "e:10", "a:2", "e:9"], "main"));
        Assert.Equal(expected, Options.Budget(["a:2", "e:10", "l:main:Article:en", "e:10", "e:9"], "main"));
    }

    [Fact]
    public void The_budget_counts_each_tag_once_and_its_own_tags_have_the_same_order()
    {
        Assert.Equal(["e:1", "e:2", "e:3", "e:4"], Options.Budget(["e:4", "e:1", "e:4", "e:3", "e:2", "e:1"], "main"));
        Assert.Equal(["s:main", "x:main"], Options.Budget(["e:5", "e:1", "e:4", "e:3", "e:2"], "main"));
        string[] both = ["s:docs", "s:main", "x:docs", "x:main"];
        Assert.Equal(both, Options.Budget(["e:5", "e:1", "e:4", "e:3", "e:2"], ["main", "docs"]));
        Assert.Equal(both, Options.Budget(["e:1", "e:2", "e:3", "e:4", "e:5"], ["docs", "main", "docs"]));
    }
}
