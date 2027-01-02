using Microsoft.Extensions.Options;

namespace Aronia.Media.Thumbnails;

/// <summary>Where the programs that make thumbnails are, and how long one may run (<c>Aronia:Media:Thumbnails</c>).</summary>
public sealed class ThumbnailOptions
{
    /// <summary>The configuration section the options are read from.</summary>
    public const string Section = "Aronia:Media:Thumbnails";

    /// <summary>ffmpeg, for videos: a path, or a name looked up in <c>PATH</c>. Empty: videos get no thumbnails.</summary>
    public string? Ffmpeg { get; set; } = "ffmpeg";

    /// <summary>Poppler's pdftoppm, for PDFs: a path, or a name looked up in <c>PATH</c>. Empty: PDFs get no thumbnails.</summary>
    public string? Pdftoppm { get; set; } = "pdftoppm";

    /// <summary>The longest <see cref="Timeout"/>: a program holds one of the few places for thumbnails while it runs.</summary>
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromMinutes(10);

    /// <summary>How long a program may take over one file before it is stopped (default 30 seconds, at most <see cref="MaxTimeout"/>).</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);
}

internal sealed class ThumbnailOptionsValidator : IValidateOptions<ThumbnailOptions>
{
    public ValidateOptionsResult Validate(string? name, ThumbnailOptions options) =>
        options.Timeout <= TimeSpan.Zero || options.Timeout > ThumbnailOptions.MaxTimeout
            ? ValidateOptionsResult.Fail($"{ThumbnailOptions.Section}:Timeout ({options.Timeout}) must be positive and at most {ThumbnailOptions.MaxTimeout}.")
            : ValidateOptionsResult.Success;
}
