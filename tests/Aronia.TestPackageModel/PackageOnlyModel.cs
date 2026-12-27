using Aronia;
using Aronia.TestPackage;

namespace Aronia.TestPackageModel;

/// <summary>The model that includes only the test package's types, writing the package's manifest.</summary>
[ContentModel(Include = typeof(SurveyForm))]
public sealed partial class PackageOnlyModel : IContentModel;

/// <summary>The site the package's temporary manifest names.</summary>
[Site("main", "en")]
public sealed partial class MainSite : ISite;
