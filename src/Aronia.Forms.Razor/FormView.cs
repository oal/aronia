using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Forms;
using Aronia.Razor;

namespace Aronia.Forms.Razor;

/// <summary>
/// Draws a form from its reference to a <see cref="FormEntry"/> and posts it to <c>/__aronia/form</c>. Use it in a
/// page template with the page's form reference:
/// <c>&lt;FormView Value="Entry.Form" /&gt;</c>. A form that isn't live draws nothing.
/// The markup is unstyled and works without JavaScript; with JavaScript the packaged script sends it without
/// loading the page again. A site replaces the view of one input with its own <c>@inherits FormInputView&lt;T&gt;</c>,
/// or replaces the whole form by giving <see cref="ChildContent"/>:
/// <code>
/// &lt;FormView Value="Entry.Form" Context="form"&gt;
///     &lt;form @attributes="form.FormAttributes"&gt;
///         @foreach (var (name, value) in form.HiddenFields)
///         {
///             &lt;input type="hidden" name="@name" value="@value" /&gt;
///         }
///         @form.Honeypot
///         @if (form.Problems.Count &gt; 0)
///         {
///             &lt;p role="alert"&gt;@form.ErrorSummaryText&lt;/p&gt;
///             &lt;ul&gt;@foreach (var problem in form.Problems) { &lt;li&gt;@problem.Message&lt;/li&gt; }&lt;/ul&gt;
///         }
///         &lt;div @attributes="form.FieldAttributes("email")"&gt;
///             &lt;label for="@form.IdOf("email")"&gt;Email&lt;/label&gt;
///             &lt;input id="@form.IdOf("email")" name="@form.NameOf("email")" value="@(form.AnswerOf("email").Text)" /&gt;
///         &lt;/div&gt;
///         &lt;button type="submit"&gt;@form.SubmitText&lt;/button&gt;
///         &lt;script type="module" src="@form.ScriptUrl"&gt;&lt;/script&gt;
///     &lt;/form&gt;
/// &lt;/FormView&gt;
/// </code>
/// A site that keeps the package's input views can render `&lt;ComponentList Items="form.Inputs" /&gt;` instead of writing
/// each control: `ChildContent` is drawn inside the same cascading `FormContext` as the built-in markup.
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

    /// <summary>
    /// Replaces the built-in form markup. It gets the same <see cref="FormContext"/> the built-in markup reads:
    /// its ids, names, answers, problems, hidden fields, sent and notice state, and script address. Null draws the
    /// built-in markup.
    /// </summary>
    [Parameter]
    public RenderFragment<FormContext>? ChildContent { get; set; }

    private FormEntry? _form;
    private Guid _formId;
    private string? _instance;
    private bool _sent;
    private string? _sentMessage;
    private bool _reserved;

    /// <summary>The form's entry id.</summary>
    public Guid FormId => _formId;

    /// <summary>The form's place on this rendered page: <c>0</c>, <c>1</c>, ….</summary>
    public string? Instance => _instance;

    private string PagePath => Request.RenderPath ?? (Request.Page?.Path is { Length: > 0 } path ? path
        : Request.HttpContext.Request.Path.Value is { Length: > 0 } asked ? asked : "/");

    /// <inheritdoc/>
    protected override async Task OnParametersSetAsync()
    {
        _form = null;
        if (Value is null || Value.Id == Guid.Empty)
        {
            return;
        }
        _formId = Value.Id;
        // The number is taken before the first await so two forms keep the page's order.
        _instance ??= Session.Next();
        FormEntry? form;
        try
        {
            form = Value.Entry;
        }
        catch (NotIncludedException)
        {
            form = null;
        }
        if (form is null)
        {
            // Not included, or a reference built by id: read the form in the page's own language.
            var read = await Request.Site.EntryAsync<FormEntry>(_formId, cancellationToken: Request.CancellationToken).ConfigureAwait(false);
            form = read is not null && string.Equals(read.Locale, Request.Locale, StringComparison.Ordinal) ? read.Entry : null;
        }
        _form = form;
        if (_form is null)
        {
            return;
        }
        if (!_reserved)
        {
            // One copy of a form per form and instance, wherever a layout puts it (a header or a footer).
            if (!Session.Reserve(_formId, _instance))
            {
                _form = null;
                return;
            }
            _reserved = true;
        }
        var messages = Messages.For(Request.Locale);
        _sent = false;
        _sentMessage = null;
        if (PostState.Matches(_formId, _instance))
        {
            return;
        }
        // The message shows only when the address carries the page's query parameter and the sent cookie is this
        // form's: then neither a host's output cache nor a footer form can show it on every page.
        if (FormSentCookie.Matches(Request.HttpContext.Request, _formId, _instance) && FormSentQuery.IsPresent(Request.HttpContext.Request))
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
        var context = new FormContext(form, _formId, instance, Request.Locale, PagePath, Request.Preview is not null,
            _sent, _sentMessage, matched && PostState.Notice, messages, answers, problems);

        builder.OpenElement(0, "div");
        builder.AddAttribute(1, "class", string.IsNullOrEmpty(Class) ? "aronia-form" : $"aronia-form {Class}");
        if (context.Preview)
        {
            builder.OpenElement(2, "p");
            builder.AddAttribute(3, "class", "aronia-form-preview");
            builder.AddAttribute(4, "role", "note");
            builder.AddContent(5, context.PreviewText);
            builder.CloseElement();
        }
        if (ChildContent is not null)
        {
            builder.OpenComponent<CascadingValue<FormContext>>(6);
            builder.AddComponentParameter(7, nameof(CascadingValue<FormContext>.Value), context);
            builder.AddComponentParameter(8, nameof(CascadingValue<FormContext>.IsFixed), true);
            builder.AddComponentParameter(9, nameof(CascadingValue<FormContext>.ChildContent), (RenderFragment)(content => content.AddContent(0, ChildContent(context))));
            builder.CloseComponent();
            builder.CloseElement();
            return;
        }
        if (context.Sent)
        {
            builder.OpenElement(7, "p");
            builder.AddAttribute(8, "class", "aronia-form-sent");
            builder.AddAttribute(9, "role", "status");
            builder.AddAttribute(10, "tabindex", "-1");
            builder.AddAttribute(11, "autofocus", true);
            builder.AddContent(12, context.SentMessage ?? messages.Sent);
            builder.CloseElement();
            builder.CloseElement();
            return;
        }

        builder.OpenElement(13, "form");
        foreach (var (name, value) in context.FormAttributes)
        {
            builder.AddAttribute(14, name, value);
        }
        foreach (var (name, value) in context.HiddenFields)
        {
            builder.OpenElement(15, "input");
            builder.AddAttribute(16, "type", "hidden");
            builder.AddAttribute(17, "name", name);
            builder.AddAttribute(18, "value", value);
            builder.CloseElement();
        }

        builder.AddContent(19, context.Honeypot);

        if (context.Notice)
        {
            builder.OpenElement(29, "p");
            builder.AddAttribute(30, "class", "aronia-form-notice");
            builder.AddAttribute(31, "role", "alert");
            builder.AddAttribute(32, "tabindex", "-1");
            builder.AddAttribute(33, "autofocus", true);
            builder.AddContent(34, context.TryAgainText);
            builder.CloseElement();
        }
        if (context.Problems.Count > 0)
        {
            RenderSummary(builder, context);
        }

        builder.OpenComponent<CascadingValue<FormContext>>(40);
        builder.AddComponentParameter(41, nameof(CascadingValue<FormContext>.Value), context);
        builder.AddComponentParameter(42, nameof(CascadingValue<FormContext>.IsFixed), true);
        builder.AddComponentParameter(43, nameof(CascadingValue<FormContext>.ChildContent), (RenderFragment)(content =>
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
                foreach (var (name, value) in context.FieldAttributes(key))
                {
                    content.AddAttribute(3, name, value);
                }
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

        builder.OpenElement(44, "button");
        builder.AddAttribute(45, "type", "submit");
        builder.AddContent(46, context.SubmitText);
        builder.CloseElement();

        builder.CloseElement();

        builder.OpenElement(47, "script");
        builder.AddAttribute(48, "type", "module");
        builder.AddAttribute(49, "src", context.ScriptUrl);
        builder.CloseElement();

        builder.CloseElement();
    }

    private static void RenderSummary(RenderTreeBuilder builder, FormContext context)
    {
        builder.OpenElement(50, "div");
        builder.AddAttribute(51, "id", context.SummaryId);
        builder.AddAttribute(52, "class", "aronia-form-errors");
        builder.AddAttribute(53, "role", "alert");
        builder.AddAttribute(54, "tabindex", "-1");
        builder.AddAttribute(55, "autofocus", true);
        builder.OpenElement(56, "p");
        builder.AddContent(57, context.ErrorSummaryText);
        builder.CloseElement();
        builder.OpenElement(58, "ul");
        foreach (var problem in context.Problems)
        {
            builder.OpenElement(59, "li");
            builder.OpenElement(60, "a");
            builder.AddAttribute(61, "href", "#" + problem.InputId);
            builder.AddContent(62, string.IsNullOrWhiteSpace(problem.Label) ? problem.Message : $"{problem.Label}: {problem.Message}");
            builder.CloseElement();
            builder.CloseElement();
        }
        builder.CloseElement();
        builder.CloseElement();
    }
}
