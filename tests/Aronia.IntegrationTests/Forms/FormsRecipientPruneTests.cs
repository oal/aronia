using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Jobs;
using Aronia.Storage;
using Aronia.TestStorage;
using Aronia.Testing;

namespace Aronia.IntegrationTests.Forms;

/// <summary>
/// Issue 1064: forms.prune removes the recipients of a deleted form that has no submissions left. A form that was
/// never deleted, and a deleted form that still has submissions, keep theirs.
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

        (await host.Authoring.PostJson("jobs/forms.prune/run", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.Accepted);
        await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);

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
    public async Task Prune_keeps_recipients_while_a_restore_holds_the_form()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected,
            "SQLite has one writer, so a restore and prune cannot interleave; on Postgres prune skips a locked entry.");
        await using var host = await FormsSubmissions.StartAsync();
        var form = await FormsSubmissions.CreateFormAsync(host);
        await SetRecipientsAsync(host, form, "restored@example.com");
        await DeleteFormAsync(host, form);
        var storage = host.Services.GetRequiredService<IStorage>();
        await using var restore = await TestDb.OpenAsync(host);
        var transaction = await restore.BeginAsync();
        await restore.ExecuteAsync("UPDATE aronia.entries SET lifecycle = 'active' WHERE id = $1", Guid.Parse(form));
        await using (var prune = await storage.BeginAsync(Ct))
        {
            Assert.Equal(0, await prune.Forms.DeleteRecipientsWithoutFormAsync(Ct));
            await prune.CommitAsync(Ct);
        }
        Assert.Equal(1, await RecipientsAsync(host, form));
        await transaction.CommitAsync(Ct);
    }

    [Fact]
    public async Task Prune_keeps_recipients_while_a_submission_is_being_stored()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected,
            "SQLite has one writer, so a submission and prune cannot interleave; on Postgres prune skips the entry a submission shares.");
        await using var host = await FormsSubmissions.StartAsync();
        var form = await FormsSubmissions.CreateFormAsync(host);
        await SetRecipientsAsync(host, form, "submitted@example.com");
        await DeleteFormAsync(host, form);
        var storage = host.Services.GetRequiredService<IStorage>();
        var at = host.Clock.GetUtcNow();
        await using (var storing = await storage.BeginAsync(Ct))
        {
            await storing.Forms.StoreAsync(new FormSubmissionRow(Guid.CreateVersion7(at), "main", "en", Guid.Parse(form), "Contact us",
                [new FormSubmissionAnswer("name", "Name", "name", ["Ada"], [], null)],
                at, at.AddDays(30), at.AddDays(30), false, null, null, "Thank you.", null), Ct);
            await using (var prune = await storage.BeginAsync(Ct))
            {
                Assert.Equal(0, await prune.Forms.DeleteRecipientsWithoutFormAsync(Ct));
                await prune.CommitAsync(Ct);
            }
            await storing.CommitAsync(Ct);
        }
        Assert.Equal(1, await RecipientsAsync(host, form));
    }
}
