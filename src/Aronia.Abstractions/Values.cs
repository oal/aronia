using System.Text.RegularExpressions;

namespace Aronia;

/// <summary>
/// A URL segment: lowercase letters and digits separated by single hyphens (<c>hello-world</c>). The format is checked
/// when a publish is validated, so a draft may hold anything.
/// </summary>
public readonly partial record struct Slug(string Value)
{
    public static implicit operator string(Slug slug) => slug.Value;

    public static implicit operator Slug(string value) => new(value);

    /// <summary>Whether the value is a valid slug.</summary>
    public bool IsValid => Value is not null && Pattern().IsMatch(Value);

    public override string ToString() => Value;

    [GeneratedRegex(@"^[a-z0-9]+(?:-[a-z0-9]+)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}

/// <summary>A point on the earth: latitude (−90 to 90) and longitude (−180 to 180), in degrees.</summary>
public readonly record struct GeoPoint(double Lat, double Lng);

/// <summary>Where an image's subject is, as fractions of its width and height from the top left (0 to 1): crops keep it in view.</summary>
public readonly record struct FocalPoint(double X, double Y);

/// <summary>
/// An asset's blob (the <c>blob</c> field kind of the built-in asset types): the uploaded bytes by their SHA-256, the
/// file name the asset is served under, and an editor's focal point. Media type, size and dimensions come from the blob
/// when the value is saved (what a client sends for them is ignored).
/// </summary>
public sealed record AssetBlob(string Sha256)
{
    /// <summary>The file name in the asset's URL (<c>hero.jpg</c>); the upload's name by default.</summary>
    public string? Name { get; init; }

    public FocalPoint? FocalPoint { get; init; }

    public string? MediaType { get; init; }

    public long? Size { get; init; }

    public int? Width { get; init; }

    public int? Height { get; init; }

    /// <summary>Seconds, for video and audio when the host could read it.</summary>
    public double? Duration { get; init; }
}
