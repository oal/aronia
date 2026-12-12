using System.Text.Json.Nodes;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Users;

/// <summary>
/// The one step-up rule (docs/spec/09-security.md#approvals): a session-bound token's session must be live and stepped
/// up within <c>Aronia:Approvals:StepUpWindow</c>. Approving, changing passkeys, a destructive job run and minting a
/// credential from a session all ask it here.
/// </summary>
internal static class StepUps
{
    /// <summary>The admin's page of the person's connections and tokens, where a step-up to mint a credential comes back to.</summary>
    public const string CredentialsPath = "/admin/settings/connections";

    /// <summary>
    /// Minting a credential (a token, a service client's secret) from a session-bound token needs the step-up: what it
    /// makes acts without a session, and nothing asks a token without one to step up (a destructive job run, say).
    /// A token without a session (the CLI's sign-in, a service's) isn't asked.
    /// </summary>
    public static async ValueTask RequireToMintAsync(OperationContext ctx, string what, CancellationToken ct)
    {
        if (ctx.Actor.SessionId is not { } sessionId)
        {
            return;
        }
        await RequireAsync(ctx, sessionId, CredentialsPath,
            window => $"{what} from a session needs a step-up within the last {window.TotalMinutes:0} minutes, since it acts without one: confirm it's you with your passkey (or your identity provider's multi-factor sign-in).",
            stepUp => $"Confirm it's you ({stepUp}), then try again.", ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The session <paramref name="sessionId"/> as it is now when it is live, belongs to the actor and was stepped up within
    /// the window; otherwise <c>unauthenticated</c>/<c>tokenRevoked</c> (the session ended) or <c>refused</c>/<c>stepUpRequired</c>
    /// with a <c>stepUp</c> link back to <paramref name="returnPath"/>. <paramref name="why"/> gets the window and says what
    /// needs it; <paramref name="fix"/> gets the step-up link.
    /// </summary>
    public static async ValueTask<UserSessionRow> RequireAsync(OperationContext ctx, Guid sessionId, string returnPath, Func<TimeSpan, string> why,
        Func<string, string> fix, CancellationToken ct)
    {
        var session = await ctx.Session.Identity.GetSessionAsync(sessionId, ct).ConfigureAwait(false);
        if (session is null || session.UserId != ctx.Actor.Id || session.RevokedAt is not null || session.ExpiresAt <= ctx.Now)
        {
            throw Fail.Unauthenticated(UnauthenticatedReason.TokenRevoked, "The session this token belongs to has ended.", "Sign in again on the host's pages.");
        }
        var window = ctx.Approvals.Options.StepUpWindow;
        if (session.SteppedUpAt is not { } at || at + window < ctx.Now || session.StepUpMethod is null)
        {
            var stepUp = Changesets.ChangesetReviews.StepUpPath(returnPath);
            throw Fail.Refused(RefusedReason.StepUpRequired, why(window), fix(stepUp), null, new JsonObject { ["stepUp"] = stepUp });
        }
        return session;
    }
}
