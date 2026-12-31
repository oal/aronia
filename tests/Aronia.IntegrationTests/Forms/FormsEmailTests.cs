using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Content;
using Aronia.Email;
using Aronia.Events;
using Aronia.Forms;
using Aronia.Hosting;
using Aronia.Identity;
using Aronia.Jobs;
using Aronia.Operations;
using Aronia.Operations.Tokens;
using Aronia.Problems;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests.Forms;

/// <summary>
/// Issue 832: a form submission is passed on by email to its recipients and as <c>form.submitted</c> to code and
/// webhooks, once, in the transaction that stores it.
/// </summary>
public sealed class FormsEmailTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonArray ContactInputs(bool norwegian = false) => new(
        FormsSubmissions.ShortText(norwegian ? "Navn" : "Name", required: true, name: "name"),
        FormsSubmissions.Email(norwegian ? "E-post" : "Email", required: true, name: "email"),
        FormsSubmissions.LongText(norwegian ? "Melding" : "Message", required: true, name: "message"));

    private static async Task SetRecipientsAsync(AroniaTestHost host, string form, params string[] recipients) =>
        (await host.Authoring.PutJson($"forms/{form}/recipients", new JsonObject
        {
            ["form"] = form,
            ["recipients"] = new JsonArray([.. recipients.Select(r => (JsonNode)r)]),
        })).Expect(System.Net.HttpStatusCode.OK);

    private static async Task<Guid> SubmitAsync(AroniaTestHost host, HttpClient root, string token, string form, JsonObject answers,
        string locale = "en", string? hidden = null, Action<HttpRequestMessage>? configure = null)
    {
        var id = Guid.CreateVersion7();
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(id, form, answers, locale: locale, hidden: hidden), configure));
        return id;
    }

    private static JsonObject ContactAnswers(string name = "Ada", string email = "ada@example.com", string message = "Hello there") => new()
    {
        ["name"] = name,
        ["email"] = email,
        ["message"] = message,
    };

    private static Task<int> RunJobsAsync(AroniaTestHost host) =>
        host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);

    /// <summary>Runs the job's attempt number <paramref name="attempt"/> after the scheduler's backoff before it.</summary>
    private static async Task<int> RunAttemptAsync(AroniaTestHost host, int attempt)
    {
        if (attempt > 1)
        {
            host.Clock.Advance(TimeSpan.FromSeconds((30 * Math.Pow(2, attempt - 2)) + 1));
        }
        return await RunJobsAsync(host);
    }

    private static Task<long> EventCountAsync(AroniaTestHost host, string type) => Database.CountEventsAsync(host, type);

    private static async Task<JsonObject> SubmissionItemAsync(AroniaTestHost host, string form, Guid id)
    {
        var list = (await host.Authoring.GetJson($"forms/{form}/submissions?limit=100")).Expect(System.Net.HttpStatusCode.OK).Json;
        return list["items"]!.AsArray().OfType<JsonObject>().Single(i => (string?)i["id"] == id.ToString());
    }

    [Fact]
    public async Task A_submission_emails_each_recipient_in_its_language_with_the_stored_labels_and_reply_to()
    {
        var sender = new ScriptedEmailSender();
        await using var host = await FormsSubmissions.StartAsync(
            new Dictionary<string, string?> { ["Aronia:Admin:Origin"] = "https://cms.example.com/" },
            configure: cms => cms.Services.AddSingleton<IEmailSender>(sender));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        await SetRecipientsAsync(host, form, "first@example.com", "second@example.com");
        var id = await SubmitAsync(host, root, token, form, ContactAnswers());
        Assert.Equal(1, await RunJobsAsync(host));

        Assert.Equal(2, sender.Sent.Count);
        Assert.Equal(["first@example.com", "second@example.com"], sender.Sent.Select(m => m.To).Order(StringComparer.Ordinal));
        foreach (var message in sender.Sent)
        {
            Assert.Equal("New submission: Contact us", message.Subject);
            Assert.Equal("ada@example.com", message.ReplyTo);
            Assert.Equal("en", message.Language);
            Assert.True(message.Private);
            Assert.Equal(
                "Someone has sent the form \"Contact us\".\nSent: 2027-03-01 09:00 UTC\n\nName\n  Ada\n\nEmail\n  ada@example.com\n\n"
                + $"Message\n  Hello there\n\nOpen it in the admin: https://cms.example.com/admin/forms/{form}",
                message.Text);
            Assert.DoesNotContain("first@example.com", message.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("second@example.com", message.Text, StringComparison.Ordinal);
        }
        Assert.Equal(1, await EventCountAsync(host, "form.submitted"));
        var payload = await Database.ScalarTextAsync(host,
            "SELECT payload::text FROM aronia.events WHERE type = 'form.submitted' ORDER BY position DESC LIMIT 1");
        var json = JsonNode.Parse(payload!)!.AsObject();
        Assert.Equal(id.ToString(), (string?)json["submission"]);
        Assert.Equal(form, (string?)json["form"]);
        Assert.Equal("main", (string?)json["site"]);
        Assert.Equal("en", (string?)json["locale"]);
        Assert.Null(json["language"]);
        Assert.Equal("system:forms.submit", await Database.ScalarTextAsync(host,
            "SELECT actor->>'id' FROM aronia.events WHERE type = 'form.submitted' ORDER BY position DESC LIMIT 1"));
    }

    [Fact]
    public async Task A_norwegian_submission_is_emailed_in_norwegian()
    {
        var sender = new ScriptedEmailSender();
        await using var host = await FormsSubmissions.StartAsync(
            new Dictionary<string, string?> { ["Aronia:Admin:Origin"] = "https://cms.example.com" },
            configure: cms => cms.Services.AddSingleton<IEmailSender>(sender));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs(norwegian: true), locale: "nb", title: "Kontakt oss");
        await SetRecipientsAsync(host, form, "mottaker@example.com");
        await SubmitAsync(host, root, token, form, ContactAnswers("Ada", "ada@example.com", "Hei der"), locale: "nb");
        Assert.Equal(1, await RunJobsAsync(host));

        var message = Assert.Single(sender.Sent);
        Assert.Equal("Ny innsending: Kontakt oss", message.Subject);
        Assert.Equal("nb", message.Language);
        Assert.Equal("ada@example.com", message.ReplyTo);
        Assert.True(message.Private);
        Assert.Equal(
            "Noen har sendt inn skjemaet «Kontakt oss».\nSendt: 2027-03-01 09:00 UTC\n\nNavn\n  Ada\n\nE-post\n  ada@example.com\n\n"
            + $"Melding\n  Hei der\n\nÅpne den i administrasjonen: https://cms.example.com/admin/forms/{form}",
            message.Text);
    }

    [Fact]
    public async Task The_link_only_setting_sends_no_answers_and_no_reply_to_and_needs_the_admin_origin()
    {
        var refused = await Assert.ThrowsAsync<AroniaStartupException>(() => FormsSubmissions.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Forms:EmailLinkOnly"] = "true",
        }));
        Assert.Contains("Aronia:Forms:EmailLinkOnly", refused.Message, StringComparison.Ordinal);
        Assert.Contains("Aronia:Admin:Origin", refused.Message, StringComparison.Ordinal);

        var sender = new ScriptedEmailSender();
        await using var host = await FormsSubmissions.StartAsync(
            new Dictionary<string, string?>
            {
                ["Aronia:Forms:EmailLinkOnly"] = "true",
                ["Aronia:Admin:Origin"] = "https://cms.example.com",
            },
            configure: cms => cms.Services.AddSingleton<IEmailSender>(sender));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var english = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        var norwegian = await FormsSubmissions.CreateFormAsync(host, ContactInputs(norwegian: true), locale: "nb", title: "Kontakt oss");
        await SetRecipientsAsync(host, english, "en@example.com");
        await SetRecipientsAsync(host, norwegian, "nb@example.com");
        await SubmitAsync(host, root, token, english, ContactAnswers());
        await SubmitAsync(host, root, token, norwegian, ContactAnswers("Ada", "ada@example.com", "Hei der"), locale: "nb");
        Assert.Equal(2, await RunJobsAsync(host));

        Assert.Equal(2, sender.Sent.Count);
        var en = sender.Sent.Single(m => m.To == "en@example.com");
        Assert.Null(en.ReplyTo);
        Assert.True(en.Private);
        Assert.Equal(
            $"Someone has sent the form \"Contact us\".\nSent: 2027-03-01 09:00 UTC\n\nOpen it in the admin: https://cms.example.com/admin/forms/{english}",
            en.Text);
        Assert.DoesNotContain("Ada", en.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("ada@example.com", en.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Hello there", en.Text, StringComparison.Ordinal);

        var nb = sender.Sent.Single(m => m.To == "nb@example.com");
        Assert.Null(nb.ReplyTo);
        Assert.Equal(
            $"Noen har sendt inn skjemaet «Kontakt oss».\nSendt: 2027-03-01 09:00 UTC\n\nÅpne den i administrasjonen: https://cms.example.com/admin/forms/{norwegian}",
            nb.Text);
        Assert.DoesNotContain("Ada", nb.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("ada@example.com", nb.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Hei der", nb.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_link_only_setting_and_without_an_origin_the_email_has_no_link()
    {
        var sender = new ScriptedEmailSender();
        await using var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton<IEmailSender>(sender));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        await SetRecipientsAsync(host, form, "one@example.com");
        await SubmitAsync(host, root, token, form, ContactAnswers());
        Assert.Equal(1, await RunJobsAsync(host));
        var message = Assert.Single(sender.Sent);
        Assert.Equal("ada@example.com", message.ReplyTo);
        Assert.Equal(
            "Someone has sent the form \"Contact us\".\nSent: 2027-03-01 09:00 UTC\n\nName\n  Ada\n\nEmail\n  ada@example.com\n\nMessage\n  Hello there",
            message.Text);
        Assert.DoesNotContain("http", message.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("/admin/forms/", message.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failing_recipient_does_not_stop_the_others_and_a_retry_sends_only_to_the_rest()
    {
        const string Fail = "fail@example.com";
        var sender = new ScriptedEmailSender
        {
            OnSend = (message, _) => message.To == Fail ? throw new IOException($"Could not send to {message.To}: {message.Text}") : ValueTask.CompletedTask,
        };
        await using var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton<IEmailSender>(sender));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        await SetRecipientsAsync(host, form, "ok@example.com", Fail, "after@example.com");
        var id = await SubmitAsync(host, root, token, form, ContactAnswers());

        // The first attempt sends to ok and after, though fail fails in between, and is kept for a retry.
        Assert.Equal(1, await RunJobsAsync(host));
        Assert.Equal(["after@example.com", "ok@example.com"], sender.Sent.Select(m => m.To).Order(StringComparer.Ordinal));
        Assert.Null((await SubmissionItemAsync(host, form, id))["emailFailure"]);

        // Later attempts try only fail, and its failure on the last attempt is recorded for good.
        for (var attempt = 2; attempt <= FormSubmissionEmailJob.Definition.MaxAttempts; attempt++)
        {
            Assert.Equal(1, await RunAttemptAsync(host, attempt));
            Assert.Equal(2, sender.Sent.Count);
        }

        var item = await SubmissionItemAsync(host, form, id);
        Assert.Equal("sendFailed", (string?)item["emailFailure"]!["reason"]);
        Assert.Equal(1L, (long?)item["emailFailure"]!["recipients"]);
        var read = (await host.Authoring.GetJson($"forms/{form}/submissions/{id}")).Expect(System.Net.HttpStatusCode.OK).Json;
        Assert.Equal("sendFailed", (string?)read["emailFailure"]!["reason"]);
        Assert.Equal(1L, (long?)read["emailFailure"]!["recipients"]);
        var stored = await StoredAsync(host, id);
        Assert.Equal(TimeSpan.FromDays(30), stored!.DeleteAt - stored.ReceivedAt);
    }

    [Fact]
    public async Task A_retry_after_a_transient_failure_sends_only_to_the_recipient_that_failed()
    {
        const string Flaky = "flaky@example.com";
        var failures = 0;
        var sender = new ScriptedEmailSender
        {
            OnSend = (message, _) => message.To == Flaky && Interlocked.Increment(ref failures) == 1
                ? throw new IOException("The mail server is away.")
                : ValueTask.CompletedTask,
        };
        await using var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton<IEmailSender>(sender));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        await SetRecipientsAsync(host, form, "first@example.com", Flaky);
        var id = await SubmitAsync(host, root, token, form, ContactAnswers());

        Assert.Equal(1, await RunJobsAsync(host));
        Assert.Equal(["first@example.com"], sender.Sent.Select(m => m.To));
        host.Clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(1, await RunJobsAsync(host));
        Assert.Equal(["first@example.com", Flaky], sender.Sent.Select(m => m.To));
        Assert.Null((await SubmissionItemAsync(host, form, id))["emailFailure"]);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.job_runs WHERE job = 'forms.email' AND state = 'succeeded'"));
    }

    [Fact]
    public async Task The_same_id_sent_twice_sends_one_email_and_one_event()
    {
        var sender = new ScriptedEmailSender();
        await using var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton<IEmailSender>(sender));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        await SetRecipientsAsync(host, form, "one@example.com");
        var id = Guid.CreateVersion7();
        var body = FormsSubmissions.Submission(id, form, ContactAnswers());
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token, body));
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token, body.DeepClone().AsObject()));
        Assert.Equal(1, await RunJobsAsync(host));
        var message = Assert.Single(sender.Sent);
        Assert.Equal("one@example.com", message.To);
        Assert.Equal(1, await EventCountAsync(host, "form.submitted"));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.job_runs WHERE job = 'forms.email'"));
    }

    [Fact]
    public async Task Moving_a_submission_out_of_spam_twice_sends_one_email_and_one_event()
    {
        var sender = new ScriptedEmailSender();
        await using var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton<IEmailSender>(sender));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        await SetRecipientsAsync(host, form, "one@example.com");
        var id = await SubmitAsync(host, root, token, form, ContactAnswers(), hidden: "bot");
        Assert.Equal(0, await EventCountAsync(host, "form.submitted"));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.job_runs WHERE job = 'forms.email'"));

        var body = new JsonObject { ["form"] = form, ["submissions"] = new JsonArray(id.ToString()), ["spam"] = false };
        (await host.Authoring.PostJson($"forms/{form}/submissions/spam", body.DeepClone())).Expect(System.Net.HttpStatusCode.OK);
        (await host.Authoring.PostJson($"forms/{form}/submissions/spam", body.DeepClone())).Expect(System.Net.HttpStatusCode.OK);
        Assert.Equal(1, await RunJobsAsync(host));
        Assert.Single(sender.Sent);
        Assert.Equal(1, await EventCountAsync(host, "form.submitted"));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.job_runs WHERE job = 'forms.email'"));
    }

    [Fact]
    public async Task Two_not_spam_calls_at_the_same_time_send_one_email_and_one_event()
    {
        var sender = new ScriptedEmailSender();
        await using var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton<IEmailSender>(sender));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        await SetRecipientsAsync(host, form, "one@example.com");
        var id = await SubmitAsync(host, root, token, form, ContactAnswers(), hidden: "bot");

        var body = new JsonObject { ["form"] = form, ["submissions"] = new JsonArray(id.ToString()), ["spam"] = false };
        using var first = host.CreateAuthoringClient();
        using var second = host.CreateAuthoringClient();
        var replies = await Task.WhenAll(first.PostJson($"forms/{form}/submissions/spam", body.DeepClone()),
            second.PostJson($"forms/{form}/submissions/spam", body.DeepClone()));
        Assert.All(replies, reply => reply.Expect(System.Net.HttpStatusCode.OK));
        Assert.Equal(1, replies.Sum(reply => (long?)reply.Json["changed"] ?? 0));
        Assert.Equal(1, await RunJobsAsync(host));
        Assert.Single(sender.Sent);
        Assert.Equal(1, await EventCountAsync(host, "form.submitted"));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.job_runs WHERE job = 'forms.email'"));
    }

    [Fact]
    public async Task A_webhook_limited_to_one_language_gets_only_that_languages_event_and_its_receiver_reads_answers_with_forms_read()
    {
        await using var host = await FormsSubmissions.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Access:Roles:formsReader:0"] = "content.read",
            ["Aronia:Access:Roles:formsReader:1"] = "forms.readSubmissions",
            ["Aronia:Access:Roles:contentOnly:0"] = "content.read",
            ["Aronia:Access:Grants:reader@example.com:Roles:0"] = "formsReader",
            ["Aronia:Access:Grants:content@example.com:Roles:0"] = "contentOnly",
        });
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var english = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        var norwegian = await FormsSubmissions.CreateFormAsync(host, ContactInputs(norwegian: true), locale: "nb", title: "Kontakt oss");
        var webhook = (await host.Authoring.PostJson("webhooks", new JsonObject
        {
            ["name"] = "norwegian only",
            ["url"] = "https://hooks.example.com/form",
            ["events"] = new JsonArray("form.submitted"),
            ["locales"] = new JsonArray("nb"),
        })).Expect(System.Net.HttpStatusCode.Created).Json["webhook"]!["id"]!.ToString();
        var englishId = await SubmitAsync(host, root, token, english, ContactAnswers());
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var norwegianId = await SubmitAsync(host, root, token, norwegian, ContactAnswers(), locale: "nb");
        await host.WaitForEventsAsync(Ct);
        Assert.True(await host.Services.GetRequiredService<Aronia.Webhooks.WebhookDispatcher>().RunAsync(Ct) > 0);
        var deliveries = (await host.Authoring.GetJson($"webhooks/{webhook}/deliveries?payloads=true&limit=100"))
            .Expect(System.Net.HttpStatusCode.OK).Json["items"]!.AsArray().OfType<JsonObject>().ToList();
        var delivery = Assert.Single(deliveries);
        Assert.Equal("form.submitted", (string?)delivery["type"]);
        var payload = delivery["payload"]!["data"]!["payload"]!;
        Assert.Equal(norwegianId.ToString(), (string?)payload["submission"]);
        Assert.Equal("nb", (string?)payload["locale"]);
        Assert.DoesNotContain(englishId.ToString(), delivery.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Ada", delivery.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("ada@example.com", delivery.ToJsonString(), StringComparison.Ordinal);

        // The receiver uses the ids and a token with forms:read; without the permission it is refused.
        var receivedForm = (string?)payload["form"]!;
        var receivedId = (string?)payload["submission"]!;
        using var reader = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync("reader@example.com", "Reader", ["content:read", "forms:read"], Ct));
        var read = (await reader.GetJson($"forms/{receivedForm}/submissions/{receivedId}")).Expect(System.Net.HttpStatusCode.OK).Json;
        Assert.Equal("Ada", (string?)read["answers"]![0]!["values"]![0]);
        using var contentOnly = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync("content@example.com", "Content", ["content:read", "forms:read"], Ct));
        (await contentOnly.GetJson($"forms/{receivedForm}/submissions/{receivedId}"))
            .Problem(System.Net.HttpStatusCode.Forbidden, "refused", "missingPermission");
    }

    [Fact]
    public async Task A_deleted_submission_ends_the_email_job_without_an_error()
    {
        var sender = new ScriptedEmailSender();
        await using var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton<IEmailSender>(sender));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        await SetRecipientsAsync(host, form, "one@example.com");
        var id = await SubmitAsync(host, root, token, form, ContactAnswers());
        var storage = host.Services.GetRequiredService<Aronia.Storage.IStorage>();
        await using (var session = await storage.BeginAsync(Ct))
        {
            Assert.Equal([id], await session.Forms.DeleteAsync("main", Guid.Parse(form), [id], host.Clock.GetUtcNow(), Ct));
            await session.CommitAsync(Ct);
        }
        Assert.Equal(1, await RunJobsAsync(host));
        Assert.Empty(sender.Sent);
        var state = await Database.ScalarTextAsync(host, "SELECT state FROM aronia.job_runs WHERE job = 'forms.email' ORDER BY created_at DESC LIMIT 1");
        Assert.Equal("succeeded", state);
        var error = await Database.ScalarTextAsync(host, "SELECT error FROM aronia.job_runs WHERE job = 'forms.email' ORDER BY created_at DESC LIMIT 1");
        Assert.Null(error);
        var result = await Database.ScalarTextAsync(host, "SELECT result::text FROM aronia.job_runs WHERE job = 'forms.email' ORDER BY created_at DESC LIMIT 1");
        Assert.Equal("submissionMissing", (string?)JsonNode.Parse(result!)!["skipped"]);
    }

    [Fact]
    public async Task No_recipients_when_the_job_runs_sends_nothing_and_live_recipients_are_read_then()
    {
        var sender = new ScriptedEmailSender();
        await using var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton<IEmailSender>(sender));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);

        // A form with no recipients: the event is still written, and the email job has nothing to do.
        var noRecipients = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        await SubmitAsync(host, root, token, noRecipients, ContactAnswers());
        Assert.Equal(1, await EventCountAsync(host, "form.submitted"));
        Assert.Equal(1, await RunJobsAsync(host));
        Assert.Empty(sender.Sent);

        // Recipients added after the submission are read when the job runs.
        var live = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        var liveId = await SubmitAsync(host, root, token, live, ContactAnswers());
        await SetRecipientsAsync(host, live, "added@example.com");
        Assert.Equal(1, await RunJobsAsync(host));
        var message = Assert.Single(sender.Sent);
        Assert.Equal("added@example.com", message.To);
        Assert.Equal(2, await EventCountAsync(host, "form.submitted"));
        Assert.Null((await SubmissionItemAsync(host, live, liveId))["emailFailure"]);
    }

    [Fact]
    public async Task An_unpublished_or_deleted_form_still_sends_its_stored_submission()
    {
        var sender = new ScriptedEmailSender();
        await using var host = await FormsSubmissions.StartAsync(
            new Dictionary<string, string?> { ["Aronia:Admin:Origin"] = "https://cms.example.com" },
            configure: cms => cms.Services.AddSingleton<IEmailSender>(sender));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);

        var unpublished = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        await SetRecipientsAsync(host, unpublished, "unpublished@example.com");
        await SubmitAsync(host, root, token, unpublished, ContactAnswers());
        (await host.Authoring.PostJson($"entries/{unpublished}/unpublish")).Expect(System.Net.HttpStatusCode.OK);

        var deleted = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        await SetRecipientsAsync(host, deleted, "deleted@example.com");
        await SubmitAsync(host, root, token, deleted, ContactAnswers());
        (await host.Authoring.PostJson($"entries/{deleted}/delete")).Expect(System.Net.HttpStatusCode.OK);
        Assert.Equal(2, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.forms_recipients WHERE form_id IN ($1, $2)", Guid.Parse(unpublished), Guid.Parse(deleted)));

        Assert.Equal(2, await RunJobsAsync(host));
        Assert.Equal(["deleted@example.com", "unpublished@example.com"],
            sender.Sent.Select(m => m.To).Order(StringComparer.Ordinal));
        foreach (var message in sender.Sent)
        {
            Assert.Equal("New submission: Contact us", message.Subject);
            Assert.Contains("Name\n  Ada", message.Text, StringComparison.Ordinal);
            Assert.Equal("ada@example.com", message.ReplyTo);
        }
    }

    [Fact]
    public async Task A_job_run_by_hand_for_a_spam_submission_sends_nothing()
    {
        var sender = new ScriptedEmailSender();
        await using var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton<IEmailSender>(sender));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        await SetRecipientsAsync(host, form, "one@example.com");
        var id = await SubmitAsync(host, root, token, form, ContactAnswers(), hidden: "bot");
        (await host.Authoring.PostJson("jobs/forms.email/run", new JsonObject
        {
            ["input"] = new JsonObject { ["submission"] = id.ToString() },
        })).Expect(System.Net.HttpStatusCode.Accepted);
        Assert.Equal(1, await RunJobsAsync(host));
        Assert.Empty(sender.Sent);
        var result = await Database.ScalarTextAsync(host, "SELECT result::text FROM aronia.job_runs WHERE job = 'forms.email' ORDER BY created_at DESC LIMIT 1");
        Assert.Equal("notPassedOn", (string?)JsonNode.Parse(result!)!["skipped"]);
    }

    [Fact]
    public async Task Reply_to_survives_when_it_was_spam_first_and_the_input_was_removed()
    {
        var sender = new ScriptedEmailSender();
        await using var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton<IEmailSender>(sender));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        await SetRecipientsAsync(host, form, "one@example.com");
        var id = await SubmitAsync(host, root, token, form, ContactAnswers(), hidden: "bot");
        (await host.Authoring.PatchJson($"entries/{form}", new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared",
            ["set"] = new JsonObject
            {
                ["inputs"] = new JsonArray(
                    FormsSubmissions.ShortText("Name", required: true, name: "name"),
                    FormsSubmissions.LongText("Message", required: true, name: "message")),
            },
        })).Expect(System.Net.HttpStatusCode.OK);
        await FormsSubmissions.PublishFormAsync(host, form);
        (await host.Authoring.PostJson($"forms/{form}/submissions/spam", new JsonObject
        {
            ["form"] = form, ["submissions"] = new JsonArray(id.ToString()), ["spam"] = false,
        })).Expect(System.Net.HttpStatusCode.OK);
        Assert.Equal(1, await RunJobsAsync(host));
        var message = Assert.Single(sender.Sent);
        Assert.Equal("ada@example.com", message.ReplyTo);
        Assert.Contains("Email\n  ada@example.com", message.Text, StringComparison.Ordinal);
    }
    [Fact]
    public async Task No_sender_warns_at_startup_and_shows_in_the_inbox()
    {
        var logs = new SubmissionLogs();
        var host = await FormsSubmissions.StartAsync(logs: logs);
        try
        {
            using var root = FormsSubmissions.Root(host);
            var token = await FormsSubmissions.TokenAsync(host);
            var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
            await SetRecipientsAsync(host, form, "one@example.com");
            host = await host.RestartAsync();
            Assert.Contains(logs.Lines, line => line.Contains("no email sender", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(logs.Lines, line => line.Contains("Aronia:Email:From", StringComparison.Ordinal));

            var list = (await host.Authoring.GetJson("forms")).Expect(System.Net.HttpStatusCode.OK).Json;
            Assert.False((bool)list["emailSender"]!);
            var item = list["items"]!.AsArray().OfType<JsonObject>().Single(i => (string?)i["id"] == form);
            Assert.True((bool)item["hasRecipients"]!);
            var submissions = (await host.Authoring.GetJson($"forms/{form}/submissions")).Expect(System.Net.HttpStatusCode.OK).Json;
            Assert.False((bool)submissions["emailSender"]!);
            Assert.True((bool)submissions["hasRecipients"]!);

            using var root2 = FormsSubmissions.Root(host);
            var id = await SubmitAsync(host, root2, token, form, ContactAnswers());
            Assert.Equal(1, await RunJobsAsync(host));
            var failedItem = await SubmissionItemAsync(host, form, id);
            Assert.Equal("noEmailSender", (string?)failedItem["emailFailure"]!["reason"]);
            Assert.Equal(1L, (long?)failedItem["emailFailure"]!["recipients"]);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_failed_sending_leaves_no_answer_or_address_in_logs_jobs_or_events()
    {
        const string Answer = "UNIQUE-ANSWER-832";
        const string VisitorEmail = "visitor-secret-832@example.com";
        const string Recipient = "recipient-secret-832@example.com";
        var logs = new SubmissionLogs();
        var sender = new ScriptedEmailSender
        {
            OnSend = (message, _) => throw new IOException($"SMTP error for {message.To} with text {message.Text}"),
        };
        await using var host = await FormsSubmissions.StartAsync(
            new Dictionary<string, string?> { ["Aronia:Admin:Origin"] = "https://cms.example.com" },
            configure: cms => cms.Services.AddSingleton<IEmailSender>(sender), logs: logs);
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        await SetRecipientsAsync(host, form, Recipient);
        var id = await SubmitAsync(host, root, token, form, ContactAnswers(Answer, VisitorEmail, Answer));

        for (var attempt = 1; attempt <= FormSubmissionEmailJob.Definition.MaxAttempts; attempt++)
        {
            Assert.Equal(1, await RunAttemptAsync(host, attempt));
        }

        var item = await SubmissionItemAsync(host, form, id);
        Assert.Equal("sendFailed", (string?)item["emailFailure"]!["reason"]);
        Assert.Equal(1L, (long?)item["emailFailure"]!["recipients"]);
        Assert.False(item.ToJsonString().Contains(Recipient, StringComparison.Ordinal));
        Assert.False(item.ToJsonString().Contains(Answer, StringComparison.Ordinal));
        Assert.False(item.ToJsonString().Contains(VisitorEmail, StringComparison.Ordinal));

        var surfaces = new Dictionary<string, string>
        {
            ["events"] = await AllTextAsync(host, "SELECT * FROM aronia.events"),
            ["job runs"] = await AllTextAsync(host, "SELECT * FROM aronia.job_runs"),
            ["jobs"] = await AllTextAsync(host, "SELECT * FROM aronia.jobs"),
            ["logs"] = string.Join('\n', logs.Lines),
            ["email state"] = await AllTextAsync(host, "SELECT * FROM aronia.forms_submission_emails"),
        };
        foreach (var (where, text) in surfaces)
        {
            foreach (var secret in new[] { Answer, VisitorEmail, Recipient, "SMTP error" })
            {
                Assert.False(text.Contains(secret, StringComparison.Ordinal), $"{where} holds '{secret}'.");
            }
        }
        var error = await Database.ScalarTextAsync(host, "SELECT error FROM aronia.job_runs WHERE job = 'forms.email' ORDER BY created_at DESC LIMIT 1");
        Assert.Contains("sendFailed", error!, StringComparison.Ordinal);
        Assert.Contains("1 recipient(s)", error!, StringComparison.Ordinal);
        Assert.Contains(logs.Lines, line => line.Contains("IOException", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Lines, line => line.Contains("SMTP error", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_line_break_in_the_first_email_input_is_refused_and_cannot_become_a_header()
    {
        var sender = new ScriptedEmailSender();
        await using var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton<IEmailSender>(sender));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        await SetRecipientsAsync(host, form, "one@example.com");

        var badId = Guid.CreateVersion7();
        var reply = await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(badId, form, ContactAnswers("Ada", "ada@example.com\r\nBcc: evil@example.com")));
        FormsSubmissions.ExpectProblems(reply, ("email", "Enter a valid email address."));
        Assert.Equal(0, await StoredCountAsync(host));
        Assert.Equal(0, await EventCountAsync(host, "form.submitted"));

        // Even a row written straight to storage cannot put a line break into reply-to: the job drops it.
        var at = host.Clock.GetUtcNow();
        var formId = Guid.Parse(form);
        var id = Guid.CreateVersion7();
        var answers = new List<Aronia.Storage.FormSubmissionAnswer>
        {
            new("name", "Name", "name", ["Ada"], [], null),
            new("email", "Email", "email", ["ada@example.com\r\nBcc: evil@example.com"], [], null),
            new("message", "Message", "message", ["Hello there"], [], null),
        };
        var storage = host.Services.GetRequiredService<Aronia.Storage.IStorage>();
        await using (var session = await storage.BeginAsync(Ct))
        {
            await session.Forms.StoreOnceAsync(new Aronia.Storage.FormSubmissionRow(id, "main", "en", formId, "Contact us", answers,
                at, at.AddDays(30), at.AddDays(30), false, null, null, "Thank you.", null), Ct);
            Assert.True(await session.Forms.TryClaimPassOnAsync(id, Ct));
            await session.Forms.SetReplyToKeyAsync(id, "email", Ct);
            await session.CommitAsync(Ct);
        }
        await host.Services.GetRequiredService<IJobQueue>().QueueAsync<FormSubmissionEmailJob, FormSubmissionEmailInput>(
            new FormSubmissionEmailInput(id), ct: Ct);
        Assert.Equal(1, await RunJobsAsync(host));
        var message = Assert.Single(sender.Sent);
        Assert.Null(message.ReplyTo);
        Assert.DoesNotContain("\r", message.Subject, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", message.Subject, StringComparison.Ordinal);
        var refused = Assert.Throws<ArgumentException>(() => new EmailMessage("one@example.com", "Subject", "Text")
        {
            ReplyTo = "ada@example.com\r\nBcc: evil@example.com",
        });
        Assert.Contains("ReplyTo", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_host_that_stops_after_the_first_of_three_recipients_sends_only_to_the_rest_later()
    {
        var sender = new ScriptedEmailSender();
        var calls = 0;
        using var stop = new CancellationTokenSource();
        sender.OnSend = (_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 2)
            {
                stop.Cancel();
                throw new OperationCanceledException();
            }
            return ValueTask.CompletedTask;
        };
        var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton<IEmailSender>(sender));
        try
        {
            using var root = FormsSubmissions.Root(host);
            var token = await FormsSubmissions.TokenAsync(host);
            var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
            await SetRecipientsAsync(host, form, "first@example.com", "second@example.com", "third@example.com");
            await SubmitAsync(host, root, token, form, ContactAnswers());
            var scheduler = host.Services.GetRequiredService<JobScheduler>();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scheduler.RunPendingAsync(stop.Token));
            Assert.Equal(["first@example.com"], sender.Sent.Select(m => m.To));

            // The host comes back over the same database; the first recipient was remembered before the stop.
            sender.OnSend = null;
            host = await host.RestartAsync();
            host.Clock.Advance(TimeSpan.FromMinutes(2));
            Assert.Equal(1, await RunJobsAsync(host));
            Assert.Equal(["first@example.com", "second@example.com", "third@example.com"],
                sender.Sent.Select(m => m.To).Order(StringComparer.Ordinal));
            Assert.Equal(3, sender.Sent.Count);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task Restored_mode_sends_no_email_or_event_and_nothing_later_for_what_came_in_then()
    {
        var sender = new ScriptedEmailSender();
        var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton<IEmailSender>(sender));
        try
        {
            using (var root = FormsSubmissions.Root(host))
            {
                var token = await FormsSubmissions.TokenAsync(host);
                var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
                await SetRecipientsAsync(host, form, "one@example.com");

                await Database.ExecuteAsync(host, "UPDATE aronia.environment SET environment_id = $1, name = 'prod', kind = 'production'", Guid.CreateVersion7());
                host = await host.RestartAsync();
                using var restoredRoot = FormsSubmissions.Root(host);
                await SubmitAsync(host, restoredRoot, token, form, ContactAnswers());
                var spamId = await SubmitAsync(host, restoredRoot, token, form, ContactAnswers(), hidden: "bot");
                Assert.Equal(0, await EventCountAsync(host, "form.submitted"));
                Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.job_runs WHERE job = 'forms.email'"));
                Assert.Empty(sender.Sent);

                // Back in this environment: still nothing is sent for what came in while restored.
                await Database.ExecuteAsync(host, "UPDATE aronia.environment SET environment_id = $1, name = 'development', kind = 'development'", Guid.CreateVersion7());
                host = await host.RestartAsync();
                Assert.Equal(0, await RunJobsAsync(host));
                Assert.Equal(0, await EventCountAsync(host, "form.submitted"));
                Assert.Empty(sender.Sent);
                (await host.Authoring.PostJson($"forms/{form}/submissions/spam", new JsonObject
                {
                    ["form"] = form, ["submissions"] = new JsonArray(spamId.ToString()), ["spam"] = false,
                })).Expect(System.Net.HttpStatusCode.OK);
                Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.job_runs WHERE job = 'forms.email'"));
                Assert.Equal(0, await EventCountAsync(host, "form.submitted"));
                Assert.Empty(sender.Sent);
            }
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_handler_with_a_job_and_a_webhook_token_read_answers_and_without_permission_both_are_refused()
    {
        var grants = new Dictionary<string, string?>
        {
            ["Aronia:Access:Roles:formsReader:0"] = "content.read",
            ["Aronia:Access:Roles:formsReader:1"] = "forms.readSubmissions",
            ["Aronia:Access:Roles:contentOnly:0"] = "content.read",
            ["Aronia:Access:Grants:reader@example.com:Roles:0"] = "formsReader",
            ["Aronia:Access:Grants:content@example.com:Roles:0"] = "contentOnly",
            ["Aronia:Access:Grants:reader:User"] = "system:test.readFormAnswers",
            ["Aronia:Access:Grants:reader:Roles:0"] = "formsReader",
        };
        var probe = new FormAnswerProbe();
        var sender = new ScriptedEmailSender();
        await using (var host = await FormsSubmissions.StartAsync(grants, configure: cms =>
        {
            cms.Services.AddSingleton(probe);
            cms.Services.AddSingleton<IEmailSender>(sender);
            cms.AddEventHandler<FormSubmittedHandler>();
            cms.AddJob<ReadFormAnswersJob, ReadFormAnswersInput>();
        }))
        {
            using var root = FormsSubmissions.Root(host);
            var token = await FormsSubmissions.TokenAsync(host);
            var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
            var id = await SubmitAsync(host, root, token, form, ContactAnswers("Ada", "ada@example.com", "The message"));
            Assert.True(await host.RunEventHandlersAsync(cancellationToken: Ct) > 0);
            await RunJobsAsync(host);
            Assert.Contains("Name=Ada|Email=ada@example.com|Message=The message", probe.Answers);

            using var reader = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync("reader@example.com", "Reader", ["content:read", "forms:read"], Ct));
            var read = (await reader.GetJson($"forms/{form}/submissions/{id}")).Expect(System.Net.HttpStatusCode.OK).Json;
            Assert.Equal("Ada", (string?)read["answers"]![0]!["values"]![0]);
            using var contentOnly = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync("content@example.com", "Content", ["content:read", "forms:read"], Ct));
            (await contentOnly.GetJson($"forms/{form}/submissions/{id}"))
                .Problem(System.Net.HttpStatusCode.Forbidden, "refused", "missingPermission");
        }

        // Without the grant, the handler's job is refused too.
        var refusedProbe = new FormAnswerProbe();
        await using (var host = await FormsSubmissions.StartAsync(configure: cms =>
        {
            cms.Services.AddSingleton(refusedProbe);
            cms.AddEventHandler<FormSubmittedHandler>();
            cms.AddJob<ReadFormAnswersJob, ReadFormAnswersInput>();
        }))
        {
            using var root = FormsSubmissions.Root(host);
            var token = await FormsSubmissions.TokenAsync(host);
            var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
            await SubmitAsync(host, root, token, form, ContactAnswers());
            await host.RunEventHandlersAsync(cancellationToken: Ct);
            await RunJobsAsync(host);
            var error = Assert.Single(refusedProbe.Errors);
            Assert.Equal(ProblemCode.Refused, error.Problem.Code);
            Assert.Equal("missingPermission", error.Problem.Reason);
            Assert.Empty(refusedProbe.Answers);
        }
    }

    [Fact]
    public async Task A_non_public_form_still_sends_its_email()
    {
        var sender = new ScriptedEmailSender();
        await using var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton<IEmailSender>(sender));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        await SetRecipientsAsync(host, form, "one@example.com");
        (await host.Authoring.PostJson($"entries/{form}/visibility", new JsonObject { ["visibility"] = new JsonArray("signedIn") }))
            .Expect(System.Net.HttpStatusCode.OK);
        await SubmitAsync(host, root, token, form, ContactAnswers(),
            configure: request => request.Headers.TryAddWithoutValidation("Aronia-Visitor-Groups", "signedIn"));
        Assert.Equal(1, await RunJobsAsync(host));
        var message = Assert.Single(sender.Sent);
        Assert.Equal("one@example.com", message.To);
        Assert.Contains("Name\n  Ada", message.Text, StringComparison.Ordinal);
        Assert.Equal("ada@example.com", message.ReplyTo);
    }
    [Fact]
    public async Task A_slow_sender_stops_after_a_few_timeouts_and_records_sendTimedOut_after_the_last_attempt()
    {
        var sender = new ScriptedEmailSender();
        await using var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton<IEmailSender>(sender));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        await SetRecipientsAsync(host, form, "one@example.com", "two@example.com", "three@example.com", "four@example.com", "five@example.com");
        var id = await SubmitAsync(host, root, token, form, ContactAnswers());
        sender.OnSend = async (_, cancellationToken) =>
        {
            host.Clock.Advance(TimeSpan.FromSeconds(31));
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        };

        // One attempt tries only a few recipients after timeouts in a row, then stops well before the job's own timeout.
        Assert.Equal(1, await RunJobsAsync(host));
        Assert.Equal(3, sender.Calls);
        Assert.Empty(sender.Sent);

        // The last of the eight attempts records sendTimedOut with everyone who missed it.
        for (var attempt = 2; attempt <= FormSubmissionEmailJob.Definition.MaxAttempts; attempt++)
        {
            Assert.Equal(1, await RunAttemptAsync(host, attempt));
        }
        var item = await SubmissionItemAsync(host, form, id);
        Assert.Equal("sendTimedOut", (string?)item["emailFailure"]!["reason"]);
        Assert.Equal(5L, (long?)item["emailFailure"]!["recipients"]);
        Assert.Equal(3 * FormSubmissionEmailJob.Definition.MaxAttempts, sender.Calls);
    }

    [Fact]
    public async Task A_run_started_again_after_a_recorded_failure_sends_the_rest_and_clears_the_failure()
    {
        const string Fail = "fail@example.com";
        var shouldFail = true;
        var sender = new ScriptedEmailSender
        {
            OnSend = (message, _) => shouldFail && message.To == Fail
                ? throw new IOException($"Cannot send to {message.To}")
                : ValueTask.CompletedTask,
        };
        await using var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton<IEmailSender>(sender));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        await SetRecipientsAsync(host, form, "ok@example.com", Fail);
        var id = await SubmitAsync(host, root, token, form, ContactAnswers());

        for (var attempt = 1; attempt <= FormSubmissionEmailJob.Definition.MaxAttempts; attempt++)
        {
            Assert.Equal(1, await RunAttemptAsync(host, attempt));
        }
        var failed = await SubmissionItemAsync(host, form, id);
        Assert.Equal("sendFailed", (string?)failed["emailFailure"]!["reason"]);
        Assert.Equal(1L, (long?)failed["emailFailure"]!["recipients"]);
        Assert.Equal(["ok@example.com"], sender.Sent.Select(m => m.To));

        // A person runs the job again: only the missing recipient gets it, and the failure is cleared.
        shouldFail = false;
        await host.Services.GetRequiredService<IJobQueue>().QueueAsync<FormSubmissionEmailJob, FormSubmissionEmailInput>(
            new FormSubmissionEmailInput(id), ct: Ct);
        Assert.Equal(1, await RunJobsAsync(host));
        Assert.Equal(["ok@example.com", Fail], sender.Sent.Select(m => m.To));
        var cleared = await SubmissionItemAsync(host, form, id);
        Assert.Null(cleared["emailFailure"]);
        Assert.Equal("", await SentHashesAsync(host, id));
        Assert.Equal(1, await EmailDoneAsync(host, id));
    }

    [Fact]
    public async Task Email_answers_are_indented_under_their_labels_with_control_characters_stripped()
    {
        var sender = new ScriptedEmailSender();
        await using var host = await FormsSubmissions.StartAsync(
            new Dictionary<string, string?> { ["Aronia:Admin:Origin"] = "https://cms.example.com" },
            configure: cms => cms.Services.AddSingleton<IEmailSender>(sender));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var inputs = new JsonArray(
            FormsSubmissions.ShortText("Name", required: true, name: "name"),
            FormsSubmissions.LongText("Message", required: true, name: "message"),
            FormsSubmissions.Email("Email", required: false, name: "email"));
        var form = await FormsSubmissions.CreateFormAsync(host, inputs);
        await SetRecipientsAsync(host, form, "one@example.com");
        var id = Guid.CreateVersion7();
        var at = new DateTimeOffset(2027, 3, 1, 10, 30, 0, TimeSpan.Zero);
        var formId = Guid.Parse(form);
        var answers = new List<Aronia.Storage.FormSubmissionAnswer>
        {
            new("name", "Name", "name", ["Ada"], [], null),
            new("message", "Message", "message", ["First\r\nSecond\rThird\nFourth\fFifth\u0085Sixth\u2028Seventh\u2029Eighth\u0007Ninth\tTab"], [], null),
            new("email", "Empty", "email", ["   "], [], null),
        };
        var storage = host.Services.GetRequiredService<Aronia.Storage.IStorage>();
        await using (var session = await storage.BeginAsync(Ct))
        {
            await session.Forms.StoreOnceAsync(new Aronia.Storage.FormSubmissionRow(id, "main", "en", formId, "Contact us", answers,
                at, at.AddDays(30), at.AddDays(30), false, null, null, "Thank you.", null), Ct);
            Assert.True(await session.Forms.TryClaimPassOnAsync(id, Ct));
            await session.CommitAsync(Ct);
        }
        await host.Services.GetRequiredService<IJobQueue>().QueueAsync<FormSubmissionEmailJob, FormSubmissionEmailInput>(
            new FormSubmissionEmailInput(id), ct: Ct);
        Assert.Equal(1, await RunJobsAsync(host));
        var message = Assert.Single(sender.Sent);
        Assert.Equal(
            "Someone has sent the form \"Contact us\".\nSent: 2027-03-01 10:30 UTC\n\n"
            + "Name\n  Ada\n\n"
            + "Message\n  First\n  Second\n  Third\n  Fourth\n  Fifth\n  Sixth\n  Seventh\n  EighthNinth\tTab\n\n"
            + $"Open it in the admin: https://cms.example.com/admin/forms/{form}",
            message.Text);
        Assert.DoesNotContain("Empty", message.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_language_limited_reader_gets_the_email_failure_reason_without_the_count()
    {
        var sender = new ScriptedEmailSender
        {
            OnSend = (_, _) => throw new IOException("The mail server is away."),
        };
        await using var host = await FormsSubmissions.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Access:Roles:formsReader:0"] = "content.read",
            ["Aronia:Access:Roles:formsReader:1"] = "forms.readSubmissions",
            ["Aronia:Access:Grants:limited@example.com:Roles:0"] = "formsReader",
            ["Aronia:Access:Grants:limited@example.com:Site"] = "main",
            ["Aronia:Access:Grants:limited@example.com:Locales:0"] = "en",
        }, configure: cms => cms.Services.AddSingleton<IEmailSender>(sender));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        await SetRecipientsAsync(host, form, "one@example.com");
        var id = await SubmitAsync(host, root, token, form, ContactAnswers());
        for (var attempt = 1; attempt <= FormSubmissionEmailJob.Definition.MaxAttempts; attempt++)
        {
            Assert.Equal(1, await RunAttemptAsync(host, attempt));
        }

        var whole = await SubmissionItemAsync(host, form, id);
        Assert.Equal("sendFailed", (string?)whole["emailFailure"]!["reason"]);
        Assert.Equal(1L, (long?)whole["emailFailure"]!["recipients"]);

        using var limited = host.CreateAuthoringClient(
            await host.Services.IssueUserTokenAsync("limited@example.com", "Limited", ["content:read", "forms:read"], Ct));
        var listed = (await limited.GetJson($"forms/{form}/submissions")).Expect(System.Net.HttpStatusCode.OK).Json;
        var item = Assert.Single(listed["items"]!.AsArray().OfType<JsonObject>());
        Assert.Equal("sendFailed", (string?)item["emailFailure"]!["reason"]);
        Assert.Null(item["emailFailure"]!["recipients"]);
        var read = (await limited.GetJson($"forms/{form}/submissions/{id}")).Expect(System.Net.HttpStatusCode.OK).Json;
        Assert.Equal("sendFailed", (string?)read["emailFailure"]!["reason"]);
        Assert.Null(read["emailFailure"]!["recipients"]);
    }

    [Fact]
    public async Task Hashes_are_keyed_by_submission_cleared_when_all_got_it_and_removed_when_deleted_pruned_or_replaced()
    {
        var sender = new ScriptedEmailSender();
        await using var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton<IEmailSender>(sender));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs(), retentionDays: 1);
        await SetRecipientsAsync(host, form, "one@example.com");
        var first = await SubmitAsync(host, root, token, form, ContactAnswers());
        Assert.Equal(1, await RunJobsAsync(host));
        Assert.Equal("", await SentHashesAsync(host, first));
        Assert.Equal(1, await EmailDoneAsync(host, first));

        var storage = host.Services.GetRequiredService<Aronia.Storage.IStorage>();
        await using (var session = await storage.BeginAsync(Ct))
        {
            await session.Forms.DeleteAsync("main", Guid.Parse(form), [first], host.Clock.GetUtcNow(), Ct);
            await session.CommitAsync(Ct);
        }
        Assert.Equal(0, await DeliveryRowsAsync(host, first));

        var second = await SubmitAsync(host, root, token, form, ContactAnswers());
        Assert.Equal(1, await RunJobsAsync(host));
        host.Clock.Advance(TimeSpan.FromDays(2));
        await using (var session = await storage.BeginAsync(Ct))
        {
            Assert.True(await session.Forms.PruneAsync(host.Clock.GetUtcNow(), 100, Ct) >= 1);
            await session.CommitAsync(Ct);
        }
        Assert.Equal(0, await DeliveryRowsAsync(host, second));

        // A partial failure keeps the delivered hash, keyed by its submission's id.
        sender.OnSend = (message, _) => message.To == "fail@example.com"
            ? throw new IOException("No")
            : ValueTask.CompletedTask;
        var partialForm = await FormsSubmissions.CreateFormAsync(host, ContactInputs(), retentionDays: 1);
        await SetRecipientsAsync(host, partialForm, "one@example.com", "fail@example.com");
        var a = await SubmitAsync(host, root, token, partialForm, ContactAnswers());
        Assert.Equal(1, await RunJobsAsync(host));
        var b = await SubmitAsync(host, root, token, partialForm, ContactAnswers());
        Assert.Equal(1, await RunJobsAsync(host));
        var hashA = await SentHashesAsync(host, a);
        var hashB = await SentHashesAsync(host, b);
        Assert.NotNull(hashA);
        Assert.NotNull(hashB);
        Assert.NotEmpty(hashA);
        Assert.NotEmpty(hashB);
        Assert.NotEqual(hashA, hashB);

        // A new submission with the same id after expiry replaces the row and removes the old hashes.
        host.Clock.Advance(TimeSpan.FromDays(2));
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(a, partialForm, ContactAnswers(), hidden: "bot")));
        Assert.Equal("", await SentHashesAsync(host, a));
    }

    [Fact]
    public async Task An_input_removed_after_the_answer_is_still_emailed_with_its_label_and_reply_to()
    {
        var sender = new ScriptedEmailSender();
        await using var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton<IEmailSender>(sender));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        await SetRecipientsAsync(host, form, "one@example.com");
        await SubmitAsync(host, root, token, form, ContactAnswers());
        (await host.Authoring.PatchJson($"entries/{form}", new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared",
            ["set"] = new JsonObject
            {
                ["inputs"] = new JsonArray(
                    FormsSubmissions.ShortText("Name", required: true, name: "name"),
                    FormsSubmissions.LongText("Message", required: true, name: "message")),
            },
        })).Expect(System.Net.HttpStatusCode.OK);
        await FormsSubmissions.PublishFormAsync(host, form);
        Assert.Equal(1, await RunJobsAsync(host));
        var message = Assert.Single(sender.Sent);
        Assert.Equal("ada@example.com", message.ReplyTo);
        Assert.Contains("Email\n  ada@example.com", message.Text, StringComparison.Ordinal);
        Assert.Contains("Message\n  Hello there", message.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Two_posts_with_one_id_at_once_send_one_email_and_one_event()
    {
        var sender = new ScriptedEmailSender();
        var barrier = new MeetingSpamCheck(2);
        await using var host = await FormsSubmissions.StartAsync(configure: cms =>
        {
            cms.Services.AddSingleton<IEmailSender>(sender);
            cms.Services.AddSingleton<IFormSpamCheck>(barrier);
        });
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        await SetRecipientsAsync(host, form, "one@example.com");
        var id = Guid.CreateVersion7();
        var body = FormsSubmissions.Submission(id, form, ContactAnswers());
        var first = FormsSubmissions.SubmitAsync(root, token, body);
        var second = FormsSubmissions.SubmitAsync(root, token, body.DeepClone().AsObject());
        FormsSubmissions.ExpectSent(await first);
        FormsSubmissions.ExpectSent(await second);
        Assert.Equal(1, await RunJobsAsync(host));
        Assert.Single(sender.Sent);
        Assert.Equal(1, await EventCountAsync(host, "form.submitted"));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.job_runs WHERE job = 'forms.email'"));
    }

    private sealed class MeetingSpamCheck(int count) : IFormSpamCheck
    {
        private readonly TaskCompletionSource _met = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;

        public async ValueTask<bool> IsSpamAsync(FormSpamCheckContext context, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _arrived) >= count)
            {
                _met.TrySetResult();
            }
            await _met.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }
    }

    private static Task<string?> SentHashesAsync(AroniaTestHost host, Guid id) =>
        Database.ScalarTextAsync(host, "SELECT sent_hashes FROM aronia.forms_submission_emails WHERE submission_id = $1", id);

    private static Task<long> EmailDoneAsync(AroniaTestHost host, Guid id) =>
        Database.ScalarAsync(host, "SELECT CASE WHEN done THEN 1 ELSE 0 END FROM aronia.forms_submission_emails WHERE submission_id = $1", id);

    private static Task<long> DeliveryRowsAsync(AroniaTestHost host, Guid id) =>
        Database.ScalarAsync(host, "SELECT count(*) FROM aronia.forms_submission_emails WHERE submission_id = $1", id);

    [Fact]
    public async Task The_jobs_own_attempt_deadline_stops_the_loop_and_records_sendTimedOut()
    {
        var sender = new ScriptedEmailSender();
        await using var host = await FormsSubmissions.StartAsync(
            configure: cms => cms.Services.AddSingleton<IEmailSender>(sender),
            forms: options => options.EmailAttemptLimit = TimeSpan.FromSeconds(1));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        await SetRecipientsAsync(host, form, "one@example.com", "two@example.com", "three@example.com", "four@example.com",
            "five@example.com", "six@example.com", "seven@example.com", "eight@example.com", "nine@example.com", "ten@example.com");
        var id = await SubmitAsync(host, root, token, form, ContactAnswers());
        sender.OnSend = (_, _) =>
        {
            host.Clock.Advance(TimeSpan.FromSeconds(2));
            return ValueTask.CompletedTask;
        };

        // Each attempt sends one message before its own deadline ends the loop, well before the job's timeout.
        for (var attempt = 1; attempt <= FormSubmissionEmailJob.Definition.MaxAttempts; attempt++)
        {
            Assert.Equal(1, await RunAttemptAsync(host, attempt));
        }
        Assert.Equal(8, sender.Sent.Count);
        var item = await SubmissionItemAsync(host, form, id);
        Assert.Equal("sendTimedOut", (string?)item["emailFailure"]!["reason"]);
        Assert.Equal(2L, (long?)item["emailFailure"]!["recipients"]);
    }
    [Fact]
    public async Task A_slow_server_reaches_all_fifty_recipients_over_the_attempts()
    {
        var sender = new ScriptedEmailSender();
        await using var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton<IEmailSender>(sender));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        await SetRecipientsAsync(host, form, [.. Enumerable.Range(1, 50).Select(i => $"r{i:00}@example.com")]);
        var id = await SubmitAsync(host, root, token, form, ContactAnswers());
        sender.OnSend = (_, _) =>
        {
            host.Clock.Advance(TimeSpan.FromSeconds(20));
            return ValueTask.CompletedTask;
        };
        for (var attempt = 1; attempt <= FormSubmissionEmailJob.Definition.MaxAttempts && sender.Sent.Count < 50; attempt++)
        {
            await RunAttemptAsync(host, attempt);
        }
        Assert.Equal(50, sender.Sent.Count);
        Assert.Equal(50, sender.Sent.Select(m => m.To).Distinct(StringComparer.Ordinal).Count());
        Assert.Null((await SubmissionItemAsync(host, form, id))["emailFailure"]);
    }

    [Fact]
    public async Task Three_recipients_that_always_time_out_do_not_stop_the_other_recipients()
    {
        var sender = new ScriptedEmailSender();
        await using var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton<IEmailSender>(sender));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        await SetRecipientsAsync(host, form, [.. Enumerable.Range(1, 50).Select(i => $"r{i:00}@example.com")]);
        var dead = new[] { "r01@example.com", "r02@example.com", "r03@example.com" };
        var id = await SubmitAsync(host, root, token, form, ContactAnswers());
        sender.OnSend = async (message, cancellationToken) =>
        {
            if (dead.Contains(message.To, StringComparer.Ordinal))
            {
                host.Clock.Advance(TimeSpan.FromSeconds(31));
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
        };
        for (var attempt = 1; attempt <= FormSubmissionEmailJob.Definition.MaxAttempts; attempt++)
        {
            await RunAttemptAsync(host, attempt);
        }
        Assert.Equal(47, sender.Sent.Count);
        Assert.DoesNotContain(sender.Sent, m => dead.Contains(m.To, StringComparer.Ordinal));
        var item = await SubmissionItemAsync(host, form, id);
        Assert.Equal("sendTimedOut", (string?)item["emailFailure"]!["reason"]);
        Assert.Equal(3L, (long?)item["emailFailure"]!["recipients"]);
    }

    [Fact]
    public async Task A_server_down_for_five_minutes_gets_the_email_when_it_returns_within_eight_attempts()
    {
        var sender = new ScriptedEmailSender();
        await using var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton<IEmailSender>(sender));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        await SetRecipientsAsync(host, form, "one@example.com", "two@example.com");
        var id = await SubmitAsync(host, root, token, form, ContactAnswers());
        var back = host.Clock.GetUtcNow().AddMinutes(5);
        sender.OnSend = (_, _) => host.Clock.GetUtcNow() < back
            ? throw new IOException("down")
            : ValueTask.CompletedTask;
        for (var attempt = 1; attempt <= FormSubmissionEmailJob.Definition.MaxAttempts; attempt++)
        {
            await RunAttemptAsync(host, attempt);
            if (sender.Sent.Count == 2)
            {
                break;
            }
        }
        Assert.Equal(2, sender.Sent.Count);
        Assert.Null((await SubmissionItemAsync(host, form, id))["emailFailure"]);
    }

    [Fact]
    public async Task A_run_taken_over_after_everybody_got_the_email_sends_nothing_again()
    {
        var sender = new ScriptedEmailSender();
        await using var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton<IEmailSender>(sender));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        await SetRecipientsAsync(host, form, "one@example.com", "two@example.com", "three@example.com", "four@example.com", "five@example.com");
        var id = await SubmitAsync(host, root, token, form, ContactAnswers());
        Assert.Equal(1, await RunJobsAsync(host));
        Assert.Equal(5, sender.Sent.Count);
        // The host died after FinishEmail committed and before the run's outcome was written.
        await Database.ExecuteAsync(host,
            "UPDATE aronia.job_runs SET state = 'running', finished_at = NULL, lease_until = $1 WHERE job = 'forms.email'",
            host.Clock.GetUtcNow().AddSeconds(30));
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(1, await RunJobsAsync(host));
        Assert.Equal(5, sender.Sent.Count);
        var result = await Database.ScalarTextAsync(host,
            "SELECT result::text FROM aronia.job_runs WHERE job = 'forms.email' ORDER BY created_at DESC LIMIT 1");
        Assert.Equal("done", (string?)JsonNode.Parse(result!)!["skipped"]);
    }

    [Fact]
    public async Task A_senders_timeout_or_its_own_cancellation_counts_as_timed_out()
    {
        var logs = new SubmissionLogs();
        var sender = new ScriptedEmailSender
        {
            OnSend = (message, _) => message.To == "timeout@example.com"
                ? throw new TimeoutException("SMTP timed out for " + message.To)
                : throw new OperationCanceledException("Cancelled by the sender"),
        };
        await using var host = await FormsSubmissions.StartAsync(
            configure: cms => cms.Services.AddSingleton<IEmailSender>(sender), logs: logs);
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        await SetRecipientsAsync(host, form, "timeout@example.com", "cancel@example.com");
        var id = await SubmitAsync(host, root, token, form, ContactAnswers());
        for (var attempt = 1; attempt <= FormSubmissionEmailJob.Definition.MaxAttempts; attempt++)
        {
            Assert.Equal(1, await RunAttemptAsync(host, attempt));
        }
        var item = await SubmissionItemAsync(host, form, id);
        Assert.Equal("sendTimedOut", (string?)item["emailFailure"]!["reason"]);
        Assert.Equal(2L, (long?)item["emailFailure"]!["recipients"]);
        Assert.Contains(logs.Lines, line => line.Contains("TimeoutException", StringComparison.Ordinal));
        Assert.Contains(logs.Lines, line => line.Contains("OperationCanceledException", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Lines, line => line.Contains("SMTP timed out", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Lines, line => line.Contains("Cancelled by the sender", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_smtp_senders_own_timeout_is_recorded_as_sendTimedOut()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var sender = new SmtpEmailSender(new EmailOptions
            {
                From = "a@example.com",
                Smtp = new SmtpOptions { Host = "127.0.0.1", Port = port, Security = "none", Timeout = TimeSpan.FromMilliseconds(300) },
            });
            await using var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton<IEmailSender>(sender));
            using var root = FormsSubmissions.Root(host);
            var token = await FormsSubmissions.TokenAsync(host);
            var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
            await SetRecipientsAsync(host, form, "one@example.com");
            var id = await SubmitAsync(host, root, token, form, ContactAnswers());
            for (var attempt = 1; attempt <= FormSubmissionEmailJob.Definition.MaxAttempts; attempt++)
            {
                Assert.Equal(1, await RunAttemptAsync(host, attempt));
            }
            var item = await SubmissionItemAsync(host, form, id);
            Assert.Equal("sendTimedOut", (string?)item["emailFailure"]!["reason"]);
            Assert.Equal(1L, (long?)item["emailFailure"]!["recipients"]);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task Not_spam_beside_the_prune_keeps_the_submission()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected,
            "SQLite has one writer, so prune cannot run between its read and delete; Postgres checks the time again on the outer delete.");
        var sender = new ScriptedEmailSender();
        await using var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton<IEmailSender>(sender));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        await SetRecipientsAsync(host, form, "one@example.com");
        var id = await SubmitAsync(host, root, token, form, ContactAnswers(), hidden: "bot");
        var due = host.Clock.GetUtcNow().AddDays(7);
        var storage = host.Services.GetRequiredService<Aronia.Storage.IStorage>();
        Task<int> pruning;
        await using (var a = await storage.BeginAsync(Ct))
        {
            var changes = await a.Forms.MarkSpamAsync("main", Guid.Parse(form), [id], false, due.AddSeconds(-1), Ct);
            Assert.Single(changes.LeftSpam);
            Assert.True(await a.Forms.TryClaimPassOnAsync(id, Ct));
            pruning = Task.Run(async () =>
            {
                await using var b = await storage.BeginAsync(Ct);
                var n = await b.Forms.PruneAsync(due, 100, Ct);
                await b.CommitAsync(Ct);
                return n;
            }, Ct);
            await Task.Delay(1500, Ct);
            Assert.False(pruning.IsCompleted);
            await a.CommitAsync(Ct);
        }
        Assert.Equal(0, await pruning);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.forms_submissions WHERE id = $1", id));
    }

    [Fact]
    public async Task Nothing_is_written_for_a_submission_deleted_at_the_same_moment()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected,
            "SQLite has one writer, so a delete and a later write cannot interleave.");
        var sender = new ScriptedEmailSender();
        await using var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton<IEmailSender>(sender));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        var storage = host.Services.GetRequiredService<Aronia.Storage.IStorage>();
        foreach (var kind in new[] { "sent", "failure", "reply" })
        {
            var id = Guid.CreateVersion7();
            var at = host.Clock.GetUtcNow();
            await using (var seed = await storage.BeginAsync(Ct))
            {
                await seed.Forms.StoreOnceAsync(new Aronia.Storage.FormSubmissionRow(id, "main", "en", Guid.Parse(form), "Contact us",
                    [new("name", "Name", "name", ["Ada"], [], null)],
                    at, at.AddDays(30), at.AddDays(30), false, null, null, "Thank you.", null), Ct);
                await seed.CommitAsync(Ct);
            }
            Task recording;
            await using (var a = await storage.BeginAsync(Ct))
            {
                await a.Forms.DeleteAsync("main", Guid.Parse(form), [id], at, Ct);
                recording = Task.Run(async () =>
                {
                    await using var b = await storage.BeginAsync(Ct);
                    switch (kind)
                    {
                        case "sent":
                            await b.Forms.RecordEmailSentAsync(id, "abc", Ct);
                            break;
                        case "failure":
                            await b.Forms.RecordEmailFailureAsync(id, "sendFailed", 1, Ct);
                            break;
                        default:
                            await b.Forms.SetReplyToKeyAsync(id, "email", Ct);
                            break;
                    }
                    await b.CommitAsync(Ct);
                }, Ct);
                await Task.Delay(1500, Ct);
                Assert.False(recording.IsCompleted);
                await a.CommitAsync(Ct);
            }
            await recording;
            Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.forms_submission_emails WHERE submission_id = $1", id));
        }
    }

    private static async Task<Aronia.Storage.FormSubmissionRow?> StoredAsync(AroniaTestHost host, Guid id)
    {
        var storage = host.Services.GetRequiredService<Aronia.Storage.IStorage>();
        await using var session = await storage.BeginReadAsync(Ct);
        return await session.Forms.GetAsync(id, host.Clock.GetUtcNow(), Ct);
    }

    private static Task<long> StoredCountAsync(AroniaTestHost host) =>
        Database.ScalarAsync(host, "SELECT count(*) FROM aronia.forms_submissions");

    private static async Task<string> AllTextAsync(AroniaTestHost host, string sql)
    {
        await using var db = await TestDb.OpenAsync(host);
        await using var command = db.Command(sql);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var text = new StringBuilder();
        while (await reader.ReadAsync(Ct))
        {
            for (var i = 0; i < reader.FieldCount; i++)
            {
                if (reader.IsDBNull(i))
                {
                    continue;
                }
                var value = reader.GetValue(i);
                var shown = value switch
                {
                    byte[] bytes => Encoding.UTF8.GetString(bytes),
                    System.Text.Json.JsonDocument json => json.RootElement.GetRawText(),
                    _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture),
                };
                text.Append(shown).Append('\n');
            }
        }
        return text.ToString();
    }
}

