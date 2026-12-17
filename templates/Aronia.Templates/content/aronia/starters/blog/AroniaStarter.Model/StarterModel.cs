using Aronia;

namespace AroniaStarter.Model;

/// <summary>
/// The content model of this assembly. The source generator implements it and writes aronia.schema.json. A preset is a crop
/// the templates ask for by name; the host makes it in the sizes and formats browsers want.
/// </summary>
[ImagePreset("photo", Width = 1200, Height = 800)]
public sealed partial class StarterModel : IContentModel;

/// <summary>
/// The site. Add locales here (<c>[Site("main", "en", "nb")]</c>) and the pages' routes follow. The search page is the app's own
/// and has one address, in English: give it one per locale too (BlogEndpoints.cs), and link to that from the layout.
/// </summary>
[Site("main", "en")]
public sealed partial class MainSite : ISite;
