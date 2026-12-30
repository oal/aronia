using Aronia.Operations;
using Aronia.Operations.Access;

namespace Aronia.Forms;

/// <summary>
/// Grant limits for the forms operations (docs/spec/09-security.md#grant-limits-m21): a submission is judged at its
/// form's place in the site it keeps, of type <c>form</c>, in the submission's language. The policy decides, as it
/// does for entries.
/// </summary>
internal sealed class FormAccess(IOperationPolicy policy)
{
    public const string FormType = "form";

    private static EntryPlace Place(Guid form, string? site, string? locale) =>
        new(form, site, FormType, locale is null ? [null] : [locale], null, []);

    /// <summary>
    /// Whether the actor may use <c>forms.readSubmissions</c> for a submission in <paramref name="locale"/>, or for the
    /// form as a whole when <paramref name="locale"/> is null (a language-limited grant then covers no whole form).
    /// </summary>
    public bool Covers(OperationContext ctx, string? site, Guid form, string? locale)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        return policy.AuthorizeEntries(ctx.Actor, ctx.Operation, [Permissions.FormsReadSubmissions], [Place(form, site, locale)]) is null;
    }

    /// <summary>
    /// Whether the actor may use <c>forms.readSubmissions</c> for the form of a site at all, whatever the language of a
    /// submission: the subtree and own-entries limits never cover a form, since a form has no route and no user owner.
    /// </summary>
    public bool ReachesForm(OperationContext ctx, string? site, Guid form)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        return policy.AuthorizeEntries(ctx.Actor, ctx.Operation, [Permissions.FormsReadSubmissions],
            [new EntryPlace(form, site, FormType, [], null, [])]) is null;
    }
}
