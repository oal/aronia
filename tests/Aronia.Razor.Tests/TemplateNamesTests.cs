namespace Aronia.Razor.Tests;

public sealed class TemplateNamesTests
{
    private sealed record Seo(string OGTitle);

    private sealed record Product(string Name, string SKU, Seo SEO);

    [Fact]
    public void A_fields_path_is_made_of_the_manifests_keys()
    {
        Assert.Equal("name", TemplateNames.PathOf((Product p) => p.Name));
        Assert.Equal("sku", TemplateNames.PathOf((Product p) => p.SKU));
        Assert.Equal("seo.ogTitle", TemplateNames.PathOf((Product p) => p.SEO.OGTitle));
        Assert.Equal("seoTitle", TemplateNames.Field("seoTitle"));
    }
}
