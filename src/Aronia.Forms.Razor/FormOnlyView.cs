using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Aronia.Forms;
using Aronia.Razor;

namespace Aronia.Forms.Razor;

/// <summary>
/// Draws one form alone in the site's document, for a form post whose page isn't an entry's page (an app's own page,
/// a page endpoint, a moved page or a 404). The form is read by its id and gets the posted answers and problems.
/// </summary>
internal sealed class FormOnlyView : SiteComponent
{
    [Inject]
    internal FormRenderSession Session { get; set; } = null!;

    [Parameter]
    public Guid FormId { get; set; }

    [Parameter]
    public string Instance { get; set; } = "0";

    protected override void OnParametersSet()
    {
        base.OnParametersSet();
        Session.NextInstance = Instance;
    }

    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.OpenComponent<FormView>(0);
        builder.AddComponentParameter(1, nameof(FormView.Value), new Ref<FormEntry>(FormId));
        builder.CloseComponent();
    }
}
