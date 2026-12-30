using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Forms;
using Aronia.Razor;

namespace Aronia.Forms.Razor;

/// <summary>
/// Draws a form from its reference to a <see cref="FormEntry"/> and posts it to <c>/__aronia/form</c>. Use it in a page template
/// with the page's form reference:
/// <c>&lt;FormView Value="Entry.Form" /&gt;</c>. A form that isn't live draws nothing.
/// The markup is unstyled and works without JavaScript; with JavaScript the packaged script sends it without
/// loading the page again. A site replaces the view of one input with its own
/// <c>@inherits FormInputView&lt;T&gt;</c>, or replaces the whole form with its own markup.
/// </summary>
public sealed class FormView : SiteComponent
{
    [Inject]
    internal TemplateMap Map { get; set; } = null!;

    [Inject]
    internal FormPostState PostState { get; set; } = null!;

    [Inject]
    internal FormRenderSession Session { get; set; } = null!;

    [Inject]
    internal FormMessagesRegistry Messages { get; set; } = null!;

    /// <summary>The page's reference to the form. Its target is read whole; when it wasn't included, the view reads it by id.</summary>
    [Parameter, EditorRequired]
    public Ref<FormEntry>? Value { get; set; }

    /// <summary>An optional class on the wrapper around the form.</summary>
    [Parameter]
    public string? Class { get; set; }

    private FormEntry? _form;
    private Guid _formId;
    private string? _instance;
    private bool _sent;
    private string? _sentMessage;

    /// <summary>The form's entry id.</summary>
    public Guid FormId => _formId;

    /// <summary>The form's place on this rendered page: <c>0</c>, <c>1</c>, ….</summary>
    public string? Instance => _instance;

    private string PagePath => Request.Page?.Path ?? (Request.HttpContext.Request.Path.Value is { Length: > 0 } path ? path : "/");

    /// <inheritdoc/>
    protected override async Task OnParametersSetAsync()
    {
        _form = null;
        if (Value is null || Value.Id == Guid.Empty)
        {
            return;
        }
        _formId = Value.Id;
        FormEntry? form;
        try
        {
            form = Value.Entry;
        }
        catch (NotIncludedException)
        {
            // The template didn't [Include] the reference: read the form by its id, in the page's own language.
            var read = await Request.Site.EntryAsync<FormEntry>(Value.Id, cancellationToken: Request.CancellationToken).ConfigureAwait(false);
            form = read is not null && string.Equals(read.Locale, Request.Locale, StringComparison.Ordinal) ? read.Entry : null;
        }
        _form = form;
        if (_form is null)
        {
            return;
        }
        _instance ??= Session.NextIndex().ToString(CultureInfo.InvariantCulture);
        var messages = Messages.For(Request.Locale);
        _sent = false;
        _sentMessage = null;
        if (PostState.Matches(_formId, _instance))
        {
            return;
        }
        if (FormSentCookie.Matches(Request.HttpContext.Request, _formId, _instance))
        {
            _sent = true;
            _sentMessage = string.IsNullOrWhiteSpace(_form.SuccessMessage) ? messages.Sent : _form.SuccessMessage;
            // A page that shows a form's sent message is one visitor's: never shared, never kept.
            Request.CacheAtMost(TimeSpan.Zero);
        }
    }

    /// <inheritdoc/>
    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (_form is not { } form || _instance is not { } instance)
        {
            return;
        }
        var messages = Messages.For(Request.Locale);
        var matched = PostState.Matches(_formId, instance);
        var answers = matched ? PostState.Answers : new Dictionary<string, FormAnswer>(StringComparer.Ordinal);
        var problems = matched ? PostState.Problems : new Dictionary<string, string>(StringComparer.Ordinal);
        var context = new FormContext(_formId, instance, Request.Locale, PagePath, Request.Preview is not null, form, answers, problems);

        builder.OpenElement(0, "div");
        builder.AddAttribute(1, "class", string.IsNullOrEmpty(Class) ? "aronia-form" : $"aronia-form {Class}");
        if (Request.Preview is not null)
        {
            builder.OpenElement(2, "p");
            builder.AddAttribute(3, "class", "aronia-form-preview");
            builder.AddAttribute(4, "role", "note");
            builder.AddContent(5, messages.Preview);
            builder.CloseElement();
        }
        if (_sent)
        {
            builder.OpenElement(6, "p");
            builder.AddAttribute(7, "class", "aronia-form-sent");
            builder.AddAttribute(8, "role", "status");
            builder.AddContent(9, _sentMessage ?? messages.Sent);
            builder.CloseElement();
            builder.CloseElement();
            return;
        }

        builder.OpenElement(10, "form");
        builder.AddAttribute(11, "method", "post");
        builder.AddAttribute(12, "action", FormRoutes.SubmitPath);
        builder.AddAttribute(13, "class", "aronia-form-form");
        builder.AddAttribute(14, "novalidate", true);
        builder.AddAttribute(15, "data-aronia-form", "");
        builder.AddAttribute(16, "data-aronia-form-id", _formId.ToString());
        builder.AddAttribute(17, "data-aronia-form-instance", instance);
        builder.AddAttribute(18, "data-aronia-locale", Request.Locale);
        builder.AddAttribute(19, "data-aronia-page", PagePath);
        builder.AddAttribute(20, "data-aronia-endpoint", FormRoutes.SubmitPath);
        builder.AddAttribute(21, "data-aronia-try-again", messages.TryAgain);
        builder.AddAttribute(22, "data-aronia-summary", messages.ErrorSummary);
        builder.AddAttribute(23, "data-aronia-summary-id", context.SummaryId);

