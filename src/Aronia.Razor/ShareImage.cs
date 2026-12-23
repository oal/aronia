namespace Aronia.Razor;

/// <summary>
/// The image a link to the page shows, for <see cref="PageHead.Image"/> (docs/spec/07-frontend.md#the-razor-front-end-m19):
/// <c>ShareImageOf(Entry.Hero, "card")</c> makes one from an image of the model.
/// </summary>
/// <param name="Url">Its URL: a relative path is made absolute on the site's origin; an absolute URL is kept.</param>
/// <param name="Alt">Its text alternative.</param>
/// <param name="Width">Its width in pixels, as it is rendered.</param>
/// <param name="Height">Its height in pixels, as it is rendered.</param>
public sealed record ShareImage(string Url, string? Alt = null, int? Width = null, int? Height = null);
