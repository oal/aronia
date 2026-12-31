using Aronia;
using Aronia.Forms;

namespace Aronia.FormsModel;

/// <summary>The model bringing the forms package's types together with a site's own input and a page that refers to a form.</summary>
[ContentModel(Include = typeof(IFormInput))]
public sealed partial class FormsTestModel : IContentModel;

/// <summary>The site that serves forms in English and Norwegian.</summary>
[Site("main", "en", "nb")]
public sealed partial class MainSite : ISite;

/// <summary>Another site, for the rule that a form's page after sending is on the form's own site.</summary>
[Site("other", "en")]
public sealed partial class OtherSite : ISite;

/// <summary>A site whose locale has no messages until a site adds them.</summary>
[Site("swedish", "sv")]
public sealed partial class SwedishSite : ISite;

/// <summary>A page that may show a form.</summary>
[Page("formPage"), Localized]
public sealed partial record FormPage : IPage<FormPage>
{
    [Title]
    public required string Heading { get; init; }

    /// <summary>The optional reference to a form; the page needs the form's language, not its live state.</summary>
    [RequiresTargetLanguage]
    public Ref<FormEntry>? Form { get; init; }
}

/// <summary>A site's own form input: a code with a prefix the check asks for.</summary>
[Component("siteCodeInput")]
public sealed record SiteCodeInput : IFormInput
{
    public required string Label { get; init; }

    public string? HelpText { get; init; }

    [Invariant]
    public bool Required { get; init; }

    [Invariant]
    public string? Name { get; init; }

    [Invariant]
    public string? Prefix { get; init; }

    public string? Check(FormAnswer answer, FormCheckContext context)
    {
        if (Required && answer.IsEmpty)
        {
            return context.Messages.Required;
        }
        if (Prefix is { Length: > 0 } prefix && answer.Text is { Length: > 0 } text && !text.StartsWith(prefix, StringComparison.Ordinal))
        {
            return context.Locale.StartsWith("nb", StringComparison.OrdinalIgnoreCase)
                ? $"Koden må starte med {prefix}."
                : $"The code must start with {prefix}.";
        }
        return null;
    }
}
