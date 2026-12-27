using Aronia;
using Aronia.TestPackage;

namespace Aronia.PackageModel;

/// <summary>The model bringing the survey package's types together with the site's own component.</summary>
[ContentModel(Include = typeof(SurveyForm))]
public sealed partial class PackageSiteModel : IContentModel;

/// <summary>The site that serves package content.</summary>
[Site("main", "en")]
public sealed partial class MainSite : ISite;

/// <summary>A component the site adds to the survey's input list, alongside the package's own.</summary>
[Component("surveyNote")]
public sealed partial record SurveyNote : ISurveyInput
{
    public required string Text { get; init; }
}
