namespace Aronia.Content;

/// <summary>Limits on rich-text values (<c>Aronia:RichText</c>; docs/spec/06-api.md#field-patches).</summary>
public sealed class RichTextOptions
{
    /// <summary>
    /// The most rich-text nodes one part (a variant, or the invariant part) may hold across all its rich-text values,
    /// components' included (default 50 000): every document and every node in a <c>content</c> list. A write that would
    /// take a part past it is <c>validation</c>/<c>fieldInvalid</c> at the value that runs out, and <c>{ "$markdown" }</c>
    /// input stops converting as soon as its document passes what is left (<see cref="RichTextBudget"/>). At least 1.
    /// </summary>
    public int MaxNodes { get; set; } = RichTextValidator.DefaultMaxNodes;
}
