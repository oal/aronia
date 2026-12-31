using System.Collections.Concurrent;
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
        string locale = "en", string? hidden = null)
    {
        var id = Guid.CreateVersion7();
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(id, form, answers, locale: locale, hidden: hidden)));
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
                "A new submission was sent for the form \"Contact us\".\n\nAnswers:\nName: Ada\nEmail: ada@example.com\nMessage: Hello there\n\n"
                + $"Open the form's inbox in the admin: https://cms.example.com/admin/forms/{form}",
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
            "En ny innsending ble sendt for skjemaet «Kontakt oss».\n\nSvar:\nNavn: Ada\nE-post: ada@example.com\nMelding: Hei der\n\n"
            + $"Åpne innboksen for skjemaet i administrasjonen: https://cms.example.com/admin/forms/{form}",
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
            $"A new submission was sent for the form \"Contact us\".\n\nOpen the form's inbox in the admin: https://cms.example.com/admin/forms/{english}",
            en.Text);
        Assert.DoesNotContain("Ada", en.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("ada@example.com", en.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Hello there", en.Text, StringComparison.Ordinal);

        var nb = sender.Sent.Single(m => m.To == "nb@example.com");
        Assert.Null(nb.ReplyTo);
        Assert.Equal(
            $"En ny innsending ble sendt for skjemaet «Kontakt oss».\n\nÅpne innboksen for skjemaet i administrasjonen: https://cms.example.com/admin/forms/{norwegian}",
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
            "A new submission was sent for the form \"Contact us\".\n\nAnswers:\nName: Ada\nEmail: ada@example.com\nMessage: Hello there",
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

        // The two retries try only fail, and the third failure records it for good.
        host.Clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(1, await RunJobsAsync(host));
        Assert.Equal(2, sender.Sent.Count);
        host.Clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(1, await RunJobsAsync(host));
        Assert.Equal(2, sender.Sent.Count);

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
    public async Task A_form_gone_or_without_recipients_when_the_job_runs_sends_nothing_and_live_recipients_are_read_then()
    {
        var sender = new ScriptedEmailSender();
        await using var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton<IEmailSender>(sender));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);

        // A form with no recipients: the event is still written, and the email job has nothing to do.
        var noRecipients = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        await SubmitAsync(host, root, token, noRecipients, ContactAnswers());
        Assert.Equal(1, await EventCountAsync(host, "form.submitted"));

        // A form deleted before the job runs: no email.
        var deleted = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        await SetRecipientsAsync(host, deleted, "gone@example.com");
        await SubmitAsync(host, root, token, deleted, ContactAnswers());
        (await host.Authoring.PostJson($"entries/{deleted}/delete")).Expect(System.Net.HttpStatusCode.OK);

        // Recipients added after the submission are read from the live form when the job runs.
        var live = await FormsSubmissions.CreateFormAsync(host, ContactInputs());
        var liveId = await SubmitAsync(host, root, token, live, ContactAnswers());
        await SetRecipientsAsync(host, live, "added@example.com");

        Assert.Equal(3, await RunJobsAsync(host));
        var message = Assert.Single(sender.Sent);
        Assert.Equal("added@example.com", message.To);
        Assert.Equal(3, await EventCountAsync(host, "form.submitted"));
        var liveItem = await SubmissionItemAsync(host, live, liveId);
        Assert.Null(liveItem["emailFailure"]);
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

            var list = (await host.Authoring.GetJson("forms")).Expect(System.Net.HttpStatusCode.OK).Json;
            Assert.False((bool)list["emailSender"]!);
            var item = list["items"]!.AsArray().OfType<JsonObject>().Single(i => (string?)i["id"] == form);
            Assert.True((bool)item["hasRecipients"]!);
            var submissions = (await host.Authoring.GetJson($"forms/{form}/submissions")).Expect(System.Net.HttpStatusCode.OK).Json;
            Assert.False((bool)submissions["emailSender"]!);
            Assert.True((bool)submissions["hasRecipients"]!);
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

        Assert.Equal(1, await RunJobsAsync(host));
        host.Clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(1, await RunJobsAsync(host));
        host.Clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(1, await RunJobsAsync(host));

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
            Assert.Equal(["first@example.com", "second@example.com", "third@example.com"], sender.Sent.Select(m => m.To));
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

    public IReadOnlyList<EmailMessage> Sent => [.. _sent];

    public async ValueTask SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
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
