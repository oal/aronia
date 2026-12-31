using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Email;
using Aronia.Forms;
using Aronia.Jobs;
using Aronia.Postgres;
using Aronia.Storage;
using Aronia.TestStorage;
using Aronia.Testing;
using Npgsql;

namespace Aronia.IntegrationTests.Forms;

/// <summary>
/// Issue 1064: forms.prune removes the recipients of a deleted form that has no submissions left, a day after the
/// form was deleted. A form that was never deleted, a form deleted less than a day ago, and a deleted form that still
/// has submissions keep theirs.
/// </summary>
public sealed class FormsRecipientPruneTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task SetRecipientsAsync(AroniaTestHost host, string form, string address) =>
        (await host.Authoring.PutJson($"forms/{form}/recipients", new JsonObject
        {
            ["form"] = form,
            ["recipients"] = new JsonArray(address),
        })).Expect(HttpStatusCode.OK);

    private static async Task StoreSubmissionAsync(AroniaTestHost host, string form, int expiresInDays)
    {
        var at = host.Clock.GetUtcNow();
        await using var write = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct);
        await write.Forms.StoreAsync(new FormSubmissionRow(Guid.CreateVersion7(at), "main", "en", Guid.Parse(form), "Contact us",
            [new FormSubmissionAnswer("name", "Name", "name", ["Ada"], [], null)],
            at, at.AddDays(expiresInDays), at.AddDays(expiresInDays), false, null, null, "Thank you.", null), Ct);
        await write.CommitAsync(Ct);
    }

    private static async Task DeleteFormAsync(AroniaTestHost host, string form) =>
        (await host.Authoring.PostJson($"entries/{form}/delete")).Expect(HttpStatusCode.OK);

    private static Task<long> RecipientsAsync(AroniaTestHost host, string form) =>
        Database.ScalarAsync(host, "SELECT count(*) FROM aronia.forms_recipients WHERE form_id = $1", Guid.Parse(form));

    private static async Task RunPruneAsync(AroniaTestHost host)
    {
        (await host.Authoring.PostJson("jobs/forms.prune/run", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.Accepted);
        await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);
    }

    [Fact]
    public async Task Prune_removes_recipients_of_deleted_forms_without_submissions_and_keeps_the_rest()
    {
        await using var host = await FormsSubmissions.StartAsync();
        var active = await FormsSubmissions.CreateFormAsync(host);
        var deletedKept = await FormsSubmissions.CreateFormAsync(host);
        var deletedExpired = await FormsSubmissions.CreateFormAsync(host);
        var deletedEmpty = await FormsSubmissions.CreateFormAsync(host);
        await SetRecipientsAsync(host, active, "active@example.com");
        await SetRecipientsAsync(host, deletedKept, "deleted-kept@example.com");
        await SetRecipientsAsync(host, deletedExpired, "deleted-expired@example.com");
        await SetRecipientsAsync(host, deletedEmpty, "deleted-empty@example.com");
        await StoreSubmissionAsync(host, active, expiresInDays: 1);
        await StoreSubmissionAsync(host, deletedKept, expiresInDays: 30);
        await StoreSubmissionAsync(host, deletedExpired, expiresInDays: 1);
        foreach (var form in new[] { deletedKept, deletedExpired, deletedEmpty })
        {
            await DeleteFormAsync(host, form);
        }
        host.Clock.Advance(TimeSpan.FromDays(2));

        await RunPruneAsync(host);

        // The two expired submissions are gone; the deleted form's unexpired one stays.
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.forms_submissions WHERE form_id IN ($1, $2)",
            Guid.Parse(active), Guid.Parse(deletedExpired)));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.forms_submissions WHERE form_id = $1", Guid.Parse(deletedKept)));

        // A never-deleted form and a deleted form with a submission keep their recipients; the others lose theirs.
        Assert.Equal(1, await RecipientsAsync(host, active));
        Assert.Equal(1, await RecipientsAsync(host, deletedKept));
        Assert.Equal(0, await RecipientsAsync(host, deletedExpired));
        Assert.Equal(0, await RecipientsAsync(host, deletedEmpty));

        // The job result holds counts only, never an address.
        var result = await Database.ScalarTextAsync(host, "SELECT result::text FROM aronia.job_runs WHERE job = 'forms.prune' ORDER BY created_at DESC LIMIT 1");
        Assert.Equal(2, (int?)JsonNode.Parse(result!)!["submissions"]);
        Assert.Equal(2, (int?)JsonNode.Parse(result!)!["recipients"]);
        Assert.DoesNotContain("@example.com", result!, StringComparison.Ordinal);

        // A form restored after its recipients were pruned has none.
        (await host.Authoring.PostJson($"entries/{deletedExpired}/restore")).Expect(HttpStatusCode.OK);
        var restored = (await host.Authoring.GetJson($"forms/{deletedExpired}/recipients")).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(restored["recipients"]!.AsArray());
    }

    [Fact]
    public async Task Prune_keeps_recipients_for_a_day_after_deletion_then_removes_them()
    {
        await using var host = await FormsSubmissions.StartAsync();
        var keep = await FormsSubmissions.CreateFormAsync(host);
        var lose = await FormsSubmissions.CreateFormAsync(host);
        await SetRecipientsAsync(host, keep, "keep@example.com");
        await SetRecipientsAsync(host, lose, "lose@example.com");
        await DeleteFormAsync(host, lose);
        host.Clock.Advance(TimeSpan.FromHours(2));
        await DeleteFormAsync(host, keep);
        host.Clock.Advance(TimeSpan.FromHours(23));

        // lose was deleted 25 hours ago and keep 23 hours ago.
        await RunPruneAsync(host);
        Assert.Equal(1, await RecipientsAsync(host, keep));
        Assert.Equal(0, await RecipientsAsync(host, lose));

        host.Clock.Advance(TimeSpan.FromHours(2));
        await RunPruneAsync(host);
        Assert.Equal(0, await RecipientsAsync(host, keep));
    }

    [Fact]
    public async Task Prune_counts_from_the_latest_deletion_after_a_restore()
    {
        await using var host = await FormsSubmissions.StartAsync();
        var form = await FormsSubmissions.CreateFormAsync(host);
        await SetRecipientsAsync(host, form, "again@example.com");
        await DeleteFormAsync(host, form);
        host.Clock.Advance(TimeSpan.FromHours(20));
        (await host.Authoring.PostJson($"entries/{form}/restore")).Expect(HttpStatusCode.OK);
        await DeleteFormAsync(host, form);
        host.Clock.Advance(TimeSpan.FromHours(21));

        // 41 hours since the first deletion, but only 21 for the latest one.
        await RunPruneAsync(host);
        Assert.Equal(1, await RecipientsAsync(host, form));

        host.Clock.Advance(TimeSpan.FromHours(4));
        await RunPruneAsync(host);
        Assert.Equal(0, await RecipientsAsync(host, form));
    }

    [Fact]
    public async Task Prune_keeps_recipients_while_a_submission_is_in_its_spam_check()
    {
        var check = new BlockingSpamCheck();
        var sender = new ScriptedEmailSender();
        try
        {
            await using var host = await FormsSubmissions.StartAsync(
                new Dictionary<string, string?> { ["Aronia:Admin:Origin"] = "https://cms.example.com/" },
                configure: cms =>
                {
                    cms.Services.AddSingleton<IFormSpamCheck>(check);
                    cms.Services.AddSingleton<IEmailSender>(sender);
                });
            using var root = FormsSubmissions.Root(host);
            var token = await FormsSubmissions.TokenAsync(host);
            var form = await FormsSubmissions.CreateFormAsync(host);
            await SetRecipientsAsync(host, form, "recipient@example.com");
            var id = Guid.CreateVersion7();
            var sending = FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(id, form, FormsSubmissions.GoodAnswers()));
            await check.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);

            // The submission has read the form and is in its spam check: deleting and pruning now must not take the
            // form's recipients, since the deletion is not yet a day old.
            await DeleteFormAsync(host, form);
            await RunPruneAsync(host);
            Assert.Equal(1, await RecipientsAsync(host, form));

            check.Gate.Set();
            FormsSubmissions.ExpectSent(await sending.WaitAsync(TimeSpan.FromSeconds(10), Ct));
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.forms_submissions WHERE id = $1", id));

            // Once the submission is stored, the deleted form keeps its recipients while it has one, and the email goes out.
            host.Clock.Advance(TimeSpan.FromHours(25));
            await RunPruneAsync(host);
            Assert.Equal(1, await RecipientsAsync(host, form));
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.forms_submissions WHERE id = $1", id));
            Assert.Equal(["recipient@example.com"], sender.Sent.Select(m => m.To));
        }
        finally
        {
            check.Gate.Set();
        }
    }

    [Fact]
    public async Task Prune_waits_for_a_restore_that_holds_the_form_and_keeps_its_recipients()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected,
            "About Postgres' advisory entry locks; SQLite has one writer at a time.");
        await using var host = await FormsSubmissions.StartAsync();
        var form = await FormsSubmissions.CreateFormAsync(host);
        await SetRecipientsAsync(host, form, "restored@example.com");
        await DeleteFormAsync(host, form);
        host.Clock.Advance(TimeSpan.FromHours(25));

        await using var hold = await TestDb.OpenAsync(host);
        var transaction = await hold.BeginAsync();
        // Hold the entry's row so the restore stops after it has taken the entry's lock and before it changes lifecycle.
        await hold.ExecuteAsync("SELECT 1 FROM aronia.entries WHERE id = $1 FOR UPDATE", Guid.Parse(form));
        var restoring = host.Authoring.PostJson($"entries/{form}/restore");
        await WaitForAsync(async () => await EntryLocksAsync(host, form, granted: true) > 0, "the restore took the entry's lock");

        var pruning = RunPruneAsync(host);
        await WaitForAsync(async () => await EntryLocksAsync(host, form, granted: false) > 0, "forms.prune waited for the restore's entry lock");

        // The restore changes the row and commits; prune then sees it active and keeps its recipients.
        await transaction.RollbackAsync(Ct);
        (await restoring.WaitAsync(TimeSpan.FromSeconds(30), Ct)).Expect(HttpStatusCode.OK);
        await pruning.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(1, await RecipientsAsync(host, form));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE id = $1 AND lifecycle = 'active'", Guid.Parse(form)));
    }

    [Fact]
    public async Task Prune_holds_the_form_while_a_restore_waits()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected,
            "About Postgres' advisory entry locks; SQLite has one writer at a time.");
        await using var host = await FormsSubmissions.StartAsync();
        var form = await FormsSubmissions.CreateFormAsync(host);
        await SetRecipientsAsync(host, form, "waiting@example.com");
        await DeleteFormAsync(host, form);
        host.Clock.Advance(TimeSpan.FromHours(25));

        await using var hold = await TestDb.OpenAsync(host);
        var transaction = await hold.BeginAsync();
        // Pause the prune at its delete of the form's recipients, after it has taken the entry's lock.
        await hold.ExecuteAsync("SELECT 1 FROM aronia.forms_recipients WHERE form_id = $1 FOR UPDATE", Guid.Parse(form));
        var pruning = RunPruneAsync(host);
        await WaitForAsync(async () => await EntryLocksAsync(host, form, granted: true) > 0, "forms.prune took the entry's lock");
        var restoring = host.Authoring.PostJson($"entries/{form}/restore");
        await WaitForAsync(async () => await EntryLocksAsync(host, form, granted: false) > 0, "the restore waited for forms.prune's entry lock");

        // Prune removes the recipients, then the restore makes the form active with none.
        await transaction.RollbackAsync(Ct);
        await pruning.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        (await restoring.WaitAsync(TimeSpan.FromSeconds(30), Ct)).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await RecipientsAsync(host, form));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE id = $1 AND lifecycle = 'active'", Guid.Parse(form)));
    }

    [Fact]
    public async Task The_delete_checks_every_form_it_is_given_again()
    {
        // What was a candidate when the forms were listed may have changed before their locks were had.
        await using var host = await FormsSubmissions.StartAsync();
        var restored = await FormsSubmissions.CreateFormAsync(host);
        var submitted = await FormsSubmissions.CreateFormAsync(host);
        var deletedAgain = await FormsSubmissions.CreateFormAsync(host);
        var prunable = await FormsSubmissions.CreateFormAsync(host);
        string[] forms = [restored, submitted, deletedAgain, prunable];
        foreach (var form in forms)
        {
            await SetRecipientsAsync(host, form, "someone@example.com");
            await DeleteFormAsync(host, form);
        }
        host.Clock.Advance(TimeSpan.FromHours(25));
        var deletedBefore = host.Clock.GetUtcNow() - TimeSpan.FromHours(24);
        var storage = host.Services.GetRequiredService<IStorage>();
        IReadOnlyList<Guid> listed;
        await using (var read = await storage.BeginReadAsync(Ct))
        {
            listed = await read.Forms.ListPrunableRecipientFormsAsync(deletedBefore, 10, Ct);
        }
        Assert.Equal(forms.Select(Guid.Parse).Order(), listed.Order());

        (await host.Authoring.PostJson($"entries/{restored}/restore")).Expect(HttpStatusCode.OK);
        await StoreSubmissionAsync(host, submitted, expiresInDays: 1);
        (await host.Authoring.PostJson($"entries/{deletedAgain}/restore")).Expect(HttpStatusCode.OK);
        await DeleteFormAsync(host, deletedAgain);
        await using (var write = await storage.BeginAsync(Ct))
        {
            Assert.Equal(1, await write.Forms.DeletePrunableRecipientsAsync(listed, deletedBefore, Ct));
            await write.CommitAsync(Ct);
        }
        Assert.Equal(1, await RecipientsAsync(host, restored));
        Assert.Equal(1, await RecipientsAsync(host, submitted));
        Assert.Equal(1, await RecipientsAsync(host, deletedAgain));
        Assert.Equal(0, await RecipientsAsync(host, prunable));
    }

    [Fact]
    public async Task Prune_goes_on_until_every_batch_is_done()
    {
        await using var host = await FormsSubmissions.StartAsync();
        // More than two batches of 1,000, written straight to the tables: deleted long ago, with no event left.
        const int forms = 2_001;
        var json = $"[\"{string.Join("\",\"", Enumerable.Range(0, forms).Select(_ => Guid.CreateVersion7()))}\"]";
        await using (var db = await TestDb.OpenAsync(host))
        {
            await db.ExecuteAsync(db.Of(
                $"INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by) SELECT v::uuid, 'form', 'main', 'deleted', now(), '{{}}' FROM jsonb_array_elements_text('{json}') v",
                $"INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by) SELECT value, 'form', 'main', 'deleted', '2026-01-01T00:00:00.000000Z', '{{}}' FROM json_each('{json}')"));
            await db.ExecuteAsync(db.Of(
                $"INSERT INTO aronia.forms_recipients (form_id, site_id, position, email) SELECT v::uuid, 'main', 0, 'someone@example.com' FROM jsonb_array_elements_text('{json}') v",
                $"INSERT INTO forms_recipients (form_id, site_id, position, email) SELECT value, 'main', 0, 'someone@example.com' FROM json_each('{json}')"));
        }

        await RunPruneAsync(host);

        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.forms_recipients"));
        var result = await Database.ScalarTextAsync(host, "SELECT result::text FROM aronia.job_runs WHERE job = 'forms.prune' ORDER BY created_at DESC LIMIT 1");
        Assert.Equal(forms, (int?)JsonNode.Parse(result!)!["recipients"]);
    }

    private static long EntryLockKey(AroniaTestHost host, string form) =>
        PostgresContentStore.EntryLockKey($"aronia:{new NpgsqlConnectionStringBuilder(host.ConnectionString).SearchPath?.Split(',')[0] ?? "aronia"}:", Guid.Parse(form));

    private static Task<long> EntryLocksAsync(AroniaTestHost host, string form, bool granted) =>
        Database.ScalarAsync(host,
            $"SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND granted = {(granted ? "true" : "false")} "
            + "AND database = (SELECT oid FROM pg_database WHERE datname = current_database()) AND ((classid::bigint << 32) | objid::bigint) = $1",
            EntryLockKey(host, form));

    private static async Task WaitForAsync(Func<Task<bool>> condition, string what)
    {
        var started = Stopwatch.GetTimestamp();
        while (!await condition())
        {
            Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(20), what);
            await Task.Delay(25, Ct);
        }
    }

    private sealed class BlockingSpamCheck : IFormSpamCheck
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ManualResetEventSlim Gate { get; } = new(false);

        public ValueTask<bool> IsSpamAsync(FormSpamCheckContext context, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            Gate.Wait(cancellationToken);
            return ValueTask.FromResult(false);
        }
    }
}
