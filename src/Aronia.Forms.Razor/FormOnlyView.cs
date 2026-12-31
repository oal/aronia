using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Aronia.Forms;
using Aronia.Razor;

namespace Aronia.Forms.Razor;

/// <summary>
/// Draws one form alone in the site's document, for a form post whose page isn't an entry's page (an app's own page,
/// a page endpoint, a moved page or a 404). The form is read by its id and gets the posted answers and problems.
/// </summary>
internal sealed class FormOnlyView : SiteComponent
{
    [Parameter]
    public Guid FormId { get; set; }

    private string? _title;

    protected override async Task OnParametersSetAsync()
    {
        var read = await Request.Site.EntryAsync<FormEntry>(FormId, cancellationToken: Request.CancellationToken).ConfigureAwait(false);
        _title = read is not null && string.Equals(read.Locale, Request.Locale, StringComparison.Ordinal) ? read.Entry.Title : null;
    }

    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (_title is null)
        {
            return;
        }
        builder.OpenComponent<PageTitle>(0);
        builder.AddComponentParameter(1, nameof(PageTitle.ChildContent), (RenderFragment)(content => content.AddContent(0, _title)));
        builder.CloseComponent();
        builder.OpenElement(2, "h1");
        builder.AddContent(3, _title);
        builder.CloseElement();
        // Draws nothing when the layout has drawn this form already (FormRenderSession).
        builder.OpenComponent<FormView>(4);
        builder.AddComponentParameter(5, nameof(FormView.Value), new Ref<FormEntry>(FormId));
        builder.CloseComponent();
    }
}
