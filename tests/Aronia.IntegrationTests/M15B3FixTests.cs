using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Identity;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Users;
using Aronia.Postgres;
using Aronia.Problems;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// Fixes from the M15-B2 verification: who counts as someone who can give roles back (lastRoleManager). An invited user
/// doesn't (their link needs someone who manages roles to send it again), a configuration grant to a disabled user
/// doesn't, disabling a configured holder is guarded like the rest, and <c>users.delete</c> locks the rows of the users
/// it invited before the role managers' lock, so nothing holding that lock waits for a user's row (ADR 0022).
/// </summary>
public sealed class M15B3FixTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, string?> Staging(params (string Key, string Value)[] more)
    {
        var settings = new Dictionary<string, string?> { ["Aronia:Environment"] = "staging", ["Aronia:Authoring:DevelopmentToken"] = null };
        foreach (var (key, value) in more)
        {
            settings[key] = value;
        }
        return settings;
    }

    /// <summary>Someone with every permission, passed straight to the executor (no stored user, no token).</summary>
    private static ExecutionOptions Setup(AccessOptions access, bool dryRun = false) =>
        new(Actor.ForUser("setup@example.com", access, ["*"]) with { Permissions = ["*"] }, dryRun);

    /// <summary>A user invited by another (as users.invite leaves them, without the link), with an assigned role.</summary>
    private static async Task InvitedAsync(AroniaTestHost host, string id, string role, string by)
    {
        await Database.ExecuteAsync(host, """
            INSERT INTO aronia.users (id, email, name, created_at, invited_at, invited_by)
            VALUES ($1, $1, $1, now(), now(), jsonb_build_object('kind', 'user', 'id', $2::text, 'client', NULL))
            """, id, by);
        var access = host.Services.GetRequiredService<AccessOptions>();
        await host.Executor.ExecuteAsync(new SetUserRoles { User = id, Roles = [role] }, Setup(access), Ct);
    }

    private static async Task SignedInAsync(AroniaTestHost host, string id, string? role)
    {
        await Database.ExecuteAsync(host, "INSERT INTO aronia.users (id, email, name, created_at, last_sign_in_at) VALUES ($1, $1, $1, now(), now())", id);
        if (role is not null)
        {
            var access = host.Services.GetRequiredService<AccessOptions>();
            await host.Executor.ExecuteAsync(new SetUserRoles { User = id, Roles = [role] }, Setup(access), Ct);
        }
    }

    private static async Task<string?> RefusalAsync<T>(AroniaTestHost host, IOperation<T> operation, bool dryRun = false)
    {
        var access = host.Services.GetRequiredService<AccessOptions>();
        try
        {
            await host.Executor.ExecuteAsync(operation, Setup(access, dryRun), Ct);
            return null;
        }
        catch (ProblemException ex)
        {
            Assert.Equal(ProblemCode.Refused, ex.Problem.Code);
            return ex.Problem.Reason;
        }
    }

    [Fact]
    public async Task An_invited_user_holding_roles_manage_doesnt_count_as_someone_who_can_give_roles_back()
    {
        await using var host = await Hosts.StartAsync(Staging());
        var access = host.Services.GetRequiredService<AccessOptions>();
        await SignedInAsync(host, "anne@example.com", "admin");
        await SignedInAsync(host, "bert@example.com", "admin");
        // Ivy was invited as an administrator, and her invitation revoked: she stays invited with her roles.
        await InvitedAsync(host, "ivy@example.com", "admin", "anne@example.com");
        await host.Executor.ExecuteAsync(new RevokeInvitation { User = "ivy@example.com" }, Setup(access), Ct);
        Assert.Equal(UserStates.Invited, (await host.Executor.ExecuteAsync(new GetUser { User = "ivy@example.com" }, Setup(access), Ct)).State);

        Assert.Null(await RefusalAsync(host, new SetUserRoles { User = "anne@example.com", Roles = ["editor"] }));
        // Bert is the last who has signed in: Ivy can't send her own link again, and nobody else could.
        Assert.Equal("lastRoleManager", await RefusalAsync(host, new SetUserRoles { User = "bert@example.com", Roles = ["editor"] }));
        Assert.Equal("lastRoleManager", await RefusalAsync(host, new DisableUser { User = "bert@example.com" }, dryRun: true));
        Assert.Equal("lastRoleManager", await RefusalAsync(host, new DeleteUser { User = "bert@example.com" }, dryRun: true));
        // Taking it from Ivy takes nothing from who counts.
        Assert.Null(await RefusalAsync(host, new SetUserRoles { User = "ivy@example.com", Roles = ["admin", "editor"] }, dryRun: true));
        Assert.Null(await RefusalAsync(host, new DeleteUser { User = "ivy@example.com" }, dryRun: true));

        // Once she has signed in, she counts.
        await Database.ExecuteAsync(host, "UPDATE aronia.users SET last_sign_in_at = now(), invited_at = NULL, invited_by = NULL WHERE id = 'ivy@example.com'");
        Assert.Null(await RefusalAsync(host, new SetUserRoles { User = "bert@example.com", Roles = ["editor"] }));
        Assert.Equal("lastRoleManager", await RefusalAsync(host, new SetUserRoles { User = "ivy@example.com", Roles = ["editor"] }));
    }

    [Fact]
    public async Task A_mapped_role_counts_for_who_can_give_roles_back_only_while_it_counts_for_its_holder()
    {
        await using var host = await Hosts.StartAsync(Staging());
        await SignedInAsync(host, "anne@example.com", "admin");
        await SignedInAsync(host, "mia@example.com", null);
        async Task MappedAsync(string user, DateTimeOffset at)
        {
            await using var write = await host.Services.GetRequiredService<Aronia.Storage.IStorage>().BeginAsync(Ct);
            await write.Identity.SetGrantsAsync(user, "provider:corp", ["admin"], at, Ct);
            await write.Identity.ConfirmGrantsAsync(user, "provider:corp", at, Ct);
            await write.CommitAsync(Ct);
        }
        await MappedAsync("mia@example.com", host.Clock.GetUtcNow());
        Assert.Null(await RefusalAsync(host, new SetUserRoles { User = "anne@example.com", Roles = ["editor"] }, dryRun: true));

        // Mia's role doesn't count any more, and nothing says it will again: Anne is the last, however she would lose hers.
        host.Clock.Advance(TimeSpan.FromDays(7));
        Assert.Equal("lastRoleManager", await RefusalAsync(host, new SetUserRoles { User = "anne@example.com", Roles = ["editor"] }));
        Assert.Equal("lastRoleManager", await RefusalAsync(host, new DisableUser { User = "anne@example.com" }, dryRun: true));
        // Nor does an old mapped role of her own keep it for her.
        await MappedAsync("anne@example.com", host.Clock.GetUtcNow() - TimeSpan.FromDays(8));
        Assert.Equal("lastRoleManager", await RefusalAsync(host, new SetUserRoles { User = "anne@example.com", Roles = ["editor"] }));
        // New roles for Mia take nothing that counts.
        Assert.Null(await RefusalAsync(host, new SetUserRoles { User = "mia@example.com", Roles = ["viewer"] }, dryRun: true));
        await MappedAsync("mia@example.com", host.Clock.GetUtcNow());
        Assert.Null(await RefusalAsync(host, new SetUserRoles { User = "anne@example.com", Roles = ["editor"] }));
    }

    /// <summary>A provider whose groups map to a role; null: it reads no groups.</summary>
    private static (string, string)[] Corp(string? role) =>
    [
        ("Aronia:Identity:Providers:corp:Authority", "https://sso.example.com"), ("Aronia:Identity:Providers:corp:ClientId", "cms"),
        .. role is null ? Array.Empty<(string, string)>() : [("Aronia:Identity:Providers:corp:RoleClaim", "groups"), ("Aronia:Identity:Providers:corp:RoleMappings:staff:0", role)],
    ];

    [Theory]
    [InlineData("corp", "admin", null, true)]
    [InlineData("corp", "editor", null, false)]
    [InlineData("corp", null, null, false)]
    [InlineData("old", "admin", null, false)]
    // Without a limit it counts until a sign-in reads the groups and takes it away.
    [InlineData("corp", "editor", "0", false)]
    [InlineData("corp", null, "0", true)]
    [InlineData("old", "admin", "0", true)]
    public async Task A_mapped_role_no_sign_in_can_confirm_doesnt_count_for_who_can_give_roles_back(string provider, string? mapsTo, string? maxAge, bool counts)
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>().AddIdentity(),
            configuration: Staging([("Aronia:Identity:Issuer", "https://cms.example.com"), .. Corp(mapsTo), .. maxAge is null ? Array.Empty<(string, string)>() : [("Aronia:Identity:MappedRolesMaxAge", maxAge)]]));
        await SignedInAsync(host, "anne@example.com", "admin");
        await SignedInAsync(host, "mia@example.com", null);
        async Task MappedAsync(string user, params string[] roles)
        {
            await using var write = await host.Services.GetRequiredService<Aronia.Storage.IStorage>().BeginAsync(Ct);
            await write.Identity.SetGrantsAsync(user, "provider:" + provider, roles, host.Clock.GetUtcNow(), Ct);
            await write.CommitAsync(Ct);
        }
        // Mia's still counts for what she may do, but only for some days.
        await MappedAsync("mia@example.com", "admin");
        Assert.Equal(counts ? null : "lastRoleManager", await RefusalAsync(host, new SetUserRoles { User = "anne@example.com", Roles = ["editor"] }, dryRun: true));
        Assert.Equal(counts ? null : "lastRoleManager", await RefusalAsync(host, new DisableUser { User = "anne@example.com" }, dryRun: true));
        // Nor does one of Anne's own keep it for her.
        await MappedAsync("mia@example.com");
        await MappedAsync("anne@example.com", "admin");
        Assert.Equal(counts ? null : "lastRoleManager", await RefusalAsync(host, new SetUserRoles { User = "anne@example.com", Roles = ["editor"] }, dryRun: true));
    }

    [Fact]
    public async Task A_configuration_grant_counts_only_for_someone_who_isnt_disabled()
    {
        await using var host = await Hosts.StartAsync(Staging(("Aronia:Access:Grants:ops:User", "ops@example.com"), ("Aronia:Access:Grants:ops:Roles:0", "admin")));
        var access = host.Services.GetRequiredService<AccessOptions>();
        await SignedInAsync(host, "anne@example.com", "admin");
        await SignedInAsync(host, "bert@example.com", "admin");
        await SignedInAsync(host, "ops@example.com", null);
        await host.Executor.ExecuteAsync(new DisableUser { User = "ops@example.com" }, Setup(access), Ct);

        // ops@ is granted admin in configuration but disabled: their grant gives nothing, so Bert is the last.
        Assert.Null(await RefusalAsync(host, new SetUserRoles { User = "anne@example.com", Roles = ["editor"] }));
        Assert.Equal("lastRoleManager", await RefusalAsync(host, new SetUserRoles { User = "bert@example.com", Roles = ["editor"] }));
        Assert.Equal("lastRoleManager", await RefusalAsync(host, new DisableUser { User = "bert@example.com" }, dryRun: true));

        // Enabled again, they count: Bert may lose it.
        await host.Executor.ExecuteAsync(new EnableUser { User = "ops@example.com" }, Setup(access), Ct);
        Assert.Null(await RefusalAsync(host, new SetUserRoles { User = "bert@example.com", Roles = ["editor"] }));
        // Now ops@ is the last who can give roles: disabling them is refused; deleting them isn't (the grant still names
        // their address, which can sign in again and gets it then).
        Assert.Equal("lastRoleManager", await RefusalAsync(host, new DisableUser { User = "ops@example.com" }));
        Assert.Equal("lastRoleManager", await RefusalAsync(host, new DisableUser { User = "ops@example.com" }, dryRun: true));
        Assert.Null(await RefusalAsync(host, new DeleteUser { User = "ops@example.com" }));
        // Without a user, the granted address counts: nobody stored holds it, and that's fine.
        Assert.Null(await RefusalAsync(host, new SetUserRoles { User = "anne@example.com", Roles = ["admin"] }));
        Assert.Null(await RefusalAsync(host, new SetUserRoles { User = "anne@example.com", Roles = ["editor"] }));
    }

    [Fact]
    public async Task Deleting_a_user_locks_the_users_they_invited_before_the_role_managers_lock()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "The order of Postgres's row locks, and SQLite has one writer.");
        await using var host = await Hosts.StartAsync(Staging());
        var access = host.Services.GetRequiredService<AccessOptions>();
        await SignedInAsync(host, "anne@example.com", "admin");
        await SignedInAsync(host, "bert@example.com", "admin");
        await InvitedAsync(host, "cora@example.com", "editor", "bert@example.com");

        // Another transaction holds Cora's row, as users.setRoles on her does, and will take the role managers' lock next.
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await using (var lockCora = new NpgsqlCommand("SELECT id FROM aronia.users WHERE id = 'cora@example.com' FOR UPDATE", connection, transaction))
        {
            await lockCora.ExecuteScalarAsync(Ct);
        }
        // Deleting Bert (a holder of roles.manage, who invited Cora) waits for Cora's row ...
        var deletion = host.Executor.ExecuteAsync(new DeleteUser { User = "bert@example.com" }, Setup(access), Ct);
        await WaitForLockWaitAsync(host);
        Assert.False(deletion.IsCompleted);
        // ... without holding the role managers' lock: the other transaction takes it at once (no deadlock to retry).
        await using (var lockManagers = new NpgsqlCommand("SELECT pg_try_advisory_xact_lock($1)", connection, transaction))
        {
            lockManagers.Parameters.Add(new NpgsqlParameter { Value = Migrator.LockKey("aronia:aronia:roleManagers") });
            Assert.True((bool)(await lockManagers.ExecuteScalarAsync(Ct))!);
        }
        await transaction.CommitAsync(Ct);
        await deletion;
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.users WHERE id = 'bert@example.com'"));
        Assert.StartsWith("deleted-user:", await Database.ScalarTextAsync(host, "SELECT invited_by ->> 'id' FROM aronia.users WHERE id = 'cora@example.com'"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Deleting_a_holder_while_disabling_a_configured_holder_they_invited_both_succeed()
    {
        var grants = Enumerable.Range(0, 4).SelectMany(i => new[] { ($"Aronia:Access:Grants:c{i}:User", $"c{i}@example.com"), ($"Aronia:Access:Grants:c{i}:Roles:0", "admin") });
        await using var host = await Hosts.StartAsync(Staging([.. grants]));
        var access = host.Services.GetRequiredService<AccessOptions>();
        for (var round = 0; round < 3; round++)
        {
            // Both take the role managers' lock: the deletion takes roles.manage from a holder, the disable from a configured one.
            var inviter = $"b{round}@example.com";
            await SignedInAsync(host, inviter, "admin");
            await InvitedAsync(host, $"c{round}@example.com", "editor", inviter);
            await Task.WhenAll(
                host.Executor.ExecuteAsync(new DeleteUser { User = inviter }, Setup(access), Ct),
                host.Executor.ExecuteAsync(new DisableUser { User = $"c{round}@example.com" }, Setup(access), Ct));
            Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.users WHERE id = $1", inviter));
            Assert.Equal(UserStates.Disabled, (await host.Executor.ExecuteAsync(new GetUser { User = $"c{round}@example.com" }, Setup(access), Ct)).State);
        }
    }

    private static async Task WaitForLockWaitAsync(AroniaTestHost host)
    {
        for (var i = 0; i < 200; i++)
        {
            if (await Database.ScalarAsync(host, "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") > 0)
            {
                return;
            }
            await Task.Delay(25, Ct);
        }
        Assert.Fail("The deletion never waited for a lock.");
    }
}
