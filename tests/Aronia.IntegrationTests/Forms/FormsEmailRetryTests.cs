using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Email;
using Aronia.Jobs;
using Aronia.Testing;

namespace Aronia.IntegrationTests.Forms;

/// <summary>The email job when something changes between its attempts: the recipients, a run by hand, or an id used again.</summary>
public sealed class FormsEmailRetryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonArray Inputs() => new(
        FormsSubmissions.ShortText("Name", required: true, name: "name"),
        FormsSubmissions.Email("Email", required: true, name: "email"),
        FormsSubmissions.LongText("Message", required: true, name: "message"));

    private static JsonObject Answers() => new() { ["name"] = "Ada", ["email"] = "ada@example.com", ["message"] = "Hello" };

    private static async Task<(AroniaTestHost Host, HttpClient Root, string Token, string Form)> StartAsync(IEmailSender sender, int recipients)
    {
        var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton(sender));
        var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, Inputs());
        (await host.Authoring.PutJson($"forms/{form}/recipients", new JsonObject
        {
            ["form"] = form,
            ["recipients"] = new JsonArray([.. Enumerable.Range(1, recipients).Select(i => (JsonNode)$"r{i:00}@example.com")]),
        })).Expect(HttpStatusCode.OK);
        return (host, root, token, form);
    }

    private static async Task<Guid> SubmitAsync(HttpClient root, string token, string form, string? hidden = null)
    {
        var id = Guid.CreateVersion7();
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(id, form, Answers(), hidden: hidden)));
        return id;
    }

    private static Task<int> RunAsync(AroniaTestHost host) => host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);

    private static async Task AllAttemptsAsync(AroniaTestHost host)
    {
        for (var i = 0; i < 10; i++)
        {
            await RunAsync(host);
            host.Clock.Advance(TimeSpan.FromMinutes(40));
        }
    }

    private static async Task SetAsync(AroniaTestHost host, string form, params string[] to) =>
        (await host.Authoring.PutJson($"forms/{form}/recipients", new JsonObject { ["form"] = form, ["recipients"] = new JsonArray([.. to.Select(t => (JsonNode)t)]) })).Expect(HttpStatusCode.OK);

    private static async Task ByHandAsync(AroniaTestHost host, Guid id) =>
        (await host.Authoring.PostJson("jobs/forms.email/run", new JsonObject { ["input"] = new JsonObject { ["submission"] = id.ToString() } })).Expect(HttpStatusCode.Accepted);

    [Fact]
    public async Task Recipients_that_change_between_attempts_get_one_email_each_and_a_removed_one_gets_none()
    {
        var sender = new ScriptedEmailSender();
        var (host, root, token, form) = await StartAsync(sender, 3);
        await using var _ = host;
        sender.OnSend = (m, _) => m.To == "r02@example.com" ? throw new IOException("x") : ValueTask.CompletedTask;
        var id = await SubmitAsync(root, token, form);
        await RunAsync(host);
        Assert.Equal(2, sender.Sent.Count);
        await SetAsync(host, form, "new@example.com", "r03@example.com", "R01@example.com");
        host.Clock.Advance(TimeSpan.FromMinutes(40));
        await RunAsync(host);
        Assert.Equal(["new@example.com", "r01@example.com", "r03@example.com"], sender.Sent.Select(m => m.To).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_recorded_failure_goes_away_when_nobody_is_left_who_missed_it()
    {
        var sender = new ScriptedEmailSender { OnSend = (_, _) => throw new IOException("x") };
        var (host, root, token, form) = await StartAsync(sender, 1);
        await using var _ = host;
        var id = await SubmitAsync(root, token, form);
        await AllAttemptsAsync(host);
        await SetAsync(host, form);
        await ByHandAsync(host, id);
        await RunAsync(host);
        Assert.Null(await Database.ScalarTextAsync(host, "SELECT failure_reason FROM aronia.forms_submission_emails WHERE submission_id = $1", id));
    }

    [Fact]
    public async Task A_run_by_hand_beside_an_automatic_retry_sends_one_email_each()
    {
        var sender = new ScriptedEmailSender { OnSend = (_, _) => throw new IOException("x") };
        var (host, root, token, form) = await StartAsync(sender, 5);
        await using var _ = host;
        var id = await SubmitAsync(root, token, form);
        await RunAsync(host);
        sender.OnSend = async (_, ct) => await Task.Delay(150, ct);
        host.Clock.Advance(TimeSpan.FromSeconds(31));
        await ByHandAsync(host, id);
        await RunAsync(host);
        Assert.Equal(5, sender.Sent.Count);
    }

    [Fact]
    public async Task An_id_used_again_after_it_expired_sends_its_own_email()
    {
        var sender = new ScriptedEmailSender();
        var (host, root, token, form) = await StartAsync(sender, 1);
        await using var _ = host;
        var id = await SubmitAsync(root, token, form);
        await RunAsync(host);
        host.Clock.Advance(TimeSpan.FromDays(31));
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(id, form, Answers())));
        await RunAsync(host);
        Assert.Equal(2, sender.Sent.Count);
        Assert.Equal("ada@example.com", sender.Sent[1].ReplyTo);
    }
}
