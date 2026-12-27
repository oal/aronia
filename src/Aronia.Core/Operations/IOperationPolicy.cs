using Aronia.Problems;

namespace Aronia.Operations;

/// <summary>
/// Decides whether an actor may run an operation. The executor asks it before anything else, so the decision holds
/// for every surface. Return a problem (normally <c>refused</c>) to refuse.
/// </summary>
public interface IOperationPolicy
{
    ValueTask<Problem?> AuthorizeAsync(Actor actor, OperationDescriptor operation, object input, CancellationToken cancellationToken);

    /// <summary>
    /// Decides grant limits (docs/spec/09-security.md#grant-limits-m21, ADR 0033): whether the actor may use each of
    /// <paramref name="permissions"/> on every entry at its place in the layer the operation writes (or, publishing, the
    /// place after the publish). The domain core asks it from every path that writes or decides about entries, once it knows
    /// where they are; return a problem (normally <c>refused</c>/<c>missingPermission</c> naming the entries) to refuse.
    /// The default: a grant giving the permission whose limits all cover the place (grants add up; there is no deny).
    /// </summary>
    Problem? AuthorizeEntries(Actor actor, OperationDescriptor operation, IReadOnlyList<string> permissions, IReadOnlyList<Access.EntryPlace> places) =>
        Access.GrantLimitRules.Decide(actor, operation, permissions, places);

    /// <summary>
    /// Decides whether the actor may use each of <paramref name="permissions"/> anywhere in <paramref name="site"/>, asked before
    /// a create looks at the site's content. Where each entry is, is still
    /// decided by <see cref="AuthorizeEntries"/>. The default: a grant giving the permission whose site limit, if any, is this site.
    /// </summary>
    Problem? AuthorizeSite(Actor actor, OperationDescriptor operation, IReadOnlyList<string> permissions, string site) =>
        Access.GrantLimitRules.DecideSite(actor, operation, permissions, site);

    /// <summary>
    /// The input to pass when asking whether an actor may run an operation at all, before any input (<c>access.mine</c>,
    /// <c>changesets.list</c>'s <c>awaitingMyReview</c>): what the operation's scope and permissions allow, without the
    /// permissions a particular input would add.
    /// </summary>
    public static readonly object NoInput = new();
}

/// <summary>
/// The default policy (docs/spec/09-security.md#authorization): the token's scopes must cover the operation's scope,
/// and the actor's effective permissions (grants ∩ scopes) must include every permission the operation needs, the
/// ones it declares and the ones its input implies (<see cref="IRequiresPermissions"/>). A token that only sends statistics or
/// form submissions runs no operation at all.
/// </summary>
public sealed class DefaultOperationPolicy : IOperationPolicy
{
    public ValueTask<Problem?> AuthorizeAsync(Actor actor, OperationDescriptor operation, object input, CancellationToken cancellationToken)
    {
        if (actor.Scopes.Count > 0 && actor.Scopes.All(s => s is Scopes.StatisticsCollect or Scopes.FormsSubmit))
        {
            // The credential of a site's web server: it sends counts or form submissions, and reads and does nothing,
            // operations without a scope included.
            var only = actor.Scopes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            return ValueTask.FromResult<Problem?>(Fail.Refused(
                RefusedReason.MissingScope,
                $"This token's scope{(only.Count == 1 ? " only sends" : "s only send")} ({string.Join(", ", only.Select(s => $"'{s}'"))}): it can't run '{operation.Name}'.",
                "Use a token made for that. Don't try to reach the same result through another operation.").Problem);
        }
        var scope = operation.Metadata.Scope;
        if (scope.Length > 0 && !actor.HasScope(scope))
        {
            return ValueTask.FromResult<Problem?>(Fail.Refused(
                RefusedReason.MissingScope,
                $"'{operation.Name}' needs the scope '{scope}', which this token doesn't carry.",
                "Use a token with that scope. Don't try to reach the same result through another operation.").Problem);
        }
        var needed = operation.Metadata.RequiredPermissions.Concat(input is IRequiresPermissions r ? r.RequiredPermissions : []);
        if (needed.FirstOrDefault(p => !actor.HasPermission(p)) is { } missing)
        {
            if (actor.Lapsed.FirstOrDefault(l => !l.Removed && Access.AccessRules.Allows(l.Permissions, missing)) is { } lapsed)
            {
                return ValueTask.FromResult<Problem?>(Fail.Refused(
                    RefusedReason.ProviderSignInRequired,
                    $"'{operation.Name}' needs the permission '{missing}', which {actor.Name ?? actor.Id} has through {lapsed.Provider}, but their last sign-in there is too long ago for it to count here.",
                    lapsed.Hint, fix: null, lapsed.Facts()).Problem);
            }
            // One from a provider that is gone is lost, not waiting for a sign-in: what the hint says of it, too.
            var gone = actor.Lapsed.FirstOrDefault(l => l.Removed && Access.AccessRules.Allows(l.Permissions, missing));
            return ValueTask.FromResult<Problem?>(Fail.Refused(
                RefusedReason.MissingPermission,
                $"'{operation.Name}' needs the permission '{missing}', which {actor.Name ?? actor.Id} doesn't have{(actor.TokenId is null ? "" : " with this token")}.",
                (gone is null ? "" : gone.Hint + " ") + "Ask for a role (or a token) that has it. Don't try to reach the same result through another operation.",
                fix: null, gone?.Facts()).Problem);
        }
        return ValueTask.FromResult<Problem?>(null);
    }
}

