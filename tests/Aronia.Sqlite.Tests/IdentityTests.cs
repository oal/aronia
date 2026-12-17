using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Tokens;
using Aronia.Operations.Users;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Sqlite.Tests;

/// <summary>
/// Identity where Postgres holds row locks: what may be used once is used once, nobody whose access went gets a new
/// credential, and the lookups a revocation and a deletion make stay on their indexes.
/// </summary>
public sealed class IdentityTests
{
    private const string Kari = "kari@example.com";

    private static readonly DateTimeOffset Now = new(2027, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static byte[] Hash(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text));

    private static async Task<T> InSessionAsync<T>(SqliteHost host, Func<IIdentityStore, ValueTask<T>> work)
    {
        await using var session = await host.Storage.BeginAsync(Ct);
        var result = await work(session.Identity);
        await session.CommitAsync(Ct);
        return result;
    }

    private static Task InSessionAsync(SqliteHost host, Func<IIdentityStore, ValueTask> work) => InSessionAsync(host, async store =>
    {
        await work(store);
        return true;
    });

    private static UserRow User(string id, string? name = null) => new(id, id, name, Now, Now);

    private static readonly Guid Id = Guid.Parse("01990000-0000-7000-8000-000000000001");

    private static AuthorizationRow Connection(Guid id, string user = Kari) =>
        new(id, user, "https://app.example.com/client.json", "An app", ["content:read"], "https://cms.example.com/mcp", Now, Now.AddDays(30), null, "https://cms.example.com", false);

    /// <summary>One of everything that answers once, and how it is taken.</summary>
    private static readonly Dictionary<string, (Func<IIdentityStore, ValueTask> Make, Func<IIdentityStore, ValueTask<bool>> Take)> Once = new()
    {
        ["link"] = (s => s.InsertLinkAsync(new UserLinkRow(Hash("link"), "invitation", Kari, Kari, Now, Now.AddDays(1), null, null), Ct), s => s.ClaimLinkAsync(Hash("link"), Now, Ct)),
        ["grant"] = (async s =>
        {
            await s.InsertAuthorizationAsync(Connection(Id), Ct);
            await s.InsertGrantAsync(new OAuthGrantRow(Hash("refresh"), "refresh", Id, [], Now, Now.AddDays(1), null), Ct);
        }, s => s.ClaimGrantAsync(Hash("refresh"), Now, Ct)),
        ["device grant"] = (s => s.InsertGrantAsync(new OAuthGrantRow(Hash("device"), "device", null, new JsonObject { ["state"] = "pending" }, Now, Now.AddDays(1), null), Ct), async s =>
        {
            // As the device flow decides: on what it read under the lock.
            if ((string?)(await s.LockGrantAsync(Hash("device"), Ct))!.Details["state"] != "pending")
            {
                return false;
            }
            await s.UpdateGrantAsync(Hash("device"), null, new JsonObject { ["state"] = "denied" }, Ct);
            return true;
        }),
        ["authorization request"] = (s => s.InsertAuthorizationRequestAsync(new AuthorizationRequestRow(Id, Hash("b"), [], Kari, "csrf", Now, Now.AddDays(1)), Ct), s => s.DeleteAuthorizationRequestAsync(Id, Ct)),
        ["request's ceremony"] = (async s =>
        {
            await s.InsertAuthorizationRequestAsync(new AuthorizationRequestRow(Id, Hash("b"), [], Kari, "csrf", Now, Now.AddDays(1)), Ct);
            await s.SetAuthorizationRequestCeremonyAsync(Id, "state", Ct);
        }, async s => await s.TakeAuthorizationRequestCeremonyAsync(Id, Ct) == "state"),
        ["flow's ceremony"] = (s => s.InsertFlowAsync(new UserFlowRow(Id, "invitation", Hash("b"), Hash("l"), "csrf", "state", Now, Now.AddDays(1)), Ct), async s => await s.TakeFlowCeremonyAsync(Id, Ct) == "state"),
        ["session's ceremony"] = (async s =>
        {
            await s.InsertSessionAsync(new UserSessionRow(Id, Kari, Hash("s"), "passkey", Now, Now, Now.AddDays(1), null), Ct);
            await s.SetSessionCeremonyAsync(Id, "state", Ct);
        }, async s => await s.TakeSessionCeremonyAsync(Id, Ct) == "state"),
        ["recovery request"] = (s => s.InsertRecoveryRequestAsync(new RecoveryRequestRow(Id, Kari, "https://cms.example.com", Now), Ct), async s => await s.TakeRecoveryRequestAsync(Ct) is not null),
        ["client's place"] = (async s => await s.InsertClientAsync(new ClientRow("dcr_1", "dynamic", "An app", [], [], [], Now, null) { ExpiresAt = Now.AddDays(1) }, Ct), s => s.EvictUnusedClientAsync(Now, Ct)),
    };

