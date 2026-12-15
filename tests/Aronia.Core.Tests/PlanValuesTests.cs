using Aronia.Plans;

namespace Aronia.Core.Tests;

public sealed class PlanValuesTests
{
    private sealed record Product(string Name, string SKU, string SEOTitle);

    [Fact]
    public void A_fields_key_is_the_manifests_camel_case_of_its_name()
    {
        Assert.Equal(["name", "sku", "seoTitle"], [PlanValues.KeyOf((Product p) => p.Name), PlanValues.KeyOf((Product p) => p.SKU), PlanValues.KeyOf((Product p) => p.SEOTitle)]);
    }
}
