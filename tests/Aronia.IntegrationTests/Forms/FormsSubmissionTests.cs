using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Aronia.AspNetCore;
using Aronia.Content;
using Aronia.Forms;
using Aronia.FormsModel;
using Aronia.Hosting;
using Aronia.Operations;
using Aronia.Operations.Tokens;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests.Forms;

/// <summary>
/// The forms package's submissions (issue 829, pull request 3): the store on both storages, the submit endpoint, its
/// visibility and answer checks, idempotency, preview, spam checks, retention, expiry reads, the prune job and privacy.
/// </summary>
public sealed class FormsSubmissionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<FormSubmissionRow?> StoredAsync(AroniaTestHost host, Guid id)
    {
        var storage = host.Services.GetRequiredService<IStorage>();
        await using var session = await storage.BeginReadAsync(Ct);
        return await session.Forms.GetAsync(id, host.Clock.GetUtcNow(), Ct);
    }

    private static Task<long> SubmissionCountAsync(AroniaTestHost host) =>
        Database.ScalarAsync(host, "SELECT count(*) FROM aronia.forms_submissions");

    private static async ValueTask<FormSubmissionCounts> CountsAsync(IStorageSession session, string site, string form, DateTimeOffset now)
    {
        var rows = await session.Forms.CountByFormAsync(null, [Guid.Parse(form)], now, Ct);
        var row = rows.FirstOrDefault(r => r.Site == site);
        return row is null ? new FormSubmissionCounts(0, 0, 0) : new FormSubmissionCounts(row.All, row.Unhandled, row.Spam);
    }

    private static async Task<JsonObject> OkAsync(Reply reply)
    {
        reply.Expect(HttpStatusCode.OK);
        Assert.Equal("sent", (string?)reply.Json["status"]);
        return reply.Json;
    }

    // -----------------------------------------------------------------------------------------------------------
    // The store: what is kept, labels, options, checkbox text
    // -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_submission_keeps_its_answers_labels_options_and_checkbox_text_and_ignores_unknown_inputs()
    {
        await using var host = await FormsSubmissions.StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var inputs = new JsonArray(
            FormsSubmissions.ShortText("Your name", required: true, name: "fullName"),
            FormsSubmissions.Choice("topic", "Topic", new JsonArray(FormsSubmissions.Option("topic-a", "General"), FormsSubmissions.Option("topic-b", "Help")),
                required: true, name: "topic"),
            FormsSubmissions.MultipleChoice("topics", "Topics", new JsonArray(FormsSubmissions.Option("topics-a", "General"), FormsSubmissions.Option("topics-b", "Help")),
                name: "topics"),
            FormsSubmissions.Checkbox("agree", "I agree to the terms", required: true, name: "agree"),
            FormsSubmissions.LongText("Message", required: false, name: "message"));
        var form = await FormsSubmissions.CreateFormAsync(host, inputs, retentionDays: 14);
        var id = Guid.CreateVersion7();
        var reply = await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(id, form, new JsonObject
        {
            ["name"] = "Ada",
            ["topic"] = "topic-a",
            ["topics"] = new JsonArray("topics-b", "topics-a"),
            ["agree"] = "on",
            ["gone"] = "dropped",
        }));
        FormsSubmissions.ExpectSent(reply);

        var stored = await StoredAsync(host, id);
        Assert.NotNull(stored);
        Assert.Equal(("main", "en", Guid.Parse(form), "Contact us"), (stored!.Site, stored.Locale, stored.FormId, stored.FormTitle));
        Assert.Equal(("Thank you for your message.", (string?)null), (stored.SuccessMessage, stored.SuccessPage));
        Assert.Equal((false, (string?)null, (DateTimeOffset?)null), (stored.Spam, stored.HandledBy, stored.HandledAt));
        Assert.False(stored.Handled);
        Assert.Equal(TimeSpan.FromDays(14), stored.DeleteAt - stored.ReceivedAt);
        Assert.Equal(host.Clock.GetUtcNow(), stored.ReceivedAt);
        // The optional message was empty, and the unknown input was dropped.
        Assert.Equal(["name", "topic", "topics", "agree"], stored.Answers.Select(a => a.Key));

        var name = stored.Answers[0];
        Assert.Equal(("Your name", "fullName", "Ada"), (name.Label, name.Name, Assert.Single(name.Values)));
        Assert.Empty(name.Options);
        var topic = stored.Answers[1];
        Assert.Equal(("Topic", "topic-a"), (topic.Label, Assert.Single(topic.Values)));
        var option = Assert.Single(topic.Options);
        Assert.Equal(("topic-a", "General"), (option.Key, option.Label));
        var topics = stored.Answers[2];
        Assert.Equal(["topics-b", "topics-a"], topics.Values);
        Assert.Equal(["Help", "General"], topics.Options.Select(o => o.Label));
        var agree = stored.Answers[3];
        Assert.Equal(("I agree to the terms", "I agree to the terms"), (agree.Label, agree.AgreedText));
        Assert.Equal(["on"], agree.Values);
    }

    [Fact]
    public async Task The_summary_keeps_the_first_three_non_empty_answers_by_form_order_without_checkboxes()
    {
        await using var host = await FormsSubmissions.StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var inputs = new JsonArray(
            FormsSubmissions.ShortText("Your name", required: true, name: "fullName"),
            FormsSubmissions.Checkbox("agree", "I agree", required: true, name: "agree"),
            FormsSubmissions.LongText("Message", required: true, name: "message"),
            FormsSubmissions.Choice("topic", "Topic", new JsonArray(FormsSubmissions.Option("topic-a", "General"), FormsSubmissions.Option("topic-b", "Help")),
                required: true, name: "topic"),
            FormsSubmissions.MultipleChoice("topics", "Topics", new JsonArray(FormsSubmissions.Option("topics-a", "News"), FormsSubmissions.Option("topics-b", "Events")),
                name: "topics"));
        var form = await FormsSubmissions.CreateFormAsync(host, inputs);
        var id = Guid.CreateVersion7();
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(id, form, new JsonObject
        {
            ["name"] = "Ada",
            ["agree"] = "on",
            ["message"] = "First line\nSecond line",
            ["topic"] = "topic-b",
            ["topics"] = new JsonArray("topics-a", "topics-b"),
        })));
        (string, string)[] expected = [("Your name", "Ada"), ("Message", "First line"), ("Topic", "Help")];
        var stored = await StoredAsync(host, id);
        Assert.Equal(expected, stored!.Summary.Select(s => (s.Label, s.Text)));
        var listed = (await host.Authoring.GetJson($"forms/{form}/submissions")).Expect(HttpStatusCode.OK).Json;
        var item = listed["items"]!.AsArray().Single(i => (string?)i!["id"] == id.ToString())!;
        Assert.Equal(expected, item["summary"]!.AsArray().Select(s => ((string)s!["label"]!, (string)s!["text"]!)));
        var read = (await host.Authoring.GetJson($"forms/{form}/submissions/{id}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(expected, read["summary"]!.AsArray().Select(s => ((string)s!["label"]!, (string)s!["text"]!)));
        Assert.Equal(["name", "agree", "message", "topic", "topics"], read["answers"]!.AsArray().Select(a => (string?)a!["key"]));
    }

    [Fact]
    public async Task The_summary_takes_the_first_line_and_cuts_to_120_characters_without_splitting_one()
    {
        await using var host = await FormsSubmissions.StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host,
            new JsonArray(FormsSubmissions.LongText("Message", required: false, name: "message")));

        var empty = Guid.CreateVersion7();
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(empty, form, new JsonObject { ["message"] = "" })));
        Assert.Empty((await StoredAsync(host, empty))!.Summary);

        var emojis = string.Concat(Enumerable.Repeat("😀", 121));
        var wide = Guid.CreateVersion7();
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(wide, form, new JsonObject { ["message"] = emojis })));
        var cut = Assert.Single((await StoredAsync(host, wide))!.Summary);
        Assert.Equal("Message", cut.Label);
        Assert.Equal(string.Concat(Enumerable.Repeat("😀", 120)), cut.Text);
        Assert.False(char.IsHighSurrogate(cut.Text[^1]));

        var longLine = new string('a', 119) + "b\nsecond line";
        var multiline = Guid.CreateVersion7();
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(multiline, form, new JsonObject { ["message"] = longLine })));
        Assert.Equal(new string('a', 119) + "b", Assert.Single((await StoredAsync(host, multiline))!.Summary).Text);

        // The first line that isn't blank, trimmed.
        var leadBreak = Guid.CreateVersion7();
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(leadBreak, form, new JsonObject { ["message"] = " \n  \n  Started later  \nsecond line" })));
        Assert.Equal("Started later", Assert.Single((await StoredAsync(host, leadBreak))!.Summary).Text);
        var spaces = Guid.CreateVersion7();
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(spaces, form, new JsonObject { ["message"] = "   Padded line   \nnext" })));
        Assert.Equal("Padded line", Assert.Single((await StoredAsync(host, spaces))!.Summary).Text);
    }

    [Fact]
    public async Task Answers_are_stored_as_written_with_only_preview_marks_removed()
    {
        await using var host = await FormsSubmissions.StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var inputs = new JsonArray(
            FormsSubmissions.ShortText("Name", required: true, name: "name"),
            FormsSubmissions.Input("phone", "formPhoneInput", new JsonObject { ["label"] = "Phone", ["required"] = true, ["name"] = "phone" }),
            FormsSubmissions.LongText("Message", required: true, name: "message"));
        var form = await FormsSubmissions.CreateFormAsync(host, inputs);
        const string Phone = "+47 12\u00a034 56 78";
        const string Message = "First line\r\nSecond line\nThird";
        var id = Guid.CreateVersion7();
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(id, form, new JsonObject
        {
            ["name"] = Stega.Mark("  Ada  ", Stega.Address(Guid.Parse(form), "en", "/contact")),
            ["phone"] = Phone,
            ["message"] = Message,
        })));
        var stored = await StoredAsync(host, id);
        var answers = stored!.Answers.ToDictionary(a => a.Key, a => a.Values, StringComparer.Ordinal);
        Assert.Equal(["  Ada  "], answers["name"]);
        Assert.Equal([Phone], answers["phone"]);
        Assert.Equal([Message], answers["message"]);
    }

    [Fact]
    public async Task Deleting_a_form_leaves_its_submissions_readable_until_their_time_is_out()
    {
        await using var host = await FormsSubmissions.StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host);
        var id = Guid.CreateVersion7();
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(id, form, FormsSubmissions.GoodAnswers())));
        (await host.Authoring.PostJson($"entries/{form}/delete")).Expect(HttpStatusCode.OK);
        var stored = await StoredAsync(host, id);
        Assert.NotNull(stored);
        Assert.Equal("Contact us", stored!.FormTitle);
        Assert.Equal(form, stored.FormId.ToString());
    }

    // -----------------------------------------------------------------------------------------------------------
    // Idempotency
    // -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_same_id_twice_stores_one_submission_and_returns_the_first_result_even_if_the_form_changed()
    {
        await using var host = await FormsSubmissions.StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host);
        var id = Guid.CreateVersion7();
        var first = await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(id, form, FormsSubmissions.GoodAnswers()));
        FormsSubmissions.ExpectSent(first);
        Assert.Equal(1, await SubmissionCountAsync(host));

        // A problem stores nothing, so the same id can be sent again after it: here the form changed between the two.
        var problemId = Guid.CreateVersion7();
        FormsSubmissions.ExpectProblems(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(problemId, form, new JsonObject { ["name"] = "Ada", ["email"] = "not an email" })),
            ("email", "Enter a valid email address."));
        Assert.Equal(1, await SubmissionCountAsync(host));

        // Change the form: new title, new success message, new label.
        (await host.Authoring.PatchJson($"entries/{form}", new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared",
            ["set"] = new JsonObject
            {
                ["title"] = "Renamed form",
                ["successMessage"] = "Changed message.",
                ["inputs[k:name].label"] = "Your full name",
            },
        })).Expect(HttpStatusCode.OK);
        await FormsSubmissions.PublishFormAsync(host, form);

        // The repeat with the first id gets the first result, unchanged.
        var repeat = await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(id, form, new JsonObject
        {
            ["name"] = "Someone else", ["email"] = "else@example.com",
        }));
        FormsSubmissions.ExpectSent(repeat);
        Assert.Equal(1, await SubmissionCountAsync(host));
        var stored = await StoredAsync(host, id);
        Assert.Equal(("Contact us", "Thank you for your message.", "Name"), (stored!.FormTitle, stored.SuccessMessage, stored.Answers[0].Label));
        Assert.Equal("Ada", Assert.Single(stored.Answers[0].Values));

        // The problem id was not stored, and now succeeds with the changed form.
        var retried = await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(problemId, form, FormsSubmissions.GoodAnswers()));
        FormsSubmissions.ExpectSent(retried, "Changed message.");
        Assert.Equal(2, await SubmissionCountAsync(host));
    }

    [Fact]
    public async Task Two_posts_with_one_id_at_the_same_time_store_one_submission_and_get_the_same_result()
    {
        var barrier = new MeetingSpamCheck(2);
        await using var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton<IFormSpamCheck>(barrier));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host);
        var id = Guid.CreateVersion7();
        var first = FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(id, form, FormsSubmissions.GoodAnswers("First", "first@example.com")));
        var second = FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(id, form, FormsSubmissions.GoodAnswers("Second", "second@example.com")));
        var replies = await Task.WhenAll(first, second);
        Assert.Equal(2, barrier.Arrived);
        FormsSubmissions.ExpectSent(replies[0]);
        FormsSubmissions.ExpectSent(replies[1]);
        Assert.Equal(1, await SubmissionCountAsync(host));
        var stored = await StoredAsync(host, id);
        Assert.NotNull(stored);
        var name = stored!.Answers.Single(a => a.Key == "name");
        var email = stored.Answers.Single(a => a.Key == "email");
        Assert.True(name.Values[0] == "First" && email.Values[0] == "first@example.com"
            || name.Values[0] == "Second" && email.Values[0] == "second@example.com");
    }

    // -----------------------------------------------------------------------------------------------------------
    // Form availability: site, published now, language, visibility
    // -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_form_must_be_live_on_the_site_in_the_language_and_admitted_by_visibility()
    {
        await using var host = await FormsSubmissions.StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var answers = FormsSubmissions.GoodAnswers();

        // Another site's form.
        var otherForm = await FormsSubmissions.CreateFormAsync(host, site: "other");
        FormsSubmissions.ExpectUnavailable(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(Guid.CreateVersion7(), otherForm, answers, site: "main")));
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(Guid.CreateVersion7(), otherForm, answers, site: "other")));

        // Unpublished.
        var draftForm = await FormsSubmissions.CreateFormAsync(host, publish: false);
        FormsSubmissions.ExpectUnavailable(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(Guid.CreateVersion7(), draftForm, answers)));

        // Missing in the language posted (the site has both en and nb, the form only en).
        var englishOnly = await FormsSubmissions.CreateFormAsync(host);
        FormsSubmissions.ExpectUnavailable(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(Guid.CreateVersion7(), englishOnly, answers, locale: "nb")));

        // Past its end time.
        var timed = await FormsSubmissions.CreateFormAsync(host, publish: false);
        var until = host.Clock.GetUtcNow().AddHours(1);
        (await host.Authoring.PostJson($"entries/{timed}/publish", new JsonObject
        {
            ["locales"] = new JsonArray("en"), ["publishUntil"] = until.ToString("O"),
        })).Expect(HttpStatusCode.OK);
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(Guid.CreateVersion7(), timed, answers)));
        host.Clock.Advance(TimeSpan.FromHours(1));
        await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct);
        FormsSubmissions.ExpectUnavailable(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(Guid.CreateVersion7(), timed, answers)));

        // Members only: without the visitor's groups unavailable, with them sent.
        var members = await FormsSubmissions.CreateFormAsync(host);
        (await host.Authoring.PostJson($"entries/{members}/visibility", new JsonObject { ["visibility"] = new JsonArray("signedIn") })).Expect(HttpStatusCode.OK);
        FormsSubmissions.ExpectUnavailable(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(Guid.CreateVersion7(), members, answers)));
        FormsSubmissions.ExpectUnavailable(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(Guid.CreateVersion7(), members, answers),
            r => r.Headers.TryAddWithoutValidation("Aronia-Visitor-Groups", "public")));
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(Guid.CreateVersion7(), members, answers),
            r => r.Headers.TryAddWithoutValidation("Aronia-Visitor-Groups", "signedIn")));
    }

    [Fact]
    public async Task A_form_type_the_model_lacks_or_a_site_does_not_allow_is_unavailable()
    {
        // A model that allows the form type only in the main site.
        await using (var host = await AroniaTestHost.StartAsync<MainOnlyFormsModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<OtherSite>().AddForms();
        }))
        {
            using var root = FormsSubmissions.Root(host);
            var token = await FormsSubmissions.TokenAsync(host);
            var reply = await FormsSubmissions.SubmitAsync(root, token,
                FormsSubmissions.Submission(Guid.CreateVersion7(), Guid.NewGuid().ToString(), FormsSubmissions.GoodAnswers(), site: "other"));
            FormsSubmissions.ExpectUnavailable(reply);
        }

        // A model without the package's form type, with the endpoint registered over it.
        await using (var host = await AroniaTestHost.StartAsync<Aronia.TestModel.TestModel>(cms =>
        {
            cms.AddSite<Aronia.TestModel.MainSite>();
            cms.Services.AddSingleton(new FormsOptions());
            cms.Services.AddSingleton(sp => new FormMessagesRegistry(sp.GetRequiredService<FormsOptions>()));
            cms.Services.AddScoped(sp => new FormInputChecker(sp.GetRequiredService<FormMessagesRegistry>()));
            cms.Services.AddScoped<FormSubmissions>();
            cms.Services.AddSingleton<IAroniaEndpoints, FormSubmissionEndpoints>();
        }))
        {
            using var root = FormsSubmissions.Root(host);
            var token = await FormsSubmissions.TokenAsync(host);
            var reply = await FormsSubmissions.SubmitAsync(root, token,
                FormsSubmissions.Submission(Guid.CreateVersion7(), Guid.NewGuid().ToString(), FormsSubmissions.GoodAnswers()));
            FormsSubmissions.ExpectUnavailable(reply);
        }
    }

    [Fact]
    public async Task A_page_address_is_shortened_for_spam_checks_before_any_length_limit()
    {
        var seen = new CapturingCheck();
        await using var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton<IFormSpamCheck>(seen));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host);

        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(Guid.CreateVersion7(), form, FormsSubmissions.GoodAnswers(), page: "/contact?utm=1#top")));
        Assert.Equal("/contact", Assert.Single(seen.Pages));

        seen.Pages.Clear();
        var longPath = "/" + new string('a', 3000) + "?q=1#f";
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(Guid.CreateVersion7(), form, FormsSubmissions.GoodAnswers(), page: longPath)));
        Assert.Equal("/" + new string('a', FormText.MaxPageLength - 1), Assert.Single(seen.Pages));

        // A surrogate pair at the cut is not split: one character short of the limit.
        seen.Pages.Clear();
        var emojis = "/" + string.Concat(Enumerable.Repeat("😀", 1500));
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(Guid.CreateVersion7(), form, FormsSubmissions.GoodAnswers(), page: emojis)));
        var kept = Assert.Single(seen.Pages);
        Assert.Equal(FormText.MaxPageLength - 1, kept.Length);
        Assert.Equal("/" + string.Concat(Enumerable.Repeat("😀", 1023)), kept);
        Assert.False(char.IsHighSurrogate(kept[^1]));
    }

    [Fact]
    public async Task An_empty_preview_token_is_unavailable_and_stores_nothing()
    {
        await using var host = await FormsSubmissions.StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host);
        FormsSubmissions.ExpectUnavailable(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(Guid.CreateVersion7(), form, FormsSubmissions.GoodAnswers(), previewToken: "")));
        Assert.Equal(0, await SubmissionCountAsync(host));

        // A null preview token is not a preview.
        var withNull = FormsSubmissions.Submission(Guid.CreateVersion7(), form, FormsSubmissions.GoodAnswers());
        withNull["previewToken"] = null;
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token, withNull));
        Assert.Equal(1, await SubmissionCountAsync(host));
    }

    [Fact]
    public async Task Schema_pending_says_the_answers_stay_on_the_page()
    {
        await using var host = await FormsSubmissions.StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host);
        var registry = host.Services.GetRequiredService<SchemaRegistry>();
        var previous = registry.View;
        try
        {
            registry.Set(new SchemaView(registry.CodeSchema));
            var reply = await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(Guid.CreateVersion7(), form, FormsSubmissions.GoodAnswers()));
            reply.Expect(HttpStatusCode.ServiceUnavailable);
            Assert.Equal("schemaPending", (string?)reply.Json["reason"]);
            Assert.Contains("stay on the page", (string?)reply.Json["hint"]!, StringComparison.Ordinal);
            Assert.Contains("send again", (string?)reply.Json["hint"]!, StringComparison.Ordinal);
            Assert.DoesNotContain("drops", (string?)reply.Json["hint"]!, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            registry.Set(previous);
        }
    }

    [Fact]
    public async Task Answers_to_removed_inputs_are_dropped_and_preview_marks_are_removed_before_checks()
    {
        await using var host = await FormsSubmissions.StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var maxThree = FormsSubmissions.ShortText("Name", required: true, name: "name", maxLength: 3);
        var form = await FormsSubmissions.CreateFormAsync(host, new JsonArray(maxThree, FormsSubmissions.Email()));
        var marked = Stega.Mark("abc", Stega.Address(Guid.Parse(form), "en", "/contact"));
        var id = Guid.CreateVersion7();
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(id, form, new JsonObject
        {
            ["name"] = marked, ["email"] = "ada@example.com", ["old"] = "dropped",
        })));
        var stored = await StoredAsync(host, id);
        Assert.Equal(["name", "email"], stored!.Answers.Select(a => a.Key));
        Assert.Equal("abc", Assert.Single(stored.Answers[0].Values));

        // Only preview marks is empty after unmarking, so required refuses it.
        FormsSubmissions.ExpectProblems(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(Guid.CreateVersion7(), form, new JsonObject
        {
            ["name"] = Stega.Encode(Stega.Address(Guid.Parse(form), "en", "/contact")),
            ["email"] = "ada@example.com",
        })), ("name", "This field is required."));

        // Remove the email input from the form and publish: a later post's email answer is dropped.
        (await host.Authoring.PatchJson($"entries/{form}", new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared", ["set"] = new JsonObject { ["inputs"] = new JsonArray(maxThree.DeepClone()) },
        })).Expect(HttpStatusCode.OK);
        await FormsSubmissions.PublishFormAsync(host, form);
        var later = Guid.CreateVersion7();
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(later, form, new JsonObject
        {
            ["name"] = "Ada", ["email"] = "ada@example.com",
        })));
        var laterStored = await StoredAsync(host, later);
        Assert.Equal(["name"], laterStored!.Answers.Select(a => a.Key));
    }

    // -----------------------------------------------------------------------------------------------------------
    // Request limits, token, rate limit
    // -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_body_over_256_KiB_is_refused_by_length_and_while_reading()
    {
        await using var host = await FormsSubmissions.StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host);
        var large = FormsSubmissions.Submission(Guid.CreateVersion7(), form, new JsonObject { ["name"] = new string('a', FormSubmissions.MaxBodyBytes), ["email"] = "ada@example.com" });
        var reply = await FormsSubmissions.SubmitAsync(root, token, large);
        reply.Expect(HttpStatusCode.RequestEntityTooLarge);
        Assert.Equal("usage", (string?)reply.Json["code"]);

        // Without a Content-Length the handler counts the bytes as it reads.
        using var request = new HttpRequestMessage(HttpMethod.Post, FormsSubmissions.Path);
        request.Headers.Authorization = new("Bearer", token);
        request.Content = new StreamContent(new Endless(1 << 20));
        request.Content.Headers.ContentType = new("application/json");
        using var response = await root.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal(0, await SubmissionCountAsync(host));
    }

    [Fact]
    public async Task Only_a_service_token_that_names_forms_submit_may_submit()
    {
        await using var host = await FormsSubmissions.StartAsync();
        using var root = FormsSubmissions.Root(host);
        var form = await FormsSubmissions.CreateFormAsync(host);
        JsonObject Body() => FormsSubmissions.Submission(Guid.CreateVersion7(), form, FormsSubmissions.GoodAnswers());

        (await FormsSubmissions.SubmitAsync(root, null, Body())).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "missingToken");
        (await FormsSubmissions.SubmitAsync(root, "ars_" + new string('x', 32), Body())).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "invalidToken");
        (await FormsSubmissions.SubmitAsync(root, AroniaTestHost.DevelopmentToken, Body())).Problem(HttpStatusCode.Forbidden, "refused", "missingScope");
        var admin = await FormsSubmissions.TokenAsync(host, Scopes.Admin);
        (await FormsSubmissions.SubmitAsync(root, admin, Body())).Problem(HttpStatusCode.Forbidden, "refused", "missingScope");
        var other = await FormsSubmissions.TokenAsync(host, Scopes.ContentRead);
        (await FormsSubmissions.SubmitAsync(root, other, Body())).Problem(HttpStatusCode.Forbidden, "refused", "missingScope");

        var made = await host.ExecuteAsync(new CreateToken { Name = "site", Kind = TokenKinds.Service, Scopes = [Scopes.FormsSubmit] });
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, made.Secret!, Body()));
        await host.ExecuteAsync(new RevokeToken { Token = made.Token.Id });
        (await FormsSubmissions.SubmitAsync(root, made.Secret!, Body())).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "tokenRevoked");
    }

    [Fact]
    public async Task The_rate_limit_is_counted_per_visitor()
    {
        await using var host = await FormsSubmissions.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:RateLimits:Enabled"] = "true",
            ["Aronia:RateLimits:Forms:PerNetwork"] = "2",
            ["Aronia:RateLimits:Forms:PerActor"] = "100",
            ["Aronia:RateLimits:Forms:PerPrefix"] = "100",
        });
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host);
        host.RemoteAddress = System.Net.IPAddress.Parse("203.0.113.50");
        const string Visitor = "198.51.100.10";
        Action<HttpRequestMessage> asVisitor = r => r.Headers.TryAddWithoutValidation("Aronia-Visitor-Address", Visitor);
        for (var i = 0; i < 2; i++)
        {
            FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(Guid.CreateVersion7(), form, FormsSubmissions.GoodAnswers()), asVisitor));
        }
        var refused = await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(Guid.CreateVersion7(), form, FormsSubmissions.GoodAnswers()), asVisitor);
        refused.Expect(HttpStatusCode.TooManyRequests);
        Assert.Equal("tooManyRequests", (string?)refused.Json["reason"]);
        Assert.DoesNotContain(Visitor, refused.Body!.ToJsonString(), StringComparison.Ordinal);

        // Another visitor of the same token has their own limit.
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(Guid.CreateVersion7(), form, FormsSubmissions.GoodAnswers()),
            r => r.Headers.TryAddWithoutValidation("Aronia-Visitor-Address", "198.51.100.11")));
    }

    // -----------------------------------------------------------------------------------------------------------
    // Spam checks
    // -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_hidden_input_marks_suspected_spam_and_the_visitor_gets_the_ordinary_answer()
    {
        await using var host = await FormsSubmissions.StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host);
        var id = Guid.CreateVersion7();
        var now = host.Clock.GetUtcNow();
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(id, form, FormsSubmissions.GoodAnswers(), hidden: "I am a bot")));
        var stored = await StoredAsync(host, id);
        Assert.True(stored!.Spam);
        Assert.Equal(now.AddDays(FormsOptions.SpamRetentionDays), stored.DeleteAt);
        Assert.Equal(now.AddDays(30), stored.NormalDeleteAt);
    }

    [Fact]
    public async Task A_sites_spam_check_marks_spam_fails_open_and_never_logs_its_exception()
    {
        const string Secret = "secret-answer-text-829";
        var throwing = new ThrowingCheck(Secret);
        var deciding = new DecidingCheck();
        var logs = new SubmissionLogs();
        await using var host = await FormsSubmissions.StartAsync(
            configure: cms =>
            {
                cms.Services.AddSingleton<IFormSpamCheck>(throwing);
                cms.Services.AddSingleton<IFormSpamCheck>(deciding);
            }, logs: logs);
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host);

        // A check that says spam wins beside one that throws. It decides at once, so the other's failure may go unlogged here.
        deciding.IsSpam = true;
        var spamId = Guid.CreateVersion7();
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(spamId, form, new JsonObject { ["name"] = Secret, ["email"] = "ada@example.com" })));
        Assert.True((await StoredAsync(host, spamId))!.Spam);
        Assert.DoesNotContain(logs.Lines, line => line.Contains(Secret, StringComparison.Ordinal));

        // Without a spam answer every check is waited for: the failure is logged and counts as not spam.
        deciding.IsSpam = false;
        var cleanId = Guid.CreateVersion7();
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(cleanId, form, new JsonObject { ["name"] = Secret, ["email"] = "ada@example.com" })));
        Assert.False((await StoredAsync(host, cleanId))!.Spam);
        Assert.Contains(logs.Lines, line => line.Contains("form spam check", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(logs.Lines, line => line.Contains(Secret, StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Lines, line => line.Contains("threw", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_spam_check_that_takes_more_than_five_seconds_counts_as_not_spam()
    {
        var slow = new SlowCheck();
        await using var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton<IFormSpamCheck>(slow));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host);
        var id = Guid.CreateVersion7();
        var sending = FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(id, form, FormsSubmissions.GoodAnswers("Answer in slow check", "ada@example.com")));
        await slow.Entered.Task.WaitAsync(Ct);
        host.Clock.Advance(TimeSpan.FromSeconds(6));
        FormsSubmissions.ExpectSent(await sending);
        var stored = await StoredAsync(host, id);
        Assert.False(stored!.Spam);
        Assert.Equal(TimeSpan.FromDays(30), stored.DeleteAt - stored.ReceivedAt);
    }

    [Fact]
    public async Task Success_goes_to_the_page_when_it_is_live_visible_and_in_the_language_else_the_message_or_sent()
    {
        await using var host = await FormsSubmissions.StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var home = await FormsSubmissions.CreatePageAsync(host, "home");
        var livePage = await FormsSubmissions.CreatePageAsync(host, "thanks", parent: home);
        var draftPage = await FormsSubmissions.CreatePageAsync(host, "draft", parent: home, publish: false);
        var answers = FormsSubmissions.GoodAnswers();

        // The page is live in the language: the visitor goes there.
        var withLivePage = await FormsSubmissions.CreateFormAsync(host, successMessage: "Thanks", successPage: livePage);
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(Guid.CreateVersion7(), withLivePage, answers)), "Thanks", "/en/thanks");

        // The page isn't live: the form's message is shown.
        var withDraftPage = await FormsSubmissions.CreateFormAsync(host, successMessage: "Still thanks", successPage: draftPage);
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(Guid.CreateVersion7(), withDraftPage, answers)), "Still thanks", null);

        // No message and no live page: the built-in sent message.
        var withoutMessage = await FormsSubmissions.CreateFormAsync(host, successMessage: null, successPage: draftPage);
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(Guid.CreateVersion7(), withoutMessage, answers)), FormMessages.English.Sent, null);

        // The form is in Norwegian but the page is only in English: the form's message.
        var norwegian = await FormsSubmissions.CreateFormAsync(host, locale: "nb", successMessage: "Takk", successPage: livePage);
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(Guid.CreateVersion7(), norwegian, answers, locale: "nb")), "Takk", null);

        // The page is in the language but members only: anonymous visitors get the message, signed-in ones the page.
        var membersPage = await FormsSubmissions.CreatePageAsync(host, "members", parent: home);
        (await host.Authoring.PostJson($"entries/{membersPage}/visibility", new JsonObject { ["visibility"] = new JsonArray("signedIn") }))
            .Expect(HttpStatusCode.OK);
        var withMembersPage = await FormsSubmissions.CreateFormAsync(host, successMessage: "Message for visitors", successPage: membersPage);
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(Guid.CreateVersion7(), withMembersPage, answers)), "Message for visitors", null);
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(Guid.CreateVersion7(), withMembersPage, answers),
            r => r.Headers.TryAddWithoutValidation("Aronia-Visitor-Groups", "signedIn")), "Message for visitors", "/en/members");
    }

    [Fact]
    public async Task Request_strings_refuse_nul_and_unpaired_surrogates_before_storage_or_logs()
    {
        var logs = new SubmissionLogs();
        await using var host = await FormsSubmissions.StartAsync(logs: logs);
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host);
        const string Nul = "\0";
        var bad = new[]
        {
            FormsSubmissions.Submission(Guid.CreateVersion7(), form, new JsonObject { ["na" + Nul + "me"] = "Ada", ["email"] = "ada@example.com" }),
            FormsSubmissions.Submission(Guid.CreateVersion7(), form, FormsSubmissions.GoodAnswers(), site: "main" + Nul),
            FormsSubmissions.Submission(Guid.CreateVersion7(), form, FormsSubmissions.GoodAnswers(), locale: "en" + Nul),
            FormsSubmissions.Submission(Guid.CreateVersion7(), form, FormsSubmissions.GoodAnswers(), page: "/contact" + Nul),
            FormsSubmissions.Submission(Guid.CreateVersion7(), form, FormsSubmissions.GoodAnswers(), hidden: "bot" + Nul),
            FormsSubmissions.Submission(Guid.CreateVersion7(), form, FormsSubmissions.GoodAnswers(), previewToken: "arp_preview" + Nul),
        };
        foreach (var body in bad)
        {
            var reply = await FormsSubmissions.SubmitAsync(root, token, body);
            reply.Expect(HttpStatusCode.BadRequest);
            Assert.Equal("usage", (string?)reply.Json["code"]);
            Assert.DoesNotContain(Nul, reply.Body!.ToJsonString(), StringComparison.Ordinal);
        }
        Assert.Equal(0, await SubmissionCountAsync(host));

        // An answer with NUL is refused by the input checker, by its localized message, and stored nowhere.
        FormsSubmissions.ExpectProblems(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(Guid.CreateVersion7(), form, FormsSubmissions.GoodAnswers("Ada" + Nul, "ada@example.com"))),
            ("name", FormMessages.English.InvalidCharacters));
        Assert.Equal(0, await SubmissionCountAsync(host));

        // The same care in a direct in-process call: a bad site string is a usage problem, an unpaired surrogate in an
        // answer is a problem on that input. Neither passes on to storage or logs.
        using var scope = host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<FormSubmissions>();
        var badSite = await Assert.ThrowsAsync<ProblemException>(() => service.SubmitAsync(new FormSubmissionRequest
        {
            Id = Guid.CreateVersion7(),
            Form = Guid.Parse(form),
            Site = "main\ud800",
            Locale = "en",
            Page = "/contact",
            Answers = new Dictionary<string, FormAnswer>(StringComparer.Ordinal) { ["name"] = FormAnswer.FromText("Ada"), ["email"] = FormAnswer.FromText("ada@example.com") },
        }, Ct).AsTask());
        Assert.Equal(ProblemCode.Usage, badSite.Problem.Code);
        var badAnswer = await service.SubmitAsync(new FormSubmissionRequest
        {
            Id = Guid.CreateVersion7(),
            Form = Guid.Parse(form),
            Site = "main",
            Locale = "en",
            Page = "/contact",
            Answers = new Dictionary<string, FormAnswer>(StringComparer.Ordinal) { ["name"] = FormAnswer.FromText("Ada\ud800"), ["email"] = FormAnswer.FromText("ada@example.com") },
        }, Ct);
        Assert.Equal(FormSubmissionStatus.Problems, badAnswer.Status);
        Assert.Equal(FormMessages.English.InvalidCharacters, badAnswer.Problems["name"]);
        Assert.Equal(0, await SubmissionCountAsync(host));
        Assert.DoesNotContain(logs.Lines, line => line.Contains(Nul, StringComparison.Ordinal) || line.Contains('\ud800'));
    }

    [Fact]
    public async Task A_repeat_of_an_id_is_only_for_the_same_site_and_form()
    {
        await using var host = await FormsSubmissions.StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var formA = await FormsSubmissions.CreateFormAsync(host);
        var formB = await FormsSubmissions.CreateFormAsync(host);
        var formOther = await FormsSubmissions.CreateFormAsync(host, site: "other");
        var id = Guid.CreateVersion7();
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(id, formA, FormsSubmissions.GoodAnswers())));

        // Another form of the same site, another site, and a form that doesn't exist: unavailable, no store.
        FormsSubmissions.ExpectUnavailable(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(id, formB, FormsSubmissions.GoodAnswers())));
        FormsSubmissions.ExpectUnavailable(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(id, formOther, FormsSubmissions.GoodAnswers("Other", "other@example.com"), site: "other")));
        FormsSubmissions.ExpectUnavailable(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(id, Guid.NewGuid().ToString(), FormsSubmissions.GoodAnswers())));

        // Another language is still a repeat of the same site and form, answered before the form is read again.
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(id, formA, FormsSubmissions.GoodAnswers(), locale: "nb")));
        Assert.Equal(1, await SubmissionCountAsync(host));
        Assert.Equal(Guid.Parse(formA), (await StoredAsync(host, id))!.FormId);

        // A new id with a missing form stores nothing either.
        FormsSubmissions.ExpectUnavailable(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(Guid.CreateVersion7(), Guid.NewGuid().ToString(), FormsSubmissions.GoodAnswers())));
        Assert.Equal(1, await SubmissionCountAsync(host));

        // Empty UUIDs are a malformed submission.
        var emptyId = await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(Guid.Empty, formA, FormsSubmissions.GoodAnswers()));
        emptyId.Expect(HttpStatusCode.BadRequest);
        Assert.Equal("usage", (string?)emptyId.Json["code"]);
        var emptyForm = await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(Guid.CreateVersion7(), Guid.Empty.ToString(), FormsSubmissions.GoodAnswers()));
        emptyForm.Expect(HttpStatusCode.BadRequest);
        Assert.Equal("usage", (string?)emptyForm.Json["code"]);
        Assert.Equal(1, await SubmissionCountAsync(host));
    }

    [Fact]
    public async Task Two_posts_of_one_id_to_two_forms_at_once_store_one_and_the_other_is_unavailable()
    {
        var barrier = new MeetingSpamCheck(2);
        await using var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton<IFormSpamCheck>(barrier));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var formA = await FormsSubmissions.CreateFormAsync(host);
        var formB = await FormsSubmissions.CreateFormAsync(host);
        var id = Guid.CreateVersion7();
        var first = FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(id, formA, FormsSubmissions.GoodAnswers("A", "a@example.com")));
        var second = FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(id, formB, FormsSubmissions.GoodAnswers("B", "b@example.com")));
        var replies = await Task.WhenAll(first, second);
        Assert.Equal(2, barrier.Arrived);
        var accepted = Assert.Single(replies, r => r.Status == HttpStatusCode.OK);
        var refused = Assert.Single(replies, r => r.Status == HttpStatusCode.NotFound);
        FormsSubmissions.ExpectSent(accepted);
        FormsSubmissions.ExpectUnavailable(refused);
        Assert.Equal(1, await SubmissionCountAsync(host));
        var stored = await StoredAsync(host, id);
        Assert.True(stored!.FormId == Guid.Parse(formA) || stored.FormId == Guid.Parse(formB));
    }

    [Fact]
    public async Task A_locale_the_site_does_not_have_is_unavailable_without_naming_its_locales()
    {
        await using var host = await FormsSubmissions.StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host);
        foreach (var locale in new[] { "sv", "EN" })
        {
            var reply = await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(Guid.CreateVersion7(), form, FormsSubmissions.GoodAnswers(), locale: locale));
            FormsSubmissions.ExpectUnavailable(reply);
            Assert.DoesNotContain("main", reply.Body!.ToJsonString(), StringComparison.Ordinal);
        }
        // Other usage errors aren't swallowed by the unavailable answer.
        var badGroups = await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(Guid.CreateVersion7(), form, FormsSubmissions.GoodAnswers()),
            r => r.Headers.TryAddWithoutValidation("Aronia-Visitor-Groups", "public,members"));
        badGroups.Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal(0, await SubmissionCountAsync(host));
    }

    [Fact]
    public async Task Marking_spam_recomputes_the_delete_time_in_both_directions_and_again_does_not_extend_it()
    {
        await using var host = await FormsSubmissions.StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, retentionDays: 14);
        var id = Guid.CreateVersion7();
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(id, form, FormsSubmissions.GoodAnswers())));
        var t0 = host.Clock.GetUtcNow();
        var storage = host.Services.GetRequiredService<IStorage>();
        var formIds = new[] { Guid.Parse(form) };
        var stored = (await StoredAsync(host, id))!;
        Assert.Equal((t0.AddDays(14), t0.AddDays(14)), (stored.DeleteAt, stored.NormalDeleteAt));

        // Marked spam two days later: deleted at the earlier of the normal time and 7 days after the marking.
        host.Clock.Advance(TimeSpan.FromDays(2));
        await using (var session = await storage.BeginAsync(Ct))
        {
            Assert.Single((await session.Forms.MarkSpamAsync("main", Guid.Parse(form), [id], true, host.Clock.GetUtcNow(), Ct)).Changed);
            await session.CommitAsync(Ct);
        }
        var marked = (await StoredAsync(host, id))!;
        Assert.True(marked.Spam);
        Assert.Equal(t0.AddDays(2 + 7), marked.DeleteAt);
        Assert.Equal(t0.AddDays(14), marked.NormalDeleteAt);

        // Marking it spam again a day later does not extend the delete time.
        host.Clock.Advance(TimeSpan.FromDays(1));
        await using (var session = await storage.BeginAsync(Ct))
        {
            Assert.Empty((await session.Forms.MarkSpamAsync("main", Guid.Parse(form), [id], true, host.Clock.GetUtcNow(), Ct)).Changed);
            await session.CommitAsync(Ct);
        }
        Assert.Equal(t0.AddDays(2 + 7), (await StoredAsync(host, id))!.DeleteAt);

        // Marking it not spam restores the normal delete time.
        await using (var session = await storage.BeginAsync(Ct))
        {
            Assert.Single((await session.Forms.MarkSpamAsync("main", Guid.Parse(form), [id], false, host.Clock.GetUtcNow(), Ct)).Changed);
            await session.CommitAsync(Ct);
        }
        var cleared = (await StoredAsync(host, id))!;
        Assert.False(cleared.Spam);
        Assert.Equal(t0.AddDays(14), cleared.DeleteAt);
        Assert.Equal(t0.AddDays(14), cleared.NormalDeleteAt);

        // When the form's normal time is shorter than 7 days after marking, the normal time wins.
        var shortForm = await FormsSubmissions.CreateFormAsync(host, retentionDays: 5);
        var shortId = Guid.CreateVersion7();
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(shortId, shortForm, FormsSubmissions.GoodAnswers())));
        var shortAt = host.Clock.GetUtcNow();
        host.Clock.Advance(TimeSpan.FromDays(1));
        await using (var session = await storage.BeginAsync(Ct))
        {
            Assert.Single((await session.Forms.MarkSpamAsync("main", Guid.Parse(shortForm), [shortId], true, host.Clock.GetUtcNow(), Ct)).Changed);
            await session.CommitAsync(Ct);
        }
        var shortRow = (await StoredAsync(host, shortId))!;
        Assert.True(shortRow.Spam);
        Assert.Equal(shortAt.AddDays(5), shortRow.DeleteAt);
        Assert.Equal(shortAt.AddDays(5), shortRow.NormalDeleteAt);

        // Spam at receipt keeps the normal time too, for when the mark is undone.
        var receiptId = Guid.CreateVersion7();
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(receiptId, form, FormsSubmissions.GoodAnswers(), hidden: "bot")));
        var spamAtReceipt = (await StoredAsync(host, receiptId))!;
        Assert.Equal(spamAtReceipt.ReceivedAt.AddDays(7), spamAtReceipt.DeleteAt);
        Assert.Equal(spamAtReceipt.ReceivedAt.AddDays(14), spamAtReceipt.NormalDeleteAt);
    }

    [Fact]
    public async Task A_spam_check_that_blocks_synchronously_still_times_out_as_not_spam()
    {
        var blocking = new BlockingCheck();
        var previous = FormSubmissions.SpamCheckTimeout;
        FormSubmissions.SpamCheckTimeout = TimeSpan.FromMilliseconds(50);
        try
        {
            await using var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton<IFormSpamCheck>(blocking));
            using var root = FormsSubmissions.Root(host);
            var token = await FormsSubmissions.TokenAsync(host);
            var form = await FormsSubmissions.CreateFormAsync(host);
            var id = Guid.CreateVersion7();
            var sending = FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(id, form, FormsSubmissions.GoodAnswers()));
            await blocking.Entered.Task.WaitAsync(Ct);
            host.Clock.Advance(TimeSpan.FromMilliseconds(100));
            var reply = await sending.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            FormsSubmissions.ExpectSent(reply);
            var stored = await StoredAsync(host, id);
            Assert.False(stored!.Spam);
        }
        finally
        {
            blocking.Gate.Set();
            FormSubmissions.SpamCheckTimeout = previous;
        }
    }

    [Fact]
    public async Task Two_slow_spam_checks_share_one_five_second_limit()
    {
        var first = new SlowCheck();
        var second = new SlowCheck();
        var previous = FormSubmissions.SpamCheckTimeout;
        FormSubmissions.SpamCheckTimeout = TimeSpan.FromMilliseconds(100);
        try
        {
            await using var host = await FormsSubmissions.StartAsync(configure: cms =>
            {
                cms.Services.AddSingleton<IFormSpamCheck>(first);
                cms.Services.AddSingleton<IFormSpamCheck>(second);
            });
            using var root = FormsSubmissions.Root(host);
            var token = await FormsSubmissions.TokenAsync(host);
            var form = await FormsSubmissions.CreateFormAsync(host);
            var id = Guid.CreateVersion7();
            var sending = FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(id, form, FormsSubmissions.GoodAnswers()));
            // Both checks start before the clock moves, so they run at the same time.
            await Task.WhenAll(first.Entered.Task, second.Entered.Task).WaitAsync(Ct);
            host.Clock.Advance(TimeSpan.FromMilliseconds(150));
            FormsSubmissions.ExpectSent(await sending.WaitAsync(TimeSpan.FromSeconds(10), Ct));
            Assert.False((await StoredAsync(host, id))!.Spam);
        }
        finally
        {
            FormSubmissions.SpamCheckTimeout = previous;
        }
    }

    [Fact]
    public async Task A_slow_spam_check_does_not_hide_another_checks_spam()
    {
        var slow = new SlowCheck();
        var spam = new DecidingCheck { IsSpam = true };
        await using var host = await FormsSubmissions.StartAsync(configure: cms =>
        {
            cms.Services.AddSingleton<IFormSpamCheck>(slow);
            cms.Services.AddSingleton<IFormSpamCheck>(spam);
        });
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host);
        var id = Guid.CreateVersion7();
        var sending = FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(id, form, FormsSubmissions.GoodAnswers()));
        await slow.Entered.Task.WaitAsync(Ct);
        // The fast check decides without waiting for the slow one or for the shared limit.
        FormsSubmissions.ExpectSent(await sending.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.True((await StoredAsync(host, id))!.Spam);
    }

    // -----------------------------------------------------------------------------------------------------------
    // Preview
    // -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_preview_reads_its_form_checks_everything_and_stores_and_sends_nothing()
    {
        var counted = new CountingCheck();
        await using var host = await FormsSubmissions.StartAsync(configure: cms => cms.Services.AddSingleton<IFormSpamCheck>(counted));
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var home = await FormsSubmissions.CreatePageAsync(host, "home");
        var page = await FormsSubmissions.CreatePageAsync(host, "thanks", parent: home);
        var inputs = new JsonArray(FormsSubmissions.ShortText("Draft name", required: true, name: "name", maxLength: 3), FormsSubmissions.Email());
        var form = await FormsSubmissions.CreateFormAsync(host, inputs, retentionDays: 14, publish: false, successMessage: "Draft thanks.", successPage: page);
        var created = (await host.Authoring.PostJson("preview-tokens", new JsonObject { ["site"] = "main", ["shared"] = true })).Expect(HttpStatusCode.Created).Json;
        var preview = (string)created["secret"]!;

        // Not published: unavailable without the preview token.
        FormsSubmissions.ExpectUnavailable(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(Guid.CreateVersion7(), form, FormsSubmissions.GoodAnswers("Ada", "ada@example.com"))));

        // The preview reads the draft form: its draft message, page and label are used, and nothing is stored or checked for spam.
        var sent = await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(Guid.CreateVersion7(), form,
            FormsSubmissions.GoodAnswers("Ada", "ada@example.com"), previewToken: preview));
        FormsSubmissions.ExpectSent(sent, "Draft thanks.", "/en/thanks");
        Assert.Equal(0, await SubmissionCountAsync(host));
        Assert.Equal(0, counted.Calls);

        // Problems are checked too, in the preview's form.
        FormsSubmissions.ExpectProblems(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(Guid.CreateVersion7(), form,
            new JsonObject { ["name"] = "Ada", ["email"] = "not an email" }, previewToken: preview)),
            ("email", "Enter a valid email address."));
        Assert.Equal(0, await SubmissionCountAsync(host));

        // After publishing, a normal post is stored; a preview post still isn't.
        await FormsSubmissions.PublishFormAsync(host, form);
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(Guid.CreateVersion7(), form,
            FormsSubmissions.GoodAnswers("Ada", "ada@example.com"), previewToken: preview)), "Draft thanks.", "/en/thanks");
        Assert.Equal(0, await SubmissionCountAsync(host));
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(Guid.CreateVersion7(), form,
            FormsSubmissions.GoodAnswers("Ada", "ada@example.com"))), "Draft thanks.", "/en/thanks");
        Assert.Equal(1, await SubmissionCountAsync(host));
        Assert.Equal(1, counted.Calls);
    }

    // -----------------------------------------------------------------------------------------------------------
    // Retention, expiry reads and the job
    // -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_maximum_retention_over_3650_days_is_refused_at_startup()
    {
        var validator = new FormsOptionsValidator();
        Assert.True(validator.Validate(null, new FormsOptions { MaxRetentionDays = 3650 }).Succeeded);
        Assert.False(validator.Validate(null, new FormsOptions { MaxRetentionDays = 3651 }).Succeeded);
        var error = await Assert.ThrowsAsync<AroniaStartupException>(() => FormsSubmissions.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Forms:MaxRetentionDays"] = "5000000",
        }));
        Assert.Contains("Aronia:Forms:MaxRetentionDays", error.Message, StringComparison.Ordinal);
        Assert.Contains("3650", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Retention_uses_the_host_default_and_maximum_and_the_forms_own_days_for_normal_and_spam()
    {
        var defaults = new FormsOptions();
        Assert.Equal((30, 365, 7), (defaults.DefaultRetentionDays, defaults.MaxRetentionDays, FormsOptions.SpamRetentionDays));

        await using (var host = await FormsSubmissions.StartAsync(forms: options =>
        {
            options.DefaultRetentionDays = 10;
            options.MaxRetentionDays = 30;
        }))
        {
            using var root = FormsSubmissions.Root(host);
            var token = await FormsSubmissions.TokenAsync(host);
            foreach (var (formDays, normal, spam) in new (int?, int, int)[]
            {
                (null, 10, 7), (1, 1, 1), (3, 3, 3), (10, 10, 7), (20, 20, 7), (30, 30, 7), (100, 30, 7),
            })
            {
                var form = await FormsSubmissions.CreateFormAsync(host, retentionDays: formDays);
                var normalId = Guid.CreateVersion7();
                var spamId = Guid.CreateVersion7();
                FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(normalId, form, FormsSubmissions.GoodAnswers())));
                FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(spamId, form, FormsSubmissions.GoodAnswers(), hidden: "bot")));
                var normalRow = (await StoredAsync(host, normalId))!;
                var spamRow = (await StoredAsync(host, spamId))!;
                Assert.Equal(TimeSpan.FromDays(normal), normalRow.DeleteAt - normalRow.ReceivedAt);
                Assert.Equal(TimeSpan.FromDays(normal), normalRow.NormalDeleteAt - normalRow.ReceivedAt);
                Assert.Equal(TimeSpan.FromDays(spam), spamRow.DeleteAt - spamRow.ReceivedAt);
                Assert.Equal(TimeSpan.FromDays(normal), spamRow.NormalDeleteAt - spamRow.ReceivedAt);
            }
        }

        await using (var host = await FormsSubmissions.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Forms:DefaultRetentionDays"] = "5",
            ["Aronia:Forms:MaxRetentionDays"] = "7",
        }))
        {
            using var root = FormsSubmissions.Root(host);
            var token = await FormsSubmissions.TokenAsync(host);
            foreach (var (formDays, normal, spam) in new (int?, int, int)[] { (null, 5, 5), (3, 3, 3), (6, 6, 6), (20, 7, 7) })
            {
                var form = await FormsSubmissions.CreateFormAsync(host, retentionDays: formDays);
                var normalId = Guid.CreateVersion7();
                var spamId = Guid.CreateVersion7();
                FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(normalId, form, FormsSubmissions.GoodAnswers())));
                FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(spamId, form, FormsSubmissions.GoodAnswers(), hidden: "bot")));
                var normalRow = (await StoredAsync(host, normalId))!;
                var spamRow = (await StoredAsync(host, spamId))!;
                Assert.Equal(TimeSpan.FromDays(normal), normalRow.DeleteAt - normalRow.ReceivedAt);
                Assert.Equal(TimeSpan.FromDays(normal), normalRow.NormalDeleteAt - normalRow.ReceivedAt);
                Assert.Equal(TimeSpan.FromDays(spam), spamRow.DeleteAt - spamRow.ReceivedAt);
                Assert.Equal(TimeSpan.FromDays(normal), spamRow.NormalDeleteAt - spamRow.ReceivedAt);
            }
        }
    }

    [Fact]
    public async Task Reads_leave_out_a_submission_as_soon_as_its_time_is_out_and_the_job_removes_it()
    {
        await using var host = await FormsSubmissions.StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, retentionDays: 1);
        var id = Guid.CreateVersion7();
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(id, form, FormsSubmissions.GoodAnswers("UNIQUE-EXPIRED-829", "ada@example.com"))));
        var storage = host.Services.GetRequiredService<IStorage>();
        await using (var session = await storage.BeginReadAsync(Ct))
        {
            Assert.NotNull(await session.Forms.GetAsync(id, host.Clock.GetUtcNow(), Ct));
            Assert.Single(await session.Forms.ListAsync("main", Guid.Parse(form), null, null, host.Clock.GetUtcNow(), null, null, 10, FormSubmissionOrder.NewestFirst, includeAnswers: false, Ct));
            Assert.Equal(new FormSubmissionCounts(1, 1, 0), await CountsAsync(session, "main", form, host.Clock.GetUtcNow()));
        }
        host.Clock.Advance(TimeSpan.FromDays(1));
        await using (var session = await storage.BeginReadAsync(Ct))
        {
            Assert.Null(await session.Forms.GetAsync(id, host.Clock.GetUtcNow(), Ct));
            Assert.Empty(await session.Forms.ListAsync("main", Guid.Parse(form), null, null, host.Clock.GetUtcNow(), null, null, 10, FormSubmissionOrder.NewestFirst, includeAnswers: false, Ct));
            Assert.Equal(new FormSubmissionCounts(0, 0, 0), await CountsAsync(session, "main", form, host.Clock.GetUtcNow()));
        }
        // Still in the table, and the same id is stored anew.
        Assert.Equal(1, await SubmissionCountAsync(host));
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(id, form, FormsSubmissions.GoodAnswers("Reused after expiry", "ada@example.com"))));
        Assert.Equal(1, await SubmissionCountAsync(host));
        Assert.Equal("Reused after expiry", Assert.Single((await StoredAsync(host, id))!.Answers[0].Values));

        // The job removes what is past its time, and its result has only a count.
        host.Clock.Advance(TimeSpan.FromDays(1));
        (await host.Authoring.PostJson("jobs/forms.prune/run", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.Accepted);
        var ran = await host.Services.GetRequiredService<Jobs.JobScheduler>().RunPendingAsync(Ct);
        // The two submissions' email jobs pass with no recipients, and forms.prune removes the expired rows.
        Assert.Equal(3, ran);
        Assert.Equal(0, await SubmissionCountAsync(host));
        var result = await Database.ScalarTextAsync(host, "SELECT result::text FROM aronia.job_runs WHERE job = 'forms.prune' ORDER BY created_at DESC LIMIT 1");
        Assert.Equal(1, (int)JsonNode.Parse(result!)!["submissions"]!);
        Assert.DoesNotContain("UNIQUE-EXPIRED-829", result ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_prune_job_runs_on_a_restored_database_and_other_jobs_wait()
    {
        var host = await FormsSubmissions.StartAsync();
        try
        {
            using var root = FormsSubmissions.Root(host);
            var token = await FormsSubmissions.TokenAsync(host);
            var form = await FormsSubmissions.CreateFormAsync(host, retentionDays: 1);
            FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token,
                FormsSubmissions.Submission(Guid.CreateVersion7(), form, FormsSubmissions.GoodAnswers())));
            Assert.Equal(1, await SubmissionCountAsync(host));
            host.Clock.Advance(TimeSpan.FromDays(2));

            await Database.ExecuteAsync(host, "UPDATE aronia.environment SET environment_id = $1, name = 'prod', kind = 'production'", Guid.CreateVersion7());
            host = await host.RestartAsync();
            var scheduler = host.Services.GetRequiredService<Jobs.JobScheduler>();
            await scheduler.QueueDueAsync(Ct);
            host.Clock.Advance(TimeSpan.FromDays(2));
            Assert.Equal(1, await scheduler.RunDueAsync(Ct));
            Assert.Equal(0, await SubmissionCountAsync(host));
            Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.job_runs WHERE job = 'retention.expired'"));
            var result = await Database.ScalarTextAsync(host, "SELECT result::text FROM aronia.job_runs WHERE job = 'forms.prune' ORDER BY created_at DESC LIMIT 1");
            Assert.Equal(1, (int)JsonNode.Parse(result!)!["submissions"]!);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    // -----------------------------------------------------------------------------------------------------------
    // Store reads for the inbox (part 4)
    // -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_store_lists_pages_marks_and_deletes_always_narrowed_by_site_and_form()
    {
        await using var host = await FormsSubmissions.StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host);
        var otherForm = await FormsSubmissions.CreateFormAsync(host);
        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            var id = Guid.CreateVersion7();
            ids.Add(id);
            FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token,
                FormsSubmissions.Submission(id, form, FormsSubmissions.GoodAnswers($"Visitor {i}", $"v{i}@example.com"))));
            host.Clock.Advance(TimeSpan.FromMinutes(1));
        }
        var storage = host.Services.GetRequiredService<IStorage>();
        var now = host.Clock.GetUtcNow();
        await using (var session = await storage.BeginReadAsync(Ct))
        {
            var all = await session.Forms.ListAsync("main", Guid.Parse(form), null, null, now, null, null, 10, FormSubmissionOrder.NewestFirst, includeAnswers: false, Ct);
            Assert.Equal([ids[2], ids[1], ids[0]], all.Select(s => s.Id));
            var firstPage = await session.Forms.ListAsync("main", Guid.Parse(form), null, null, now, null, null, 2, FormSubmissionOrder.NewestFirst, includeAnswers: false, Ct);
            Assert.Equal([ids[2], ids[1]], firstPage.Select(s => s.Id));
            var secondPage = await session.Forms.ListAsync("main", Guid.Parse(form), null, null, now,
                new FormSubmissionPosition(firstPage[1].ReceivedAt, firstPage[1].Id), null, 2, FormSubmissionOrder.NewestFirst, includeAnswers: false, Ct);
            Assert.Equal([ids[0]], secondPage.Select(s => s.Id));
            Assert.Empty(await session.Forms.ListAsync("main", Guid.Parse(otherForm), null, null, now, null, null, 10, FormSubmissionOrder.NewestFirst, includeAnswers: false, Ct));
            Assert.Empty(await session.Forms.ListAsync("other", Guid.Parse(form), null, null, now, null, null, 10, FormSubmissionOrder.NewestFirst, includeAnswers: false, Ct));
            Assert.Equal(new FormSubmissionCounts(3, 3, 0), await CountsAsync(session, "main", form, now));
            Assert.Equal(new FormSubmissionCounts(0, 0, 0), await CountsAsync(session, "other", form, now));
        }
        await using (var session = await storage.BeginAsync(Ct))
        {
            Assert.Equal([ids[1]], (await session.Forms.MarkSpamAsync("main", Guid.Parse(form), [ids[1]], true, now, Ct)).Changed);
            Assert.Empty((await session.Forms.MarkSpamAsync("other", Guid.Parse(form), [ids[1]], true, now, Ct)).Changed);
            Assert.Equal([ids[2]], await session.Forms.MarkHandledAsync("main", Guid.Parse(form), [ids[2]], true, "handler@example.com", now, Ct));
            await session.CommitAsync(Ct);
        }
        await using (var session = await storage.BeginReadAsync(Ct))
        {
            Assert.Equal(new FormSubmissionCounts(2, 1, 1), await CountsAsync(session, "main", form, now));
            Assert.Equal([ids[1]], (await session.Forms.ListAsync("main", Guid.Parse(form), spam: true, null, now, null, null, 10, FormSubmissionOrder.NewestFirst, includeAnswers: false, Ct)).Select(s => s.Id));
            Assert.Equal([ids[2]], (await session.Forms.ListAsync("main", Guid.Parse(form), null, handled: true, now, null, null, 10, FormSubmissionOrder.NewestFirst, includeAnswers: false, Ct)).Select(s => s.Id));
            var handled = await session.Forms.GetAsync(ids[2], now, Ct);
            Assert.Equal(("handler@example.com", true, true), (handled!.HandledBy, handled.Handled, handled.HandledAt == now));
        }

        // A deleted user's id is cleared from who handled it; the submission stays handled.
        var records = host.Services.GetServices<Aronia.Operations.Users.IUserRecords>().ToList();
        var formsRecords = Assert.Single(records, record => record.GetType().Name == "FormsUserRecords");
        await formsRecords.DeleteUserAsync("handler@example.com", Ct);
        await using (var session = await storage.BeginReadAsync(Ct))
        {
            var handled = await session.Forms.GetAsync(ids[2], now, Ct);
            Assert.True(handled!.Handled);
            Assert.Null(handled.HandledBy);
            Assert.Equal(now, handled.HandledAt);
        }

        await using (var session = await storage.BeginAsync(Ct))
        {
            Assert.Equal([ids[0]], await session.Forms.DeleteAsync("main", Guid.Parse(form), [ids[0]], now, Ct));
            Assert.Empty(await session.Forms.DeleteAsync("other", Guid.Parse(form), [ids[1]], now, Ct));
            await session.CommitAsync(Ct);
        }
        Assert.Equal(2, await SubmissionCountAsync(host));
    }

    [Fact]
    public async Task The_forms_service_receives_a_submission_in_process_without_http()
    {
        await using var host = await FormsSubmissions.StartAsync();
        var form = await FormsSubmissions.CreateFormAsync(host);
        var id = Guid.CreateVersion7();
        using var scope = host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<Aronia.Forms.FormSubmissions>();
        var result = await service.SubmitAsync(new FormSubmissionRequest
        {
            Id = id,
            Form = Guid.Parse(form),
            Site = "main",
            Locale = "en",
            Page = "/contact",
            Answers = new Dictionary<string, FormAnswer>(StringComparer.Ordinal)
            {
                ["name"] = FormAnswer.FromText("Ada"),
                ["email"] = FormAnswer.FromText("ada@example.com"),
            },
        }, Ct);
        Assert.Equal(FormSubmissionStatus.Sent, result.Status);
        Assert.True(result.Stored);
        Assert.Equal(1, await SubmissionCountAsync(host));
        Assert.NotNull(await StoredAsync(host, id));
    }

    // -----------------------------------------------------------------------------------------------------------
    // Privacy
    // -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task No_answer_or_visitor_address_goes_anywhere_but_the_forms_tables()
    {
        const string Success = "UNIQUE-SUCCESS-829";
        const string Problem = "UNIQUE-PROBLEM-829";
        const string Unavailable = "UNIQUE-UNAVAILABLE-829";
        const string Large = "UNIQUE-LARGE-829";
        const string Malformed = "UNIQUE-BADJSON-829";
        const string SpamThrow = "UNIQUE-SPAM-THROW-829";
        const string Visitor = "198.51.100.77";
        const string Recipient = "unique-recipient-829@example.com";
        const string RefusedRecipient = "unique-refused-recipient-829@example.com";
        var logs = new SubmissionLogs();
        await using var host = await FormsSubmissions.StartAsync(
            configure: cms => cms.Services.AddSingleton<IFormSpamCheck>(new ThrowingCheck("boom " + SpamThrow)), logs: logs);
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, new JsonArray(
            FormsSubmissions.ShortText("Name", required: true, name: "name"),
            FormsSubmissions.Email()));
        await host.Authoring.PostJson("webhooks", new JsonObject
        {
            ["name"] = "front-end", ["url"] = "https://hooks.example.com/aronia", ["events"] = new JsonArray("*"),
        });

        // A stored submission with the visitor's address header.
        var storedId = Guid.CreateVersion7();
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(storedId, form, FormsSubmissions.GoodAnswers(Success, "ada@example.com")),
            r => r.Headers.TryAddWithoutValidation("Aronia-Visitor-Address", Visitor)));

        // Posts that fail in each way.
        FormsSubmissions.ExpectProblems(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(Guid.CreateVersion7(), form, new JsonObject { ["name"] = Problem, ["email"] = Problem })),
            ("email", "Enter a valid email address."));
        FormsSubmissions.ExpectUnavailable(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(Guid.CreateVersion7(), Guid.NewGuid().ToString(), FormsSubmissions.GoodAnswers(Unavailable, "ada@example.com"))));
        var large = await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(Guid.CreateVersion7(), form, new JsonObject { ["name"] = new string('x', FormSubmissions.MaxBodyBytes), ["email"] = Large }));
        large.Expect(HttpStatusCode.RequestEntityTooLarge);
        using (var request = new HttpRequestMessage(HttpMethod.Post, FormsSubmissions.Path))
        {
            request.Headers.Authorization = new("Bearer", token);
            request.Content = new StringContent($$"""{ "id": "{{Guid.CreateVersion7()}}", "form": "{{form}}", "site": "main", "locale": "en", "page": "/contact", "answers": { "name": "{{Malformed}}" """, Encoding.UTF8, "application/json");
            using var broken = await root.SendAsync(request, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, broken.StatusCode);
            Assert.DoesNotContain(Malformed, await broken.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }
        // The spam check throws with a secret in its message: it fails open, and the log has only its type.
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(Guid.CreateVersion7(), form, FormsSubmissions.GoodAnswers("Ada", "spam@example.com"))));

        // The forms operations run on the stored submission and its recipients, with idempotency keys too: their
        // inputs and results must leave nothing of an answer or an address outside the forms tables.
        (await host.Authoring.PutJson($"forms/{form}/recipients", new JsonObject
        {
            ["form"] = form, ["recipients"] = new JsonArray(Recipient),
        }, r => r.Headers.Add("Idempotency-Key", "privacy-recipients"))).Expect(HttpStatusCode.OK);
        // A refused change with an address in its input leaves no address in the audit either.
        var viewer = (await host.ExecuteAsync(new CreateToken
        {
            Name = "Viewer", Kind = TokenKinds.Service, Scopes = ["content:read", "forms:read"], Roles = ["viewer"],
        })).Secret!;
        using (var viewerClient = host.CreateAuthoringClient(viewer))
        {
            (await viewerClient.PutJson($"forms/{form}/recipients", new JsonObject
            {
                ["form"] = form, ["recipients"] = new JsonArray(RefusedRecipient),
            })).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        }
        (await host.Authoring.GetJson($"forms/{form}/recipients")).Expect(HttpStatusCode.OK);
        (await host.Authoring.GetJson($"forms/{form}/submissions")).Expect(HttpStatusCode.OK);
        (await host.Authoring.GetJson($"forms/{form}/submissions/{storedId}")).Expect(HttpStatusCode.OK);
        using (var exported = await host.Authoring.GetAsync($"forms/{form}/submissions/export", Ct))
        {
            exported.EnsureSuccessStatusCode();
            Assert.Contains(Success, await exported.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }
        (await host.Authoring.PostJson($"forms/{form}/submissions/handled", new JsonObject
        {
            ["form"] = form, ["submissions"] = new JsonArray(storedId.ToString()), ["handled"] = true,
        }, r => r.Headers.Add("Idempotency-Key", "privacy-handled"))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"forms/{form}/submissions/spam", new JsonObject
        {
            ["form"] = form, ["submissions"] = new JsonArray(storedId.ToString()), ["spam"] = true,
        })).Expect(HttpStatusCode.OK);

        // The inbox list returns the stored summary; the forms list carries no visitor text at all.
        var listed = (await host.Authoring.GetJson($"forms/{form}/submissions")).Expect(HttpStatusCode.OK).Json;
        var listedStored = listed["items"]!.AsArray().Single(i => (string?)i!["id"] == storedId.ToString())!;
        Assert.Equal(Success, (string?)listedStored["summary"]![0]!["text"]);
        Assert.DoesNotContain(Success, (await host.Authoring.GetJson("forms")).Expect(HttpStatusCode.OK).Body!.ToJsonString(), StringComparison.Ordinal);

        // The forms tables are the only places the stored text and the recipients are.
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.forms_submissions WHERE answers::text LIKE '%' || $1::text || '%'", Success));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.forms_submissions WHERE summary::text LIKE '%' || $1::text || '%'", Success));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.forms_recipients WHERE email = $1", Recipient));
        foreach (var secret in new[] { Problem, Unavailable, Large, Malformed, SpamThrow, Visitor, Recipient })
        {
            Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.forms_submissions WHERE answers::text LIKE '%' || $1::text || '%'", secret));
        }

        // Search every other surface: the event log, the search index, sync's tables, idempotency keys, confirm tokens,
        // runs, jobs, webhook deliveries and the log.
        var surfaces = new Dictionary<string, string>
        {
            ["events"] = await AllTextAsync(host, "SELECT * FROM aronia.events"),
            ["search"] = await AllTextAsync(host, "SELECT * FROM aronia.search_documents"),
            ["draft search"] = await AllTextAsync(host, "SELECT * FROM aronia.draft_search_documents"),
            ["sync sources"] = await AllTextAsync(host, "SELECT * FROM aronia.sync_sources"),
            ["sync entries"] = await AllTextAsync(host, "SELECT * FROM aronia.sync_entries"),
            ["sync bases"] = await AllTextAsync(host, "SELECT * FROM aronia.sync_pending_bases"),
            ["idempotency"] = await AllTextAsync(host, "SELECT * FROM aronia.idempotency_keys"),
            ["confirm tokens"] = await AllTextAsync(host, "SELECT * FROM aronia.confirm_tokens"),
            ["runs"] = await AllTextAsync(host, "SELECT * FROM aronia.runs"),
            ["jobs"] = await AllTextAsync(host, "SELECT * FROM aronia.jobs"),
            ["job runs"] = await AllTextAsync(host, "SELECT * FROM aronia.job_runs"),
            ["webhook deliveries"] = await AllTextAsync(host, "SELECT * FROM aronia.webhook_deliveries"),
            ["logs"] = string.Join("\n", logs.Lines),
            ["forms"] = await AllTextAsync(host, "SELECT * FROM aronia.forms_submissions"),
            ["recipients"] = await AllTextAsync(host, "SELECT * FROM aronia.forms_recipients"),
        };
        Assert.Contains(Success, surfaces["forms"], StringComparison.Ordinal);
        Assert.Contains(Recipient, surfaces["recipients"], StringComparison.Ordinal);
        foreach (var (where, text) in surfaces)
        {
            if (where is "forms" or "recipients")
            {
                continue;
            }
            foreach (var secret in new[] { Success, Problem, Unavailable, Large, Malformed, SpamThrow, Visitor, Recipient, RefusedRecipient })
            {
                Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task A_database_error_while_storing_never_puts_an_answer_in_the_problem_or_log()
    {
        const string Secret = "UNIQUE-DB-829";
        var logs = new SubmissionLogs();
        await using var host = await FormsSubmissions.StartAsync(logs: logs);
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host);
        await Database.ExecuteAsync(host, TestDb.Either(
            """
            CREATE OR REPLACE FUNCTION aronia.test_refuse_form() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                RAISE EXCEPTION 'refused: %', NEW.answers::text;
            END $$;
            DROP TRIGGER IF EXISTS test_refuse_form ON aronia.forms_submissions;
            CREATE TRIGGER test_refuse_form BEFORE INSERT ON aronia.forms_submissions FOR EACH ROW EXECUTE FUNCTION aronia.test_refuse_form();
            """,
            """
            CREATE TRIGGER test_refuse_form BEFORE INSERT ON forms_submissions BEGIN SELECT RAISE(ABORT, 'refused'); END
            """));
        try
        {
            var reply = await FormsSubmissions.SubmitAsync(root, token,
                FormsSubmissions.Submission(Guid.CreateVersion7(), form, FormsSubmissions.GoodAnswers(Secret, "ada@example.com")));
            reply.Expect(HttpStatusCode.ServiceUnavailable);
            Assert.Equal("unavailable", (string?)reply.Json["code"]);
            Assert.DoesNotContain(Secret, reply.Body!.ToJsonString(), StringComparison.Ordinal);
            Assert.DoesNotContain(logs.Lines, line => line.Contains(Secret, StringComparison.Ordinal));
            Assert.Contains(logs.Lines, line => line.Contains("Storing a form submission failed", StringComparison.Ordinal));
            Assert.Equal(0, await SubmissionCountAsync(host));
        }
        finally
        {
            await Database.ExecuteAsync(host, TestDb.Either("DROP TRIGGER IF EXISTS test_refuse_form ON aronia.forms_submissions", "DROP TRIGGER IF EXISTS test_refuse_form"));
            await Database.ExecuteAsync(host, TestDb.Either("DROP FUNCTION IF EXISTS aronia.test_refuse_form()", "SELECT 1"));
        }
    }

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

    // -----------------------------------------------------------------------------------------------------------
    // The checks and helpers the tests register
    // -----------------------------------------------------------------------------------------------------------

    private sealed class MainOnlyFormsModel : IContentModel
    {
        public static ContentModel Model { get; } = Build();

        private static ContentModel Build()
        {
            var source = FormsTestModel.Model;
            var manifest = JsonNode.Parse(source.ManifestJson)!.AsObject();
            var type = manifest["types"]!.AsArray().OfType<JsonObject>().Single(t => (string?)t["key"] == "form")!;
            type["allowedSites"] = new JsonArray("main");
            manifest["hash"] = "sha256:mainonlyforms0001";
            return new ContentModel(manifest.ToJsonString(), "sha256:mainonlyforms0001", source.Types, source.Sites);
        }
    }

    private sealed class CapturingCheck : IFormSpamCheck
    {
        public List<string> Pages { get; } = [];

        public ValueTask<bool> IsSpamAsync(FormSpamCheckContext context, CancellationToken cancellationToken)
        {
            Pages.Add(context.Page);
            return ValueTask.FromResult(false);
        }
    }

    private sealed class MeetingSpamCheck(int count) : IFormSpamCheck
    {
        private readonly TaskCompletionSource _met = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;

        public int Arrived => Volatile.Read(ref _arrived);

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

    private sealed class ThrowingCheck(string message) : IFormSpamCheck
    {
        public ValueTask<bool> IsSpamAsync(FormSpamCheckContext context, CancellationToken cancellationToken) =>
            throw new InvalidOperationException(message);
    }

    private sealed class DecidingCheck : IFormSpamCheck
    {
        public bool IsSpam { get; set; }

        public ValueTask<bool> IsSpamAsync(FormSpamCheckContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(IsSpam);
    }

    private sealed class CountingCheck : IFormSpamCheck
    {
        public int Calls { get; private set; }

        public ValueTask<bool> IsSpamAsync(FormSpamCheckContext context, CancellationToken cancellationToken)
        {
            Calls++;
            return ValueTask.FromResult(false);
        }
    }

    private sealed class SlowCheck : IFormSpamCheck
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<bool> IsSpamAsync(FormSpamCheckContext context, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return true;
        }
    }

    private sealed class BlockingCheck : IFormSpamCheck
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ManualResetEventSlim Gate { get; } = new(false);

        public ValueTask<bool> IsSpamAsync(FormSpamCheckContext context, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            Gate.Wait();
            return ValueTask.FromResult(true);
        }
    }

    private sealed class Endless(int chunk) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            Array.Fill(buffer, (byte)' ', offset, Math.Min(count, chunk));
            return Math.Min(count, chunk);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
