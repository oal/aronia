using Aronia;

namespace Example.Model;

/// <summary>The content model of this assembly. The source generator implements it. Image presets are requested in select (hero:card).</summary>
[ImagePreset("card", Width = 640, Height = 360), ImagePreset("thumb", Width = 160, Height = 160, Formats = [ImageFormat.Webp])]
public sealed partial class ExampleModel : IContentModel;

/// <summary>
/// The sample site: English and Norwegian. English, the default locale, has no prefix ("/hello-world"); Norwegian
/// pages sit under "/nb". Entries returned by reference fall back from nb to en.
/// </summary>
[Site("main", "en", "nb", UrlStrategy = UrlStrategy.LocalePrefixExceptDefault)]
public sealed partial class MainSite : ISite;
