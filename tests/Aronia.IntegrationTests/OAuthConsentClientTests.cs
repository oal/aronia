using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Identity;
using Aronia.Mcp;
using Aronia.Operations;
using Aronia.Operations.Tokens;
using Aronia.Storage;
using Aronia.TestStorage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>What a consent approval does with a dynamically registered client that is deleted or expires.</summary>
public sealed partial class RemoteMcpTests
{
    private const string RegisteredRedirect = "http://127.0.0.1/callback";

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static async Task<string> RegisterLoopbackClientAsync(Setup setup, string name = "Example App")
    {
        var (status, registered) = await RegisterClientAsync(setup, new JsonObject
        {
            ["client_name"] = name,
            ["redirect_uris"] = new JsonArray(RegisteredRedirect),
        });
        Assert.Equal(HttpStatusCode.Created, status);
        return (string)registered["client_id"]!;
    }

    private static async Task<(PendingConsent Pending, string Verifier)> PendingConsentAsync(Setup setup, string clientId, string user)
    {
        var host = setup.Host;
        var server = host.Services.GetRequiredService<AuthorizationServer>();
        var issuer = host.Address!.ToString().TrimEnd('/');
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var client = await host.Services.GetRequiredService<ClientMetadataResolver>().ResolveAsync(clientId, allowLoopback: true, Ct);
        var (id, binding) = await server.BeginAsync(new AuthorizeRequest(client, RegisteredRedirect, "state", challenge,
            [Scopes.ContentRead, Scopes.ContentWrite], TokenAudiences.Mcp, AuthorizationServer.Resources(issuer)[TokenAudiences.Mcp], issuer, FirstParty: false), Ct);
        await server.BindUserAsync(id, user, Ct);
        return (await server.GetPendingAsync(id, binding, issuer, Ct), verifier);
    }

    [Fact]
    public async Task Approving_a_registered_client_deleted_while_consent_is_pending_is_refused()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Access:Grants:ola@example.com:Roles:0"] = "editor" });
        using var reviewer = await ReviewerAsync(setup);
        var host = setup.Host;
        var clientId = await RegisterLoopbackClientAsync(setup);
        var (pending, _) = await PendingConsentAsync(setup, clientId, "ola@example.com");

        (await host.Authoring.PostJson($"clients/{clientId}/delete")).Expect(HttpStatusCode.OK);

        var refused = await Assert.ThrowsAsync<OAuthClientException>(() =>
            host.Services.GetRequiredService<AuthorizationServer>().ApproveAsync(pending, [], Ct));
        Assert.Equal("invalid_client", refused.Error);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.authorizations WHERE client_id = $1", clientId));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.oauth_grants WHERE kind = 'code'"));
    }

    [Fact]
    public async Task Approving_an_expired_registered_client_is_refused()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Access:Grants:ola@example.com:Roles:0"] = "editor" });
        using var reviewer = await ReviewerAsync(setup);
        var host = setup.Host;
        var clientId = await RegisterLoopbackClientAsync(setup);
        var (pending, _) = await PendingConsentAsync(setup, clientId, "ola@example.com");

        host.Clock.Advance(TimeSpan.FromDays(2));

        var refused = await Assert.ThrowsAsync<OAuthClientException>(() =>
            host.Services.GetRequiredService<AuthorizationServer>().ApproveAsync(pending, [], Ct));
        Assert.Equal("invalid_client", refused.Error);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.authorizations WHERE client_id = $1", clientId));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.oauth_grants WHERE kind = 'code'"));
    }

    [Fact]
    public async Task Deleting_a_registered_client_while_its_approval_waits_leaves_no_connection_or_code()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Access:Grants:ola@example.com:Roles:0"] = "editor" });
        using var reviewer = await ReviewerAsync(setup);
        var host = setup.Host;
        var clientId = await RegisterLoopbackClientAsync(setup);
        var (pending, _) = await PendingConsentAsync(setup, clientId, "ola@example.com");
        var storage = host.Services.GetRequiredService<IStorage>();

        Task<string> approving;
        await using (var deleting = await storage.BeginAsync(Ct))
        {
            await deleting.Operations.LockTokensAsync(Ct);
            using (ExecutionContext.SuppressFlow())
            {
                approving = Task.Run(() => host.Services.GetRequiredService<AuthorizationServer>().ApproveAsync(pending, [], Ct), Ct);
            }
            if (SqliteTestStorage.Selected)
            {
                await Task.Delay(300, Ct);
            }
            else
            {
                var until = DateTime.UtcNow.AddSeconds(10);
                while (!approving.IsCompleted && !await TestDb.WaitsForLockAsync(host))
                {
                    Assert.True(DateTime.UtcNow < until, "the approval didn't wait for the token lock");
                    await Task.Delay(10, Ct);
                }
            }
            Assert.True(await deleting.Identity.DeleteClientAsync(clientId, Ct));
            await deleting.CommitAsync(Ct);
        }

        var refused = await Assert.ThrowsAsync<OAuthClientException>(() => approving);
        Assert.Equal("invalid_client", refused.Error);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.authorizations WHERE client_id = $1", clientId));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.oauth_grants WHERE kind = 'code'"));
    }

    [Fact]
    public async Task Deleting_a_registered_client_after_consent_is_approved_revokes_the_connection_and_code()
    {
        var held = new HeldCall("clients.delete");
        await using var setup = await StartAsync(
            extra: new() { ["Aronia:Access:Grants:ola@example.com:Roles:0"] = "editor" },
            configure: c =>
            {
                c.AddMcp();
                c.Services.AddSingleton<IOperationPreparer>(held);
            });
        using var reviewer = await ReviewerAsync(setup);
        var host = setup.Host;
        var clientId = await RegisterLoopbackClientAsync(setup);
        var (pending, verifier) = await PendingConsentAsync(setup, clientId, "ola@example.com");

        var arrived = held.HoldNext();
        var deleting = host.Authoring.PostJson($"clients/{clientId}/delete");
        await arrived;
        var redirect = await host.Services.GetRequiredService<AuthorizationServer>().ApproveAsync(pending, [Scopes.ContentWrite], Ct);
        var code = Param(new Uri(redirect), "code");
        held.Release();
        (await deleting).Expect(HttpStatusCode.OK);

        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.clients WHERE id = $1", clientId));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.authorizations WHERE client_id = $1 AND revoked_at IS NULL", clientId));
        var (status, refused) = await TokenAsync(setup, new()
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = RegisteredRedirect, ["client_id"] = clientId, ["code_verifier"] = verifier,
        });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("invalid_grant", (string?)refused["error"]);
    }
}
