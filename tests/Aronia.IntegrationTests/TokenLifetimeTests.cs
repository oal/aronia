using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Identity;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Changesets;
using Aronia.Operations.Tokens;
using Aronia.Problems;
using Aronia.Storage;
using Aronia.TestStorage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>Work done as a stored actor, and secrets in stored results.</summary>
public sealed class TokenLifetimeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Work_that_counts_on_a_token_starts_over_when_it_is_revoked_before_the_commit()
    {
        await using var host = await Hosts.StartAsync();
        var token = await host.ExecuteAsync(new CreateToken { Name = "Deploy", Kind = "service", Scopes = ["content:read", "content:write"], Roles = ["editor"] });
        var actor = new Actor(ActorKind.Service, "service:" + token.Token.Id, "Deploy", "Deploy", ["content:read", "content:write"]) { TokenId = token.Token.Id };
        var input = new CreateChangeset { Title = "Nightly" };
        var operation = host.Services.GetRequiredService<OperationCatalog>().Get(typeof(CreateChangeset));

        // A chunk of a run: its actor is checked as it begins, and the token revoked while it works.
        var attempts = 0;
        var refused = await Assert.ThrowsAsync<ProblemException>(() => host.Executor.RunInTransactionAsync(operation, actor, input, async (ctx, ct) =>
        {
            attempts++;
            // Someone else's call, which on SQLite would join this one's session if it were made from here.
            Task revoking;
            using (ExecutionContext.SuppressFlow())
            {
                revoking = Task.Run(() => host.ExecuteAsync(new RevokeToken { Token = token.Token.Id }), Ct);
            }
            await revoking;
            await operation.Invoke(host.Services, input, ctx, ct);
        }, Ct));
        Assert.Equal("tokenRevoked", refused.Problem.Reason);
        Assert.Equal(1, attempts);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changesets WHERE title = 'Nightly'"));
    }

    [Fact]
    public async Task Work_that_counts_on_a_token_commits_while_others_are_used_and_made()
    {
        await using var host = await Hosts.StartAsync();
        var storage = host.Services.GetRequiredService<IStorage>();
        var token = await host.ExecuteAsync(new CreateToken { Name = "Deploy", Kind = "service", Roles = ["editor"] });
        await using var work = await storage.BeginAsync(Ct);
        Assert.NotNull(await work.Operations.RelyOnTokenAsync(token.Token.Id, Ct));
        await using (var using_ = await storage.BeginAsync(Ct))
        {
            // Its last use, which a request notes whenever it likes, waits for nothing of the work's.
            await using_.Operations.TouchTokenAsync(token.Token.Id, host.Clock.GetUtcNow(), Ct);
            await using_.CommitAsync(Ct);
        }
        await host.ExecuteAsync(new CreateToken { Name = "Another", Kind = "service", Roles = ["viewer"] });
        await work.Operations.LockTokensAsync(Ct);
        await work.CommitAsync(Ct);
    }
}
