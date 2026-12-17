namespace Aronia.GraphQL;

/// <summary>
/// GraphQL's limits and switches (<c>Aronia:GraphQL</c>, docs/spec/06-api.md#graphql). The document's size is checked
/// before it is parsed (length, then tokens, nodes and fields as the parser reads it), its shape before it is validated
/// (aliases, selections with fragments expanded, depth), and what it asks the engine for after its variables are bound
/// (root fields, page sizes, expansion depth and the cost budget), so neither a large document nor a variable can buy
/// more work than these allow.
/// </summary>
public sealed class GraphQLOptions
{
    /// <summary>The longest document, in characters (default 16 384), checked before parsing.</summary>
    public int MaxDocumentLength { get; set; } = 16_384;

    /// <summary>The most lexical tokens the parser reads (default 4 000).</summary>
    public int MaxTokens { get; set; } = 4_000;

    /// <summary>The most syntax nodes the parser builds (default 4 000).</summary>
    public int MaxNodes { get; set; } = 4_000;

    /// <summary>The most field selections a document may write (default 500).</summary>
    public int MaxFields { get; set; } = 500;

    /// <summary>The most field selections once fragments are expanded where they are spread (default 1 000).</summary>
    public int MaxSelections { get; set; } = 1_000;

    /// <summary>The most aliases a document may write (default 64).</summary>
    public int MaxAliases { get; set; } = 64;

    /// <summary>The deepest selection set, counting from the root fields (default 16).</summary>
    public int MaxDepth { get; set; } = 16;

    /// <summary>The most root fields one operation runs (default 10, a batch's count).</summary>
    public int MaxRootFields { get; set; } = 10;

    /// <summary>
    /// The most work one operation may ask for, summed over its root fields after variables are bound (default 10 000):
    /// each root field costs the entries it may return (1 for <c>resolve</c>, <c>entry</c> and a singleton; <c>first</c>,
    /// or the default page size, for a listing or search; an estimate per level for a tree) times what each entry expands
    /// (1, plus for each expanded reference its own cost, times 10 for a list of references). Counts by a field's values
    /// cost 1 000 each for reading every entry that matches, plus the values they may return.
    /// </summary>
    public int CostBudget { get; set; } = 10_000;

    /// <summary>
    /// Whether <c>__schema</c> and <c>__type</c> are answered (from the generated schema). The host turns it on in
    /// development only; elsewhere front ends read the committed <c>aronia.graphql</c>.
    /// </summary>
    public bool Introspection { get; set; }

    /// <summary>
    /// Whether ad-hoc documents run (the host: in development; elsewhere only with a read or preview token on a site that
    /// enables them, <c>Aronia:GraphQL:Sites:{site}:AdHoc</c>). Trusted documents come with M9-B2.
    /// </summary>
    public bool AdHoc { get; set; }

    /// <summary>Per site: whether ad-hoc documents run there with a read or preview token outside development.</summary>
    public Dictionary<string, GraphQLSiteOptions> Sites { get; } = new(StringComparer.Ordinal);
}

/// <summary>A site's GraphQL settings (<c>Aronia:GraphQL:Sites:{site}</c>).</summary>
public sealed class GraphQLSiteOptions
{
    /// <summary>Ad-hoc documents run on this site with a read or preview token, outside development too (default off).</summary>
    public bool AdHoc { get; set; }
}
