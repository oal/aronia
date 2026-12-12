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

    /// <summary>The text alternative. Default: the asset's own, or none (a decorative image) when it has none.</summary>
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
    protected override void OnParametersSet() => _picture = ImageRules.Of(Source?.File, new ImageRules.Options
    {
        Preset = Named(Preset), Sizes = Sizes, Alt = Alt, Priority = Priority, Widths = Media.Widths,
    });

    private ImageRules.Preset? Named(string? name)
    {
        if (name is null)
        {
            return null;
        }
        var presets = Registry.Schema.Manifest.Presets ?? [];
        return presets.FirstOrDefault(p => p.Name == name) is { } preset ? new ImageRules.Preset(preset.Name, preset.Width, preset.Height, ImageTransform.Formats(preset))
            : throw new InvalidOperationException($"The model has no image preset '{name}'{(presets.Count == 0 ? "" : $" (it has {string.Join(", ", presets.Select(p => p.Name))})")}. Add it to the model's presets, or leave Preset out.");
    }
}