/// <summary>
/// Whether an actor confirms with the token from a dry run (docs/spec/08-agents.md#confirmations-versus-boundaries). For one
/// who does, the executor asks for it by what the operation does (<see cref="ConfirmationRules"/>): one that destroys or reaches
/// outside always, and any other once its handler has changed published state (a publish, a plan with <c>publish: true</c>,
/// scheduling); a long-running plan asks when its run starts. Confirmations protect against mistakes; they are not
/// boundaries (scopes, grants and the environment policy are).
/// </summary>
public interface IConfirmationPolicy
{
    bool RequiresConfirmation(Actor actor, OperationDescriptor operation);
}

/// <summary>
/// Which operations an actor who confirms (<see cref="IConfirmationPolicy"/>) is asked about, whichever surface they came by:
/// the executor, the MCP servers' tools and the admin assistant go by these.
/// </summary>
public static class ConfirmationRules
{
    /// <summary>
    /// Whether a call is a person's to confirm by what its operation declares: it publishes, destroys or reaches outside. A tool
    /// server runs the dry run of such a call first; one that turns out to publish nothing (a move recorded in a changeset) gets
    /// no confirm token and needs none.
    /// </summary>
    public static bool AsksFirst(OperationMetadata operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return Always(operation) || operation.Effect == Effect.Publish;
    }

    /// <summary>Whether every call needs the token, whatever it turns out to change: it destroys or reaches outside.</summary>
    internal static bool Always(OperationMetadata operation) =>
        operation.Effect != Effect.Read && (operation.Destructive || operation.Effect is Effect.Destructive or Effect.External);

    /// <summary>
    /// Whether the token is needed before anything of the operation runs: what reaches outside can't be rolled back once its
    /// handler (or its preparation) has run.
    /// </summary>
    internal static bool BeforeItRuns(OperationMetadata operation) => operation.Effect == Effect.External;
}

/// <summary>
/// The v0 default: agent clients confirm every change to published content, whatever the operation's declared effect,
/// every destructive operation (<c>entries.delete</c>, even of a draft-only entry or into a changeset) and every one that
/// reaches outside; people's clients don't.
/// </summary>
public sealed class DefaultConfirmationPolicy : IConfirmationPolicy
{
    public bool RequiresConfirmation(Actor actor, OperationDescriptor operation) => actor.Agent;
}

/// <summary>
/// The environment policy's changeset rules (docs/spec/09-security.md#environments-and-policies): where a write that
/// names neither a changeset nor the shared draft goes.
/// </summary>
public interface IChangesetPolicy
{
    /// <summary>Whether such a write goes to the actor's per-client changeset rather than the shared draft.</summary>
    bool WritesToClientChangeset(Actor actor);
}

/// <summary>The default in every environment kind: agent clients write to their per-client changeset, people to the shared draft.</summary>
public sealed class DefaultChangesetPolicy : IChangesetPolicy
{
    public bool WritesToClientChangeset(Actor actor) => actor.Agent;
}
