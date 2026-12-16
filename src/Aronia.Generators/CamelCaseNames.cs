namespace Aronia.Generators;

/// <summary>The key a C# name gets. Aronia.Razor.Analyzers compiles this file too.</summary>
internal static class CamelCaseNames
{
    /// <summary>The same camelCase rule as System.Text.Json's naming policy, so keys match the wire: <c>SKU</c> is <c>sku</c>, <c>SEOTitle</c> is <c>seoTitle</c>.</summary>
    public static string Of(string name)
    {
        if (string.IsNullOrEmpty(name) || !char.IsUpper(name[0]))
        {
            return name;
        }
        var chars = name.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (i == 1 && !char.IsUpper(chars[i]))
            {
                break;
            }
            var hasNext = i + 1 < chars.Length;
            if (i > 0 && hasNext && !char.IsUpper(chars[i + 1]))
            {
                break;
            }
            chars[i] = char.ToLowerInvariant(chars[i]);
        }
        return new string(chars);
    }
}