        // What the site needs to send the submission: which form, where it is and which of the page's forms it is.
        Hidden(builder, 27, "form", _formId.ToString());
        Hidden(builder, 31, "locale", Request.Locale);
        Hidden(builder, 35, "page", PagePath);
        Hidden(builder, 39, "instance", instance);

        // Out of the way of screen readers, keyboards and password managers.
        builder.OpenElement(43, "div");
        builder.AddAttribute(44, "class", "aronia-form-protection");
        builder.AddAttribute(45, "hidden", true);
        builder.AddAttribute(46, "aria-hidden", "true");
        builder.OpenElement(47, "input");
        builder.AddAttribute(48, "type", "text");
        builder.AddAttribute(49, "name", "hidden");
        builder.AddAttribute(50, "tabindex", "-1");
        builder.AddAttribute(51, "autocomplete", "off");
        builder.AddAttribute(52, "aria-hidden", "true");
        builder.CloseElement();
        builder.CloseElement();

        if (matched && PostState.Notice)
        {
            builder.OpenElement(53, "p");
            builder.AddAttribute(54, "class", "aronia-form-notice");
            builder.AddAttribute(55, "role", "alert");
            builder.AddAttribute(56, "tabindex", "-1");
            builder.AddAttribute(57, "autofocus", true);
            builder.AddContent(58, messages.TryAgain);
            builder.CloseElement();
        }
        if (problems.Count > 0)
        {
            RenderSummary(builder, form, context, messages);
        }

        builder.OpenComponent<CascadingValue<FormContext>>(74);
        builder.AddComponentParameter(75, nameof(CascadingValue<FormContext>.Value), context);
        builder.AddComponentParameter(76, nameof(CascadingValue<FormContext>.IsFixed), true);
        builder.AddComponentParameter(77, nameof(CascadingValue<FormContext>.ChildContent), (RenderFragment)(content =>
        {
            foreach (var component in form.Inputs)
            {
                var input = component.Value;
                if (input is null)
                {
                    continue;
                }
                var key = component.Key ?? "";
                content.OpenRegion(0);
                content.OpenElement(1, "div");
                content.AddAttribute(2, "class", input is RichTextInput ? "aronia-form-field aronia-form-text" : "aronia-form-field");
                content.AddAttribute(3, "data-aronia-input", key);
                content.AddAttribute(4, "data-aronia-label", input.Label);
                content.AddAttribute(5, "data-aronia-error-id", context.ErrorIdOf(key));
                ViewOf.Render(content, Map, input, component.Key, null);
                if (input is not RichTextInput && context.ProblemOf(key) is { } problem)
                {
                    content.OpenElement(6, "p");
                    content.AddAttribute(7, "id", context.ErrorIdOf(key));
                    content.AddAttribute(8, "class", "aronia-form-error");
                    content.AddAttribute(9, "data-aronia-error", key);
                    content.AddContent(10, problem);
                    content.CloseElement();
                }
                content.CloseElement();
                content.CloseRegion();
            }
        }));
        builder.CloseComponent();

        builder.OpenElement(80, "button");
        builder.AddAttribute(81, "type", "submit");
        builder.AddContent(82, form.SubmitText);
        builder.CloseElement();

        builder.CloseElement();

        builder.OpenElement(90, "script");
        builder.AddAttribute(91, "type", "module");
        builder.AddAttribute(92, "src", EmbeddedFormsScript.File.Url);
        builder.CloseElement();

        builder.CloseElement();
    }

#pragma warning disable ASP0006 // The sequence numbers come from the callers, in source order.
    private static void Hidden(RenderTreeBuilder builder, int seq, string name, string value)
    {
        builder.OpenElement(seq, "input");
        builder.AddAttribute(seq + 1, "type", "hidden");
        builder.AddAttribute(seq + 2, "name", name);
        builder.AddAttribute(seq + 3, "value", value);
        builder.CloseElement();
    }
#pragma warning restore ASP0006

    private static void RenderSummary(RenderTreeBuilder builder, FormEntry form, FormContext context, FormMessages messages)
    {
        builder.OpenElement(60, "div");
        builder.AddAttribute(61, "id", context.SummaryId);
        builder.AddAttribute(62, "class", "aronia-form-errors");
        builder.AddAttribute(63, "role", "alert");
        builder.AddAttribute(64, "tabindex", "-1");
        builder.AddAttribute(65, "autofocus", true);
        builder.OpenElement(66, "p");
        builder.AddContent(67, messages.ErrorSummary);
        builder.CloseElement();
        builder.OpenElement(68, "ul");
        foreach (var component in form.Inputs)
        {
            var key = component.Key ?? "";
            var label = component.Value?.Label ?? "";
            if (context.ProblemOf(key) is not { } problem)
            {
                continue;
            }
            builder.OpenElement(69, "li");
            builder.OpenElement(70, "a");
            builder.AddAttribute(71, "href", "#" + context.IdOf(key));
            builder.AddContent(72, string.IsNullOrWhiteSpace(label) ? problem : $"{label}: {problem}");
            builder.CloseElement();
            builder.CloseElement();
        }
        builder.CloseElement();
        builder.CloseElement();
    }
}
