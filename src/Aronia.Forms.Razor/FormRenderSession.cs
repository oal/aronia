namespace Aronia.Forms.Razor;

/// <summary>Numbers the forms of one rendered page, so two forms or the same one twice have unique ids and the post says which one.</summary>
internal sealed class FormRenderSession
{
    private int _next;
    private readonly HashSet<(Guid FormId, string Instance)> _drawn = [];

    /// <summary>A number the next call to <see cref="Next"/> takes, for a form drawn alone after a post.</summary>
    public string? NextInstance { get; set; }

    /// <summary>The next form's number, as a string: <c>0</c>, <c>1</c>, ….</summary>
    public string Next()
    {
        if (NextInstance is { } chosen)
        {
            NextInstance = null;
            return chosen;
        }
        return (_next++).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Whether this form and instance were drawn already in this request. False when drawn now.</summary>
    public bool Reserve(Guid formId, string instance) => _drawn.Add((formId, instance));

    /// <summary>Whether this form and instance were drawn already in this request.</summary>
    public bool WasDrawn(Guid formId, string instance) => _drawn.Contains((formId, instance));
}
