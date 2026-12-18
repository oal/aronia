using Aronia;

// Members-only content (docs/spec/09-security.md#visibility-m20): a group editors can make sections readable to.
[assembly: VisibilityGroup("members", Label = "Members", Description = "Readers with a membership")]

namespace Example.Model;

/// <summary>The content model of this assembly. The source generator implements it. Image presets are requested in select (hero:card).</summary>
[ImagePreset("card", Width = 640, Height = 360), ImagePreset("thumb", Width = 160, Height = 160, Formats = [ImageFormat.Webp])]
public sealed partial class ExampleModel : IContentModel;

/// <summary>
/// The sample site: English and Norwegian. English, the default locale, has no prefix ("/about"); Norwegian
/// pages sit under "/nb". Entries returned by reference fall back from nb to en. The admin names it by its label.
/// </summary>
[Site("main", "en", "nb", UrlStrategy = UrlStrategy.LocalePrefixExceptDefault), Display("Example")]
public sealed partial class MainSite : ISite;
