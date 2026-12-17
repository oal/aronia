using Aronia.Testing;
using Aronia.TestModel;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// The M12-B verifier's findings fixed in M12-B2 on the core's side: the payload actor indexes hold only references of
/// kind user. The rest of M12-B2 is the admin's, in its Vitest suite.
/// </summary>
public sealed class M12B2FixTests
{
    [Theory]
    [InlineData("owner")]
    [InlineData("from")]
    public async Task The_payload_actor_indexes_hold_only_user_references(string member)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres's index definitions (SQLite's: IdentityTests.Credentials_and_a_persons_events_are_found_by_index).");
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>());
        var definition = await Database.ScalarTextAsync(host, "SELECT pg_get_indexdef(to_regclass('aronia.events_payload_' || $1))", member);
        Assert.NotNull(definition);
        // Partial to actor references of kind user: a variant event's `from` locale (a string) stays out.
        Assert.Contains($"WHERE (((payload -> '{member}'::text) ->> 'kind'::text) = 'user'::text)", definition, StringComparison.Ordinal);
    }
}
