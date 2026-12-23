using System.Net;
using System.Text.Json.Nodes;
using Aronia.Identity;
using Aronia.Operations;
using Aronia.Operations.Users;
using Aronia.Problems;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// Giving someone a way in, changing what they may do, or deleting them from a session needs a recent step-up, which returns
/// to People; taking access away doesn't, and neither does a token without a session (docs/spec/09-security.md#approvals).
/// </summary>
public sealed class AccountStepUpTests
{
    private const string Ola = "ola@example.com";
    private const string Per = "per@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().AddIdentity(),
        configuration: new Dictionary<string, string?> { ["Aronia:Identity:Issuer"] = "https://cms.example.com" });

    private static ExecutionOptions As(Guid session, bool dryRun = false) =>
        new(Actor.LocalDeveloper("aronia-admin") with { SessionId = session }) { DryRun = dryRun };

    /// <summary>Ola is invited, Per is disabled.</summary>
    private static async Task PrepareAsync(AroniaTestHost host)
    {
        (await host.Authoring.PostJson("users", new JsonObject { ["email"] = Ola, ["roles"] = new JsonArray("author") })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson("users", new JsonObject { ["email"] = Per })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"users/{Per}/disable")).Expect(HttpStatusCode.OK);
    }

    private static async Task ExpectStepUpAsync<TResult>(AroniaTestHost host, IOperation<TResult> op, Guid session)
    {
        foreach (var dryRun in new[] { true, false })
        {
            var refused = await Assert.ThrowsAsync<ProblemException>(async () => await host.Executor.ExecuteAsync(op, As(session, dryRun), Ct));
            Assert.Equal("stepUpRequired", refused.Problem.Reason);
            Assert.Equal("/auth/step-up?return=" + Uri.EscapeDataString("/admin/people"), (string?)refused.Problem.Extensions?["stepUp"]);
        }
    }

    [Fact]
    public async Task Changing_someones_access_from_a_session_needs_a_step_up()
    {
        await using var host = await StartAsync();
        await PrepareAsync(host);
        var plain = await SessionAsync(host, steppedUp: false);
        // One stepped up longer ago than the window (10 minutes) is no better than one that never did.
        var old = await SessionAsync(host, steppedUp: true);
        host.Clock.Advance(TimeSpan.FromMinutes(11));

        foreach (var session in new[] { plain, old })
        {
            await ExpectStepUpAsync(host, new InviteUser { Email = "nora@example.com" }, session);
            await ExpectStepUpAsync(host, new InviteUser { Email = "nora@example.com", Delivery = LinkDelivery.Link }, session);
            await ExpectStepUpAsync(host, new InviteUser { Email = Ola }, session);
            await ExpectStepUpAsync(host, new RecoverUser { User = Ola }, session);
            await ExpectStepUpAsync(host, new RecoverUser { User = Ola, Delivery = LinkDelivery.Link }, session);
            await ExpectStepUpAsync(host, new SetUserRoles { User = Ola, Roles = ["editor"] }, session);
            await ExpectStepUpAsync(host, new SetUserRoles { User = Ola, Roles = [], Grants = [new GrantInput { Role = "author", OwnOnly = true }] }, session);
            await ExpectStepUpAsync(host, new EnableUser { User = Per }, session);
            await ExpectStepUpAsync(host, new DeleteUser { User = Ola }, session);
        }
        // Nothing of it was done.
        (await host.Authoring.GetJson("users/nora@example.com")).Expect(HttpStatusCode.NotFound);
        var ola = (await host.Authoring.GetJson($"users/{Ola}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("author", (string?)Assert.Single(ola["roles"]!.AsArray())!["role"]);
        Assert.Equal("disabled", (string?)(await host.Authoring.GetJson($"users/{Per}")).Expect(HttpStatusCode.OK).Json["state"]);
    }

    [Fact]
    public async Task A_stepped_up_session_changes_someones_access()
    {
        await using var host = await StartAsync();
        await PrepareAsync(host);
        var stepped = await SessionAsync(host, steppedUp: true);

        Assert.Equal("nora@example.com", (await host.Executor.ExecuteAsync(new InviteUser { Email = "nora@example.com" }, As(stepped), Ct)).SentTo);
        Assert.Equal("editor", Assert.Single((await host.Executor.ExecuteAsync(new SetUserRoles { User = Ola, Roles = ["editor"] }, As(stepped), Ct)).Roles).Role);
        Assert.Equal(Ola, (await host.Executor.ExecuteAsync(new RecoverUser { User = Ola }, As(stepped), Ct)).SentTo);
        Assert.NotEqual("disabled", (await host.Executor.ExecuteAsync(new EnableUser { User = Per }, As(stepped), Ct)).State);
        // The step-up doesn't stand in for the confirmation a handed link needs.
        var link = await Assert.ThrowsAsync<ProblemException>(async () =>
            await host.Executor.ExecuteAsync(new InviteUser { Email = "siri@example.com", Delivery = LinkDelivery.Link }, As(stepped), Ct));
        Assert.Equal("confirmTokenRequired", link.Problem.Reason);
        Assert.True((await host.Executor.ExecuteAsync(new DeleteUser { User = Ola }, As(stepped), Ct)).Deleted);
    }

    [Fact]
    public async Task Taking_access_away_from_a_session_needs_no_step_up()
    {
        await using var host = await StartAsync();
        await PrepareAsync(host);
        var plain = await SessionAsync(host, steppedUp: false);
        await host.Executor.ExecuteAsync(new RevokeInvitation { User = Ola }, As(plain), Ct);
        Assert.Equal("disabled", (await host.Executor.ExecuteAsync(new DisableUser { User = Ola }, As(plain), Ct)).User.State);
    }

    [Fact]
    public async Task A_token_without_a_session_is_not_asked()
    {
        await using var host = await StartAsync();
        await PrepareAsync(host);
        (await host.Authoring.PutJson($"users/{Ola}/roles", new JsonObject { ["roles"] = new JsonArray("editor") })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"users/{Ola}/recover")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"users/{Per}/enable")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"users/{Per}/delete")).Expect(HttpStatusCode.OK);
    }

    private static async Task<Guid> SessionAsync(AroniaTestHost host, bool steppedUp)
    {
        var now = host.Clock.GetUtcNow();
        var session = Guid.CreateVersion7(now);
        await Database.ExecuteAsync(host, "INSERT INTO aronia.users (id, name, created_at) VALUES ('local-developer', 'Local developer', $1) ON CONFLICT DO NOTHING", now);
        await Database.ExecuteAsync(host, $"""
            INSERT INTO aronia.user_sessions (id, user_id, secret_hash, method, authenticated_at, created_at, expires_at, stepped_up_at, step_up_method)
            VALUES ($1, 'local-developer', $2, 'passkey', $3, $3, $4, {(steppedUp ? "$3, 'passkey'" : "NULL, NULL")})
            """, session, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), now, now.AddHours(1));
        return session;
    }
}
