using System.Net;
using System.Text.Json.Nodes;
using Npgsql;
using Aronia.AspNetCore;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// The M12-A verifier's findings fixed in M12-A2 on the core's side: users.delete pseudonymizes actor references only
/// (the payload members that hold one, of kind user), through an index. The others have their tests beside the code they
/// changed: lease targets in <see cref="LeaseTests"/>, list ops inside a single component in <see cref="FieldOpsTests"/>,
/// the slug rule's shared fixtures in Aronia.Core.Tests, and the editor's saving in the admin's Vitest suite.
/// </summary>
public sealed class M12A2FixTests
{
    private const string Kari = "kari@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Deleting_a_user_rewrites_actor_references_only_not_other_objects_with_the_same_id()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(), configuration: new Dictionary<string, string?>
        {
            [$"Aronia:Access:Grants:{Kari}:Roles:0"] = "editor",
        });
        await Database.ExecuteAsync(host, "INSERT INTO aronia.users (id, email, name, created_at) VALUES ($1, $1, 'Kari Nordmann', now())", Kari);
        using var kari = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Kari, Kari, ["content:read", "content:write"], Ct));
        (await kari.PostJson("changesets", new JsonObject { ["title"] = "Kari's" })).Expect(HttpStatusCode.Created);

        // Beside her owner reference, objects that aren't actor references carry her id: a nested one, a member of
        // another name, and an owner of another kind.
        var position = await Database.ScalarAsync(host, "SELECT max(position) FROM aronia.events WHERE payload -> 'owner' ->> 'id' = $1", Kari);
        var unrelated = new JsonObject
        {
            ["note"] = new JsonObject { ["kind"] = "tag", ["id"] = Kari, ["name"] = "kept" },
            ["deep"] = new JsonArray(new JsonObject { ["kind"] = "user", ["id"] = Kari, ["name"] = "kept" }),
            ["subject"] = new JsonObject { ["kind"] = "user", ["id"] = Kari },
        };
        await Database.ExecuteAsync(host, "UPDATE aronia.events SET payload = payload || $1::jsonb WHERE position = $2", unrelated.ToJsonString(), position);
        await Database.ExecuteAsync(host, """
            INSERT INTO aronia.events (id, type, retention, actor, payload, at)
            SELECT gen_random_uuid(), 'test.other', 'audit', actor, jsonb_build_object('owner', jsonb_build_object('kind', 'service', 'id', $1::text)), at
            FROM aronia.events WHERE position = $2
            """, Kari, position);

        (await host.Authoring.PostJson($"users/{Kari}/delete")).Expect(HttpStatusCode.OK);

        var payload = JsonNode.Parse((await Database.ScalarTextAsync(host, "SELECT payload::text FROM aronia.events WHERE position = $1", position))!)!;
        Assert.StartsWith("deleted-user:", (string)payload["owner"]!["id"]!, StringComparison.Ordinal);
        Assert.True(JsonNode.DeepEquals(unrelated["note"], payload["note"]));
        Assert.True(JsonNode.DeepEquals(unrelated["deep"], payload["deep"]));
        Assert.True(JsonNode.DeepEquals(unrelated["subject"], payload["subject"]));
        Assert.Equal(Kari, await Database.ScalarTextAsync(host, "SELECT payload -> 'owner' ->> 'id' FROM aronia.events WHERE type = 'test.other'"));
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("from")]
    public async Task Finding_a_users_payload_references_is_an_index_lookup(string member)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres's query plan (SQLite's: IdentityTests.Credentials_and_a_persons_events_are_found_by_index).");
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>());
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using (var off = new NpgsqlCommand("SET enable_seqscan = off", connection))
        {
            await off.ExecuteNonQueryAsync(Ct);
        }
        // The predicate the deletion's statement uses (PostgresIdentityStore.PseudonymizePayloadActorsAsync).
        await using var explain = new NpgsqlCommand($"""
            EXPLAIN UPDATE aronia.events SET payload = payload
            WHERE (payload -> '{member}' ->> 'id') = $1 AND (payload -> '{member}' ->> 'kind') = 'user'
            """, connection);
        explain.Parameters.Add(new NpgsqlParameter { Value = Kari });
        var plan = new List<string>();
        await using (var reader = await explain.ExecuteReaderAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
                plan.Add(reader.GetString(0));
            }
        }
        Assert.Contains(plan, line => line.Contains($"events_payload_{member}", StringComparison.Ordinal));
    }
}
