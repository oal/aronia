using Aronia;
using Aronia.Forms;

namespace Aronia.FormsPackageModel;

/// <summary>The model that includes only the forms package's types and one page, writing the package's manifest.</summary>
[ContentModel(Include = typeof(IFormInput))]
public sealed partial class FormsOnlyModel : IContentModel;

/// <summary>The site the package's manifest names.</summary>
[Site("main", "en")]
public sealed partial class MainSite : ISite;

/// <summary>The one page: a form's page after sending needs a page type to refer to.</summary>
[Page("page"), Localized]
public sealed partial record AnyPage : IPage<AnyPage>
{
    [Title]
    public required string Heading { get; init; }
}
