using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Aronia.Operations;
using Aronia.Storage;

namespace Aronia.Sqlite.Tests;

/// <summary>Files, jobs and deliveries: what Postgres has row locks for, and which of it must not wait for the one writer.</summary>
public sealed class PlatformTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Now = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly string Sha = string.Concat(Enumerable.Repeat("0123456789abcdef", 4));

    private static BlobRow Blob(string sha) => new(sha, 1, "image/jpeg", "blobs/" + sha, 10, 10, null, [], Now, null);

    private static async Task InAsync(IStorage storage, Func<SqliteSession, Task> work)
    {
        await using var session = (SqliteSession)await storage.BeginAsync(Ct);
        await work(session);
        await session.CommitAsync(Ct);
    }

    /// <summary>Runs work in a flow of its own: a session begun inside another's joins it instead of meeting it.</summary>
    private static Task<T> ApartAsync<T>(Func<Task<T>> work)
    {
        using (ExecutionContext.SuppressFlow())
        {
            return Task.Run(work, Ct);
        }
    }

    private static Task<bool> CollectAsync(IStorage storage, string sha) => ApartAsync(async () =>
    {
        var deleted = false;
        await InAsync(storage, async session => deleted = await session.Platform.DeleteUnreferencedBlobAsync(sha, Now.AddDays(1), Now, Ct));
        return deleted;
    });

    [Fact]
    public async Task The_blob_collector_keeps_a_blob_a_concurrent_write_is_referencing()
    {
        await using var host = await SqliteHost.StartAsync();
        await InAsync(host.Storage, async session => await session.Platform.InsertBlobAsync(Blob(Sha), Ct));

        // A write that is about to reference the blob has looked it up, as the domain core does, and written nothing yet.
        await using var writer = (SqliteSession)await host.Storage.BeginAsync(Ct);
        Assert.Single(await writer.Platform.GetBlobsAsync([Sha], Ct));
        var deleting = CollectAsync(host.Storage, Sha);
        await Task.Delay(200, Ct);
        Assert.False(deleting.IsCompleted);
        Assert.NotEqual(0, writer.Db.Execute("UPDATE versions SET data = json_set(data, '$.image', json_object('sha256', $1)) WHERE entry_id = $2", Sql.Text(Sha), Sql.Uuid(host.Home)));
        await writer.CommitAsync(Ct);

        Assert.False(await deleting.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.Equal(1, await host.CountAsync("blobs"));
    }

    [Theory]
    [InlineData("""{ "image": { "sha256": "$" } }""", true)]
    [InlineData("""{ "body": [{ "fields": { "image": { "sha256": "$" } } }] }""", true)]
    [InlineData("""{ "files": { "sha256": ["$"] } }""", true)]
    [InlineData("""{ "image": { "sha256": null }, "text": "$" }""", false)]
    [InlineData("""{ "sha256": { "other": "$" } }""", false)]
    [InlineData("""{ "image": { "sha256": "$0" } }""", false)]
    public async Task A_blob_is_kept_while_a_version_or_a_draft_names_it(string data, bool kept)
    {
        await using var host = await SqliteHost.StartAsync();
        await host.RunAsync(new Aronia.Operations.Entries.UpdateEntry { Entry = host.Home, Set = new JsonObject { ["summary"] = "Drafted" } });
        data = data.Replace("$", Sha, StringComparison.Ordinal);
        foreach (var (table, column) in new[] { ("versions", "data"), ("drafts", "data"), ("drafts", "conflicts") })
        {
            await InAsync(host.Storage, async session =>
            {
                await session.Platform.InsertBlobAsync(Blob(Sha), Ct);
                var before = session.Db.List($"SELECT {column} FROM {table} LIMIT 1", r => r.GetString(0))[0];
                Assert.NotEqual(0, session.Db.Execute($"UPDATE {table} SET {column} = $1", Sql.Text(data)));
                Assert.Equal(kept ? 0 : 1, (await session.Platform.ListUnreferencedBlobsAsync(Now.AddDays(1), 10, Ct)).Count);
                Assert.Equal(!kept, await session.Platform.DeleteUnreferencedBlobAsync(Sha, Now.AddDays(1), Now, Ct));
                session.Db.Execute($"UPDATE {table} SET {column} = $1", Sql.Text(before));
            });
        }
    }

    [Fact]
    public async Task A_request_for_a_cached_image_doesnt_wait_for_a_writer()
    {
        await using var host = await SqliteHost.StartAsync();
        await InAsync(host.Storage, async session =>
        {
            await session.Platform.InsertBlobAsync(Blob(Sha), Ct);
            await session.Platform.InsertTransformAsync(new TransformRow(Sha, "p", "w=1", "transforms/p", "image/webp", 1, Now, Now), Ct);
        });
        Task<bool> TouchAsync(DateTimeOffset at) => ApartAsync(async () =>
        {
            await InAsync(host.Storage, async session => await session.Platform.TouchTransformAsync(Sha, "p", at, at.AddHours(-1), Ct));
            return true;
        });

        await using var writer = (SqliteSession)await host.Storage.BeginAsync(Ct);
        await writer.BecomeWriterAsync(Ct);
        await TouchAsync(Now.AddMinutes(30)).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        // Once an hour the use is written down, unless someone else writes just then: the next request does it.
        await TouchAsync(Now.AddHours(2)).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        await writer.RollbackAsync(Ct);
        Assert.Equal(0, await host.CountAsync($"transform_cache WHERE last_used_at = '{Sql.TimeText(Now.AddHours(2))}'"));
        await TouchAsync(Now.AddHours(2)).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(1, await host.CountAsync($"transform_cache WHERE last_used_at = '{Sql.TimeText(Now.AddHours(2))}'"));
    }

    private static WebhookRow Webhook() => new(Guid.NewGuid(), "events", "events", "api", "https://example.com/hook", ["*"], [], [], [], [], "whsec_", true, 0, null, Now, null, Now);

    private static DeliveryRow Delivery(WebhookRow webhook, string message, DateTimeOffset due, JsonObject? payload = null) =>
        new(Guid.NewGuid(), webhook.Id, message, null, "entry.published", payload ?? [], DeliveryStates.Pending, 0, due, null, null, null, null, Now, null);

    [Fact]
    public async Task What_a_killed_process_had_claimed_comes_back_when_its_lease_runs_out()
    {
        await using var host = await SqliteHost.StartAsync();
        var webhook = Webhook();
        var (due, later) = (Delivery(webhook, "one", Now), Delivery(webhook, "two", Now.AddHours(1)));
        var run = new JobRunRow(Guid.NewGuid(), "test.job", "test.job", "manual", "queued", null, 0, Now, null, null, null, null, null, null, Now);
        await InAsync(host.Storage, async session =>
        {
            await session.Platform.InsertWebhookAsync(webhook, Ct);
            await session.Platform.InsertDeliveriesAsync([due, later], Ct);
            await session.Platform.InsertJobRunAsync(run, Ct);
            Assert.Equal(due.Id, Assert.Single(await session.Platform.ClaimDeliveriesAsync(Now, Now.AddMinutes(1), 10, 1000, Ct)).Id);
            Assert.Equal(1, (await session.Platform.ClaimJobRunAsync(new FakeTimeProvider(Now), TimeSpan.FromMinutes(1), Ct))!.Attempts);
        });

        // The process is gone: another opens the file and has nothing but what was committed.
        using var next = new SqliteStorage(new SqliteStorageOptions { Path = host.Path });
        await InAsync(next, async session =>
        {
            Assert.Empty(await session.Platform.ClaimDeliveriesAsync(Now.AddSeconds(59), Now.AddMinutes(2), 10, 1000, Ct));
            Assert.Null(await session.Platform.ClaimJobRunAsync(new FakeTimeProvider(Now.AddSeconds(59)), TimeSpan.FromMinutes(1), Ct));
            var delivery = Assert.Single(await session.Platform.ClaimDeliveriesAsync(Now.AddMinutes(2), Now.AddMinutes(3), 10, 1000, Ct));
            Assert.Equal((due.Id, 2), (delivery.Id, delivery.Attempts));
            Assert.Equal(2, (await session.Platform.ClaimJobRunAsync(new FakeTimeProvider(Now.AddMinutes(2)), TimeSpan.FromMinutes(1), Ct))!.Attempts);
            // The first claim's outcome, if it still comes, isn't taken.
            Assert.False(await session.Platform.CompleteDeliveryAsync(due.Id, 1, DeliveryStates.Succeeded, 200, null, null, Now, Now, Ct));
            Assert.False(await session.Platform.FinishJobRunAsync(run.Id, 1, "succeeded", null, null, Now, null, Ct));
            Assert.True(await session.Platform.CompleteDeliveryAsync(due.Id, 2, DeliveryStates.Succeeded, 200, null, null, Now, Now, Ct));
            Assert.True(await session.Platform.FinishJobRunAsync(run.Id, 2, "succeeded", null, null, Now, null, Ct));
        });
    }

    [Fact]
    public async Task A_document_withheld_from_a_delivery_leaves_the_keys_in_the_order_Postgres_keeps()
    {
        await using var host = await SqliteHost.StartAsync();
        var webhook = Webhook();
        JsonObject Payload() => new() { ["type"] = "entry.published", ["data"] = new JsonObject { ["entry"] = "x", ["document"] = new JsonObject { ["a"] = 1 }, ["cacheTags"] = new JsonArray(), ["documentVersionId"] = "v" } };
        var (theirs, own, sent) = (Delivery(webhook, "theirs", Now, Payload()) with { Reader = "user:a" }, Delivery(webhook, "own", Now, Payload()) with { Reader = "user:b" },
            Delivery(webhook, "sent", Now, Payload()) with { State = DeliveryStates.Succeeded });
        await InAsync(host.Storage, async session =>
        {
            await session.Platform.InsertWebhookAsync(webhook, Ct);
            await session.Platform.InsertDeliveriesAsync([theirs, own, sent], Ct);
            Assert.Equal(1, await session.Platform.WithholdDeliveryDocumentsAsync(webhook.Id, null, "user:b", Ct));
            Assert.Equal("""{"data":{"entry":"x","document":null,"cacheTags":[],"documentReason":"documentWithheld","documentVersionId":"v"},"type":"entry.published"}""",
                session.Db.List("SELECT payload FROM webhook_deliveries WHERE id = $1 AND reader IS NULL", r => r.GetString(0), Sql.Uuid(theirs.Id))[0]);
            // One delivery, whatever its state.
            Assert.Equal(1, await session.Platform.WithholdDeliveryDocumentsAsync(webhook.Id, sent.Id, "user:b", Ct));
        });
    }

    [Theory]
    [InlineData(SqlitePlatformStore.Due + " LIMIT 20", "webhook_deliveries_due (next_attempt_at<?)")]
    [InlineData(SqlitePlatformStore.Claimable, "job_runs_queued (not_before<?)", "job_runs_running")]
    [InlineData(SqlitePlatformStore.Queued, "transform_queue_order")]
    [InlineData(SqlitePlatformStore.Unreferenced, "versions_files", "blobs_created (created_at<?)")]
    public async Task What_the_workers_ask_again_and_again_reads_its_index(string sql, params string[] indexes)
    {
        await using var host = await SqliteHost.StartAsync();
        await using var session = (SqliteSession)await host.Storage.BeginReadAsync(Ct);
        var parameters = new[] { Sql.Time(Now), Sql.Int(1) }.Take(sql.Contains("$2", StringComparison.Ordinal) ? 2 : 1).ToArray();
        var plan = session.Db.List("EXPLAIN QUERY PLAN " + sql, r => r.GetString(3), parameters);
        Assert.All(indexes, index => Assert.Contains(plan, step => step.EndsWith(index, StringComparison.Ordinal)));
        Assert.DoesNotContain(plan, step => step is "SCAN d" && !sql.Contains("drafts", StringComparison.Ordinal) || step is "SCAN v" or "SCAN job_runs" or "SCAN transform_queue" or "SCAN blobs");
    }
}
