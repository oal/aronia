using System.Globalization;

namespace Aronia.Forms.Razor;

/// <summary>
/// Numbers the copies of each form in one rendered page, so the same form twice has unique ids and a post says which
/// copy it came from. Each form is counted for itself: another form on the page, or one that a layout draws, never
/// changes a form's number. Views may render on several threads, so a number is taken under a lock.
/// </summary>
internal sealed class FormRenderSession
{
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, int> _taken = [];
    private (Guid FormId, string Instance)? _alone;

    /// <summary>
    /// The page is drawn for this posted form alone. The first view of the form gets the posted number, whether the
    /// layout or the page draws it, and later views of it draw nothing.
    /// </summary>
    public void DrawAlone(Guid formId, string instance)
    {
        lock (_lock)
        {
            _alone = (formId, instance);
        }
    }

    /// <summary>The number of this copy of the form (<c>0</c>, <c>1</c>, …), or null when the view should draw nothing.</summary>
    public string? Take(Guid formId)
    {
        lock (_lock)
        {
            var before = _taken.GetValueOrDefault(formId);
            _taken[formId] = before + 1;
            if (_alone is { } alone && alone.FormId == formId)
            {
                return before == 0 ? alone.Instance : null;
            }
            return before.ToString(CultureInfo.InvariantCulture);
        }
    }
}