    public static TheoryData<string> Onces() => [.. Once.Keys];

    [Theory]
    [MemberData(nameof(Onces))]
    public async Task What_is_used_once_is_taken_by_one_of_many_at_once(string what)
    {
        await using var host = await SqliteHost.StartAsync();
        var (make, take) = Once[what];
        await InSessionAsync(host, async s => await s.InsertUserAsync(User(Kari), Ct));
        await InSessionAsync(host, make);

        // One that gives up leaves it for the others.
        await using (var session = await host.Storage.BeginAsync(Ct))
        {
            Assert.True(await take(session.Identity));
            await session.RollbackAsync(Ct);
        }
        using var start = new Barrier(12);
        var taken = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Factory.StartNew(async () =>
        {
            start.SignalAndWait(Ct);
            return await InSessionAsync(host, take);
        }, Ct, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap()));

        Assert.Single(taken, t => t);
    }

    [Fact]
    public async Task Failed_attempts_at_once_are_all_counted()
    {
        await using var host = await SqliteHost.StartAsync();

        var counts = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => InSessionAsync(host, s => s.HitThrottleAsync("password:" + Kari, Now, TimeSpan.FromMinutes(15), Ct)), Ct)));

        Assert.Equal(Enumerable.Range(1, 20), counts.Order());
        // The window's start is outside it, to the microsecond.
        Assert.Equal(1, await InSessionAsync(host, s => s.HitThrottleAsync("password:" + Kari, Now.AddMinutes(15), TimeSpan.FromMinutes(15), Ct)));
        Assert.Equal(22, await InSessionAsync(host, s => s.HitThrottleAsync("password:" + Kari, Now.AddMinutes(15).AddMicroseconds(-1), TimeSpan.FromMinutes(15), Ct)));
    }

    // --- Nobody whose access went gets a new credential

    /// <summary>
    /// The order every path that issues something follows: it has read the connection or the person before, then locks the
    /// user's row and reads again. Disabling or deleting in between is always seen.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Whoever_locks_the_user_after_a_revocation_sees_it(bool delete)
    {
        await using var host = await SqliteHost.StartAsync();
        await InSessionAsync(host, async s =>
        {
            await s.InsertUserAsync(User(Kari), Ct);
            await s.InsertAuthorizationAsync(Connection(Id), Ct);
            await s.InsertGrantAsync(new OAuthGrantRow(Hash("refresh"), "refresh", Id, [], Now, Now.AddDays(1), null), Ct);
            await s.InsertSessionAsync(new UserSessionRow(Id, Kari, Hash("s"), "passkey", Now, Now, Now.AddDays(1), null), Ct);
        });

        await using var refresh = await host.Storage.BeginAsync(Ct);
        Assert.Null((await refresh.Identity.FindGrantAsync(Hash("refresh"), Ct))!.UsedAt);
        Assert.Null((await refresh.Identity.GetSessionAsync(Id, Ct))!.RevokedAt);
        if (delete)
        {
            await host.RunAsync(new DeleteUser { User = Kari });
        }
        else
        {
            await host.RunAsync(new DisableUser { User = Kari });
        }

        Assert.Equal(!delete, await refresh.Identity.ShareUserAsync(Kari, Ct));
        Assert.False(await refresh.Identity.ClaimGrantAsync(Hash("refresh"), Now, Ct));
        Assert.True(delete ? await refresh.Identity.GetSessionAsync(Id, Ct) is null : (await refresh.Identity.GetSessionAsync(Id, Ct))!.RevokedAt is not null);
        Assert.Equal(!delete, (await refresh.Identity.LockUserAsync(Kari, Ct))?.DisabledAt is not null);
    }

    /// <summary>The executor's shared access lock keeps nobody waiting: a write that comes after the revocation starts over and is refused.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_person_minting_tokens_while_they_are_removed_keeps_none(bool delete)
    {
        await using var host = await SqliteHost.StartAsync(settings: [new("Aronia:Access:Grants:kari@example.com:Roles:0", "admin")]);
        var access = host.Services.GetRequiredService<AccessOptions>();
        await InSessionAsync(host, async s => await s.InsertUserAsync(User(Kari), Ct));
        var own = await host.Executor.ExecuteAsync(new CreateToken { Name = "Laptop" }, new ExecutionOptions(Actor.ForUser(Kari, access, ["*"])), Ct);
        var actor = Actor.ForUser(Kari, access, ["*"]) with { TokenId = own.Token.Id };
        var minted = 0;
        var refusals = new System.Collections.Concurrent.ConcurrentBag<string?>();
        var minting = Enumerable.Range(0, 4).Select(i => Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await host.Executor.ExecuteAsync(new CreateToken { Name = $"Minted {i}" }, new ExecutionOptions(actor), Ct);
                    Interlocked.Increment(ref minted);
                }
            }
            catch (ProblemException refused)
            {
                refusals.Add(refused.Problem.Reason);
            }
        }, Ct)).ToList();
        while (Volatile.Read(ref minted) < 10)
        {
            await Task.Delay(2, Ct);
        }

        if (delete)
        {
            await host.RunAsync(new DeleteUser { User = Kari });
        }
        else
        {
            await host.RunAsync(new DisableUser { User = Kari });
        }
        await Task.WhenAll(minting);

        Assert.Equal(4, refusals.Count);
        Assert.All(refusals, reason => Assert.Equal("tokenRevoked", reason));
        Assert.Equal(0, await host.CountAsync($"api_tokens WHERE user_id = '{Kari}' AND revoked_at IS NULL"));
        if (delete)
        {
            Assert.Equal(0, await host.CountAsync($"events WHERE instr(actor, '{Kari}') OR instr(payload, '{Kari}')"));
        }
    }

    // --- What a deletion leaves, and what it reads

    [Fact]
    public async Task A_deleted_persons_events_name_the_pseudonym_and_keep_the_rest_in_its_order()
    {
        await using var host = await SqliteHost.StartAsync();
        async Task EventAsync(string actor, string payload) => await WriteAsync(host,
            "INSERT INTO events (id, type, retention, actor, payload, at) VALUES (uuidv7(), 'test.kept', 'audit', $1, $2, $3)", Sql.Text(actor), Sql.Text(payload), Sql.Time(Now));
        const string Other = """{"id":"ola@example.com","kind":"user","client":"kari@example.com's laptop"}""";
        await InSessionAsync(host, async s => await s.InsertUserAsync(User(Kari, "Kari"), Ct));
        await EventAsync($$$"""{"id":"{{{Kari}}}","kind":"user","client":"{{{Kari}}}'s laptop"}""", $$$"""{"name":"Kari","user":"{{{Kari}}}","email":"{{{Kari}}}","extra":[1,{"id":"{{{Kari}}}"}],"client":"for {{{Kari}}}"}""");
        await EventAsync(Other, $$$"""{"from":{"id":"{{{Kari}}}","kind":"user","name":"Kari","client":"app"},"note":"æ"}""");
        await EventAsync(Other, $$$"""{"from":"nb","owner":{"id":"{{{Kari}}}","kind":"service"}}""");

        await InSessionAsync(host, s => s.DeleteUserAsync(Kari, "deleted-user:1", Ct));

        await using var session = (SqliteSession)await host.Storage.BeginReadAsync(Ct);
        var events = session.Db.List("SELECT actor, payload FROM events WHERE type = 'test.kept' ORDER BY position", r => (r.GetString(0), r.GetString(1)));
        Assert.Equal(
        [
            ("""{"id":"deleted-user:1","kind":"user","client":"deleted-user:1's laptop"}""", """{"user":"deleted-user:1","extra":[1,{"id":"kari@example.com"}],"client":"for deleted-user:1"}"""),
            // As on Postgres: somebody else's actor isn't looked at, nor an object that is no reference to a user.
            (Other, """{"from":{"id":"deleted-user:1","kind":"user","client":"app"},"note":"æ"}"""),
            (Other, """{"from":"nb","owner":{"id":"kari@example.com","kind":"service"}}"""),
        ], events);
    }

    public static TheoryData<string, string[]> Lookups() => new()
    {
        { SqliteIdentityStore.RevokeAuthorizationTokensSql, ["api_tokens_authorization (<expr>=?)", "api_tokens_parent (<expr>=?)"] },
        { SqliteIdentityStore.RevokeUserTokensSql, ["api_tokens_user (user_id=?)", "api_tokens_authorization (<expr>=?)", "api_tokens_parent (<expr>=?)", "authorizations_user (user_id=?)"] },
        { SqliteIdentityStore.ConnectionsSql, ["api_tokens_authorization (<expr>=?)"] },
        { SqliteIdentityStore.EndSessionTokensSql, ["api_tokens_session (<expr>=?)", "api_tokens_parent (<expr>=?)"] },
        { SqliteIdentityStore.RevokeClientTokensSql, ["api_tokens_client (<expr>=?)"] },
        { SqliteIdentityStore.PseudonymizeEventsSql().ElementAt(0), ["events_actor (<expr>=?)"] },
        { SqliteIdentityStore.PseudonymizeEventsSql().ElementAt(1), ["events_user (<expr>=?)"] },
        { SqliteIdentityStore.PseudonymizeEventsSql().ElementAt(2), ["events_payload_owner (<expr>=?)"] },
        { SqliteIdentityStore.PseudonymizeEventsSql().ElementAt(3), ["events_payload_from (<expr>=?)"] },
        { "SELECT id FROM api_tokens WHERE token_hash = $1", ["sqlite_autoindex_api_tokens_2 (token_hash=?)"] },
        { "SELECT id FROM user_sessions WHERE secret_hash = $1", ["sqlite_autoindex_user_sessions_2 (secret_hash=?)"] },
        { "SELECT kind FROM oauth_grants WHERE token_hash = $1", ["sqlite_autoindex_oauth_grants_1 (token_hash=?)"] },
        { "SELECT kind FROM oauth_grants WHERE user_code_hash = $1 AND kind = 'device'", ["oauth_grants_user_code (user_code_hash=?)"] },
        { "SELECT kind FROM user_links WHERE token_hash = $1", ["sqlite_autoindex_user_links_1 (token_hash=?)"] },
    };

    /// <summary>Revoking a connection, ending a session and deleting a person never scan the tokens or the event log.</summary>
    [Theory]
    [MemberData(nameof(Lookups))]
    public async Task Credentials_and_a_persons_events_are_found_by_index(string sql, string[] indexes)
    {
        await using var host = await SqliteHost.StartAsync();
        await using var session = (SqliteSession)await host.Storage.BeginReadAsync(Ct);
        var parameters = Enumerable.Range(1, 5).Where(i => sql.Contains("$" + i, StringComparison.Ordinal)).Select(_ => Sql.Uuid(Id)).ToArray();

        var plan = session.Db.List("EXPLAIN QUERY PLAN " + sql, r => r.GetString(3), parameters);

        Assert.All(indexes, index => Assert.Contains(plan, step => step.StartsWith("SEARCH", StringComparison.Ordinal) && step.EndsWith(index, StringComparison.Ordinal)));
        // Listing the connections pages through them by id.
        Assert.DoesNotContain(plan, step => step.StartsWith("SCAN ", StringComparison.Ordinal) && !step.StartsWith("SCAN a USING INDEX", StringComparison.Ordinal));
    }

    // --- Who somebody is

    [Fact]
    public async Task People_are_found_whatever_the_case_of_their_name_and_a_wildcard_is_a_character()
    {
        await using var host = await SqliteHost.StartAsync();
        await InSessionAsync(host, async s =>
        {
            await s.InsertUserAsync(User("åse@example.com", "Åse Ørland"), Ct);
            await s.InsertUserAsync(User("o_la@example.com", "Ola 100%"), Ct);
            await s.InsertUserAsync(User("okla@example.com", "Okla 1000"), Ct);
        });
        async Task<string[]> FindAsync(string pattern) => [.. (await InSessionAsync(host, s => s.ListUsersAsync(null, 10, pattern, null, Ct))).Select(u => u.Id)];

        Assert.Equal(["åse@example.com"], await FindAsync("%ÅSE%"));
        Assert.Equal(["åse@example.com"], await FindAsync("%øRLAND%"));
        Assert.Equal(["o_la@example.com"], await FindAsync(@"%O\_LA%"));
        Assert.Equal(["o_la@example.com"], await FindAsync(@"%100\%%"));
        Assert.Empty(await FindAsync("%ase%"));
    }

    /// <summary>Two sign-ins of one new person at once make one user, and the login stays the first's.</summary>
    [Fact]
    public async Task A_login_belongs_to_one_user_however_many_sign_in_first()
    {
        await using var host = await SqliteHost.StartAsync();

        var users = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() =>
            InSessionAsync(host, s => s.SignInAsync("oidc", "Subject", $"person{i}@example.com", null, "Kari", Now, Ct)), Ct)));

        Assert.Single(users.Select(u => u.Id).Distinct());
        Assert.Equal(1, await host.CountAsync("user_logins"));
        // A subject is the provider's own text: another case is another person.
        Assert.Null(await InSessionAsync(host, s => s.FindLoginAsync("oidc", "subject", Ct)));
    }

    private static async Task WriteAsync(SqliteHost host, string sql, params SqliteParameter[] parameters)
    {
        await using var session = (SqliteSession)await host.Storage.BeginAsync(Ct);
        await session.BecomeWriterAsync(Ct);
        session.Db.Execute(sql, parameters);
        await session.CommitAsync(Ct);
    }
}
