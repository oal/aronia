using Microsoft.AspNetCore.Components;
using Aronia.Media;
using Aronia.Schema;

namespace Aronia.Razor;

/// <summary>
/// An image of an entry as a responsive <c>&lt;picture&gt;</c> (docs/spec/07-frontend.md#images): the model's formats and the
/// host's widths, never wider than the file, with its size, its text alternative and its focal point. It asks only for what
/// the transform policy renders without a signature. A file the host doesn't transform (an SVG) is an <c>&lt;img&gt;</c>, and a
/// source without a file is nothing at all.
/// </summary>
public sealed partial class Picture : ComponentBase
{
    private ImageRules.Picture? _picture;

    [Inject]
    internal SchemaRegistry Registry { get; set; } = null!;

    [Inject]
    internal MediaOptions Media { get; set; } = null!;

    /// <summary>The image: an <c>Asset&lt;Image&gt;</c> field of an entry that was read.</summary>
    [Parameter, EditorRequired]
    public IAssetReference? Source { get; set; }

    /// <summary>The name of one of the model's image presets: its crop and its formats.</summary>
    [Parameter]
    public string? Preset { get; set; }

    /// <summary>How wide the image is shown, as the <c>sizes</c> attribute says it.</summary>
    [Parameter]
    public string Sizes { get; set; } = "100vw";

    /// <summary>The text alternative. Default: the asset's own, or empty when it has none or is marked decorative.</summary>
    [Parameter]
    public string? Alt { get; set; }

    /// <summary>Loads the image at once and first: for the largest one above the fold.</summary>
    [Parameter]
    public bool Priority { get; set; }

    /// <summary>The class of the <c>&lt;img&gt;</c>.</summary>
    [Parameter]
    public string? Class { get; set; }

    /// <summary>More attributes of the <c>&lt;img&gt;</c>, such as <c>Edit(a => a.Hero)</c>.</summary>
    [Parameter(CaptureUnmatchedValues = true)]
    public IReadOnlyDictionary<string, object>? Attributes { get; set; }

    private string? Style => _picture?.ObjectPosition is { } position ? "object-position:" + position : null;

    /// <inheritdoc/>
    protected override void OnParametersSet()
    {
        // The preset is resolved first so an unknown preset name is refused whether or not the entry has a file.
        var preset = ImageRules.Named(Registry.Schema, Preset);
        if (Source?.File?.Url is not { Length: > 0 })
        {
            _picture = null;
            return;
        }
        _picture = ImageRules.Of(Source!.File, new ImageRules.Options
        {
            Preset = preset, Sizes = Sizes, Alt = Alt, Priority = Priority, Widths = Media.Widths,
        });
    }
}
