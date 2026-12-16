using Aronia.Plans;
using Aronia.Reading;

namespace Aronia.Core.Tests;

public sealed class PlanValuesTests
{
    private sealed record Product(string Name, string SKU, string SEOTitle);

    [Fact]
    public void A_fields_key_is_the_manifests_camel_case_of_its_name()
    {
        Assert.Equal(["name", "sku", "seoTitle"], [PlanValues.KeyOf((Product p) => p.Name), PlanValues.KeyOf((Product p) => p.SKU), PlanValues.KeyOf((Product p) => p.SEOTitle)]);
    }

    private enum Market { USA, NorthAmerica, [EnumKey("csharp")] CSharp }

    [Fact]
    public void An_enum_members_key_is_the_manifests()
    {
        Assert.Equal(["usa", "northAmerica", "csharp"], new[] { Market.USA, Market.NorthAmerica, Market.CSharp }.Select(m => (string?)PlanValues.ToJson(m, null!)));
    }

    [Theory]
    [InlineData("Author", "author")]
    [InlineData("SEOAuthor", "seoAuthor")]
    [InlineData("SeoAuthor", "seoAuthor")]
    [InlineData("seoAuthor", "seoAuthor")]
    [InlineData("SKU", "sku")]
    public void An_include_names_a_field_by_its_property_or_its_key(string name, string key) => Assert.Equal(key, ReadModel.FieldKey(name));

    [Theory]
    [InlineData("author", "Author")]
    [InlineData("seoAuthor", "SeoAuthor")]
    [InlineData("iOSAuthor", "iOSAuthor")]
    [InlineData("aB", "aB")]
    public void The_name_a_message_suggests_gives_the_key_again(string key, string name)
    {
        Assert.Equal(name, ReadModel.PropertyName(key));
        Assert.Equal(key, ReadModel.FieldKey(name));
    }
}