/// <summary>A sender the tests script: what it sends is kept only when the script doesn't throw.</summary>
internal sealed class ScriptedEmailSender : IEmailSender
{
    private readonly ConcurrentQueue<EmailMessage> _sent = new();

    public Func<EmailMessage, CancellationToken, ValueTask>? OnSend { get; set; }

    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    public IReadOnlyList<EmailMessage> Sent => [.. _sent];

    public async ValueTask SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        if (OnSend is { } onSend)
        {
            await onSend(message, cancellationToken).ConfigureAwait(false);
        }
        _sent.Enqueue(message);
    }
}

public sealed record ReadFormAnswersInput(Guid Submission, Guid Form);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(ReadFormAnswersInput))]
public sealed partial class FormAnswersTestJson : JsonSerializerContext;

public sealed class FormAnswerProbe
{
    public ConcurrentQueue<string> Answers { get; } = new();

    public ConcurrentQueue<ProblemException> Errors { get; } = new();
}

/// <summary>Reacts to <c>form.submitted</c> and queues a job that reads the answers as the site's own code.</summary>
public sealed class FormSubmittedHandler : IEventHandler
{
    public static EventHandlerDefinition Definition => new("test.formAnswers", ["form.submitted"]) { MaxAttempts = 1 };

    public Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken)
    {
        var payload = e.Payload<FormSubmittedPayload>(FormsJsonContext.Default.FormSubmittedPayload);
        return context.Jobs.QueueAsync<ReadFormAnswersJob, ReadFormAnswersInput>(new(payload.Submission, payload.Form), ct: cancellationToken);
    }
}

public sealed class ReadFormAnswersJob(FormAnswerProbe probe) : IJob<ReadFormAnswersInput>
{
    public static JobDefinition Definition => new("test.readFormAnswers", null) { MaxAttempts = 1 };

    public static JsonTypeInfo<ReadFormAnswersInput> InputType => FormAnswersTestJson.Default.ReadFormAnswersInput;

    public async Task<JsonNode?> RunAsync(JobContext context, ReadFormAnswersInput? input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        try
        {
            var view = await context.ExecuteAsync(new GetFormSubmission { Form = input.Form, Submission = input.Submission }, cancellationToken);
            probe.Answers.Enqueue(string.Join("|", view.Answers.Select(a => $"{a.Label}={string.Join(",", a.Values)}")));
        }
        catch (ProblemException ex)
        {
            probe.Errors.Enqueue(ex);
            throw;
        }
        return new JsonObject { ["read"] = true };
    }
}
