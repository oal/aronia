namespace Aronia.Assets;

// The built-in asset types. A model includes one in its manifest when a field references it (Asset<Image>, or an
// interface such as IImage that it implements). The bytes are an invariant `blob` field naming an uploaded blob
// (docs/spec/03-content-model.md#assets); the rest are the editorial fields around it. They live in their own namespace
// so that `File` never shadows System.IO.File in code that imports Aronia.

/// <summary>The built-in image asset type. Alt text and caption are localized.</summary>
[Asset("image"), Localized]
public sealed record Image : IImage
{
    /// <summary>The uploaded bytes, with the file name and focal point (invariant: the same in every locale).</summary>
    [Invariant]
    public AssetBlob? Blob { get; init; }

    /// <summary>The text alternative, for people who can't see the image.</summary>
    [Title, Display("Alt text")]
    public string? Alt { get; init; }

    /// <summary>The picture is only decoration: no text alternative is needed, and front ends render <c>alt=""</c>.</summary>
    [Invariant, Display("Decorative", Description = "The picture is only decoration, so it needs no alt text.")]
    public bool Decorative { get; init; }

    public string? Caption { get; init; }
}

/// <summary>The built-in video asset type.</summary>
[Asset("video"), Localized]
public sealed record Video : IVideo
{
    /// <summary>The uploaded bytes, with the file name and focal point (invariant: the same in every locale).</summary>
    [Invariant]
    public AssetBlob? Blob { get; init; }

    [Title]
    public string? Title { get; init; }

    public string? Caption { get; init; }
}

/// <summary>The built-in audio asset type.</summary>
[Asset("audio"), Localized]
public sealed record Audio : IAudio
{
    /// <summary>The uploaded bytes, with the file name and focal point (invariant: the same in every locale).</summary>
    [Invariant]
    public AssetBlob? Blob { get; init; }

    [Title]
    public string? Title { get; init; }

    public string? Caption { get; init; }
}

/// <summary>The built-in file (document) asset type.</summary>
[Asset("file"), Localized]
public sealed record File : IFile
{
    /// <summary>The uploaded bytes, with the file name and focal point (invariant: the same in every locale).</summary>
    [Invariant]
    public AssetBlob? Blob { get; init; }

    [Title]
    public string? Title { get; init; }

    public string? Description { get; init; }
}
