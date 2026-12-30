using System.Net;
using System.Text.Json.Nodes;
using Aronia.Forms;
using Aronia.FormsModel;
using Aronia.Hosting;
using Aronia.Reading;
using Aronia.Schema;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests.Forms;

/// <summary>
/// The website and CMS read the form as typed values, and the publish checks point at the field the editor must fix.
/// </summary>
public sealed class FormsPackageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class SiteCodeInputCheck : IFormInputCheck
    {
        public LocalizedText? Check(IFormInput input, string? answer) =>
            input is SiteCodeInput { Prefix: { Length: > 0 } prefix } && !string.IsNullOrEmpty(answer)
                && !answer.StartsWith(prefix, StringComparison.Ordinal)
                ? new LocalizedText($"The code must start with {prefix}.", $"Koden må starte med {prefix}.")
                : null;
    }

    private static Task<AroniaTestHost> StartAsync(Action<AroniaBuilder>? more = null) =>
        AroniaTestHost.StartAsync<FormsTestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddForms();
            more?.Invoke(cms);
        });

    private static JsonObject Option(string key, string label) => new()
    {
        ["key"] = key,
        ["type"] = "formOption",
        ["fields"] = new JsonObject { ["label"] = label },
    };

    private static JsonObject Input(string key, string type, JsonObject fields) =>
        new() { ["key"] = key, ["type"] = type, ["fields"] = fields };

    private static JsonObject TextInput(string type, string label, string? name = null, bool required = false,
        int? minLength = null, int? maxLength = null, string? helpText = null)
    {
        var fields = new JsonObject
        {
            ["label"] = label,
            ["helpText"] = helpText,
            ["required"] = required,
            ["name"] = name,
            ["minLength"] = minLength,
            ["maxLength"] = maxLength,
        };
        return Input(type, type, fields);
    }

    private static JsonArray Choices(string prefix, string first, string second) =>
        new(Option($"{prefix}-a", first), Option($"{prefix}-b", second));

    private static JsonObject FormFields(string language, bool all = true)
    {
        var nb = language == "nb";
        string T(string en, string norwegian) => nb ? norwegian : en;
        var inputs = new JsonArray(
            Input("intro", "formRichTextInput", new JsonObject
            {
                ["text"] = new JsonObject { ["$markdown"] = T("Write to us.", "Skriv til oss.") },
            }),
            Input("name", "formShortTextInput", new JsonObject
            {
                ["label"] = T("Name", "Navn"), ["helpText"] = T("Your name", "Navnet ditt"),
                ["required"] = true, ["name"] = "name", ["minLength"] = 2, ["maxLength"] = 80,
            }),
            Input("message", "formLongTextInput", new JsonObject
            {
                ["label"] = T("Message", "Melding"), ["required"] = true, ["name"] = "message",
            }),
            Input("email", "formEmailInput", new JsonObject
            {
                ["label"] = T("Email", "E-post"), ["required"] = true, ["name"] = "email",
            }),
            Input("phone", "formPhoneInput", new JsonObject
            {
                ["label"] = T("Phone", "Telefon"), ["required"] = false, ["name"] = "phone",
            }),
            Input("count", "formNumberInput", new JsonObject
            {
                ["label"] = T("Count", "Antall"), ["required"] = false, ["name"] = "count", ["min"] = 1, ["max"] = 10,
            }),
            Input("when", "formDateInput", new JsonObject
            {
                ["label"] = T("When", "Når"), ["required"] = false, ["name"] = "when",
                ["min"] = "2026-01-01", ["max"] = "2026-12-31",
            }),
            Input("topic", "formChoiceInput", new JsonObject
            {
                ["label"] = T("Topic", "Tema"), ["required"] = true, ["name"] = "topic",
                ["options"] = new JsonArray(Option("topic-a", T("General", "Generelt")), Option("topic-b", T("Help", "Hjelp"))),
            }),
            Input("topics", "formMultipleChoiceInput", new JsonObject
            {
                ["label"] = T("Topics", "Temaer"), ["required"] = false, ["name"] = "topics",
                ["minChoices"] = 1, ["maxChoices"] = 2,
                ["options"] = new JsonArray(Option("topics-a", T("General", "Generelt")), Option("topics-b", T("Help", "Hjelp"))),
            }),
            Input("agree", "formCheckboxInput", new JsonObject
            {
                ["label"] = T("I agree", "Jeg samtykker"), ["required"] = true, ["name"] = "agree",
            }));
        if (!all)
        {
            inputs = new JsonArray(inputs[1]!.DeepClone());
        }
        return new JsonObject
        {
            ["title"] = T("Contact us", "Kontakt oss"),
            ["submitText"] = T("Send", "Send"),
            ["successMessage"] = T("Thank you for your message.", "Takk for meldingen."),
            ["retentionDays"] = 14,
            ["inputs"] = inputs,
        };
    }

    private static JsonObject CreateBody(JsonObject fields, string locale = "en", string? extra = null)
    {
        var body = new JsonObject
        {
            ["type"] = "form",
            ["site"] = "main",
            ["locale"] = locale,
            ["target"] = "shared",
            ["fields"] = fields,
        };
        return body;
    }

    private static async Task<string> CreateFormAsync(AroniaTestHost host, JsonObject fields, string locale = "en")
    {
        var created = (await host.Authoring.PostJson("entries", CreateBody(fields, locale))).Expect(HttpStatusCode.Created);
        return (string)created.Json["entry"]!["id"]!;
    }

    private static async Task<string> CreatePageAsync(AroniaTestHost host, string slug, string heading, string? form = null)
    {
        var fields = new JsonObject { ["slug"] = slug, ["heading"] = heading };
        if (form is not null)
        {
            fields["form"] = form;
        }
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "formPage",
            ["site"] = "main",
            ["locale"] = "en",
            ["target"] = "shared",
            ["fields"] = fields,
        })).Expect(HttpStatusCode.Created);
        return (string)created.Json["entry"]!["id"]!;
    }

    private static Task<Reply> PatchFormAsync(AroniaTestHost host, string id, string locale, JsonObject set, string? changeset = null)
    {
        var body = new JsonObject { ["locale"] = locale, ["set"] = set };
        if (changeset is null)
        {
            body["target"] = "shared";
        }
        else
        {
            body["changeset"] = changeset;
        }
        return host.Authoring.PatchJson($"entries/{id}", body);
    }

    private static Task<Reply> PublishAsync(AroniaTestHost host, string id, JsonObject? body = null) =>
        host.Authoring.PostJson($"entries/{id}/publish", body ?? new JsonObject());

    private static Task<Reply> AddLocaleAsync(AroniaTestHost host, string id, string locale, JsonObject fields)
    {
        // An invariant field is written on the entry, not on a variant.
        var variant = (JsonObject)fields.DeepClone();
        variant.Remove("retentionDays");
        return host.Authoring.PostJson($"entries/{id}/locales", new JsonObject
        {
            ["locale"] = locale,
            ["target"] = "shared",
            ["fields"] = variant,
        });
    }

    private static JsonObject InputAt(JsonNode fields, string key) =>
        fields["inputs"]!.AsArray().OfType<JsonObject>().Single(input => (string?)input["key"] == key);

    private static JsonObject FieldsOf(JsonNode input) => input["fields"]!.AsObject();

    private static void AssertCheck(JsonObject problem, string pointer, string enTitle, string nbTitle, string? locale = null)
    {
        Assert.Equal("validation", (string?)problem["code"]);
        Assert.Equal("checkFailed", (string?)problem["reason"]);
        var error = Assert.Single(problem["errors"]!.AsArray())!.AsObject();
        Assert.Equal(pointer, (string?)error["pointer"]);
        Assert.Equal("checkFailed", (string?)error["code"]);
        Assert.Equal(locale, (string?)error["locale"]);
        Assert.Equal(enTitle, (string?)error["title"]!["en"]);
        Assert.Equal(nbTitle, (string?)error["title"]!["nb"]);
        Assert.False(string.IsNullOrWhiteSpace((string?)error["hint"]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_forms_model_marks_required_texts_matched_lists_and_invariant_settings(bool typed)
    {
        var schema = ContentSchema.From(FormsTestModel.Model);
        var form = schema.FindType("form")!;
        Assert.True(form.Manifest.Localized);
        var inputs = form.FindField("inputs")!;
        Assert.True(inputs.Matched);
        Assert.True(inputs.Localized);
        Assert.Equal(
            ["formCheckboxInput", "formChoiceInput", "formDateInput", "formEmailInput", "formLongTextInput",
                "formMultipleChoiceInput", "formNumberInput", "formPhoneInput", "formRichTextInput", "formShortTextInput", "siteCodeInput"],
            inputs.Components.Order(StringComparer.Ordinal));
        Assert.True(form.FindField("title")!.Required);
        Assert.True(form.FindField("submitText")!.Required);
        Assert.True(form.FindField("successMessage")!.Required);
        Assert.False(form.FindField("retentionDays")!.Localized);
        Assert.False(form.FindField("successPage")!.Required);

        foreach (var type in new[] { "formShortTextInput", "formLongTextInput", "formEmailInput", "formPhoneInput", "formChoiceInput", "formMultipleChoiceInput", "formCheckboxInput" })
        {
            var label = schema.FindType(type)!.FindField("label")!;
            Assert.True(label.Required, $"{type}.label");
            Assert.True(label.MatchedInvariant == false, $"{type}.label is per language");
        }
        foreach (var type in new[] { "formShortTextInput", "formLongTextInput", "formEmailInput", "formPhoneInput", "formNumberInput", "formDateInput", "formChoiceInput", "formMultipleChoiceInput", "formCheckboxInput" })
        {
            Assert.False(schema.FindType(type)!.FindField("required")!.Localized, $"{type}.required");
            Assert.False(schema.FindType(type)!.FindField("name")!.Localized, $"{type}.name");
        }
        Assert.True(schema.FindType("formOption")!.FindField("label")!.Required);
        Assert.True(schema.FindType("formRichTextInput")!.FindField("text")!.Required);
        Assert.False(schema.FindType("formRichTextInput")!.FindField("text")!.MatchedInvariant);
        Assert.True(schema.FindType("formPage")!.FindField("form")!.RequiresTargetLanguage);

        var labels = JsonNode.Parse(FormsTestModel.Model.ManifestJson)!["labels"]!;
        Assert.Equal("Form", (string?)labels["en"]!["form"]);
        Assert.Equal("Skjema", (string?)labels["nb"]!["form"]);
        Assert.Equal("Name for integrations", (string?)labels["en"]!["formEmailInput.name"]);
        Assert.Equal("Navn for integrasjoner", (string?)labels["nb"]!["formEmailInput.name"]);

        if (!typed)
        {
            return;
        }

        await using var host = await StartAsync();
        var id = await CreateFormAsync(host, FormFields("en"));
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
        var reader = await host.Services.GetRequiredService<SiteReaders>().OpenAsync(new ReadRequest { Site = "main", Locale = "en" }, cancellationToken: Ct);
        var read = (await reader.EntryAsync<FormEntry>(Guid.Parse(id), cancellationToken: Ct))!;
        Assert.Equal("Contact us", read.Entry.Title);
        Assert.Equal(10, read.Entry.Inputs.Count);
        Assert.IsType<RichTextInput>(read.Entry.Inputs[0].Value);
        var name = Assert.IsType<ShortTextInput>(read.Entry.Inputs[1].Value);
        Assert.Equal(("Name", true, 2, 80), (name.Label, name.Required, name.MinLength, name.MaxLength));
        var topic = Assert.IsType<ChoiceInput>(read.Entry.Inputs[7].Value);
        Assert.Equal(["topic-a", "topic-b"], topic.Options.Select(o => o.Key));
    }

    [Fact]
    public async Task Creates_edits_and_publishes_a_form_in_one_language()
    {
        await using var host = await StartAsync();
        var id = await CreateFormAsync(host, FormFields("en"));

        var created = (await host.Authoring.GetJson($"entries/{id}?locale=en")).Expect(HttpStatusCode.OK).Json;
        var inputs = created["fields"]!["inputs"]!.AsArray();
        Assert.Equal(10, inputs.Count);
        Assert.Equal(["formRichTextInput", "formShortTextInput", "formLongTextInput", "formEmailInput", "formPhoneInput",
            "formNumberInput", "formDateInput", "formChoiceInput", "formMultipleChoiceInput", "formCheckboxInput"],
            inputs.Select(i => (string?)i!["type"]));
        Assert.Equal(("Name", "name", true), ((string?)FieldsOf(InputAt(created["fields"]!, "name"))["label"],
            (string?)FieldsOf(InputAt(created["fields"]!, "name"))["name"], (bool?)FieldsOf(InputAt(created["fields"]!, "name"))["required"]));
        Assert.Equal("Phone", (string?)FieldsOf(InputAt(created["fields"]!, "phone"))["label"]);
        Assert.False((bool?)FieldsOf(InputAt(created["fields"]!, "phone"))["required"]);
        Assert.Equal(14, (int?)created["fields"]!["retentionDays"]);
        Assert.Equal("Write to us.", (string?)FieldsOf(InputAt(created["fields"]!, "intro"))["text"]!["content"]![0]!["content"]![0]!["text"]);

        await PublishAsync(host, id);
        var published = (await host.Query.GetJson($"entries/{id}?site=main&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal("Contact us", (string?)published["title"]);
        Assert.Equal("Send", (string?)published["submitText"]);
        Assert.Equal("Thank you for your message.", (string?)published["successMessage"]);
        Assert.Equal(14, (int?)published["retentionDays"]);
        Assert.Equal(10, published["inputs"]!.AsArray().Count);
        Assert.Equal("General", (string?)FieldsOf(InputAt(published, "topic"))["options"]![0]!["fields"]!["label"]);

        var edit = await PatchFormAsync(host, id, "en", new JsonObject
        {
            ["title"] = "Contact us now",
            ["submitText"] = "Send it",
            ["inputs[k:name].label"] = "Your full name",
            ["inputs[k:name].maxLength"] = 40,
        });
        edit.Expect(HttpStatusCode.OK);
        var editedDraft = (await host.Authoring.GetJson($"entries/{id}?locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Contact us now", (string?)editedDraft["fields"]!["title"]);
        Assert.Equal(("Your full name", 40), ((string?)FieldsOf(InputAt(editedDraft["fields"]!, "name"))["label"],
            (int?)FieldsOf(InputAt(editedDraft["fields"]!, "name"))["maxLength"]));

        await PublishAsync(host, id);
        var edited = (await host.Query.GetJson($"entries/{id}?site=main&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal(("Contact us now", "Send it", "Your full name"),
            ((string?)edited["title"], (string?)edited["submitText"], (string?)FieldsOf(InputAt(edited, "name"))["label"]));
    }

    [Fact]
    public async Task Creates_edits_and_publishes_a_form_in_two_languages()
    {
        await using var host = await StartAsync();
        var id = await CreateFormAsync(host, FormFields("en"));
        (await AddLocaleAsync(host, id, "nb", FormFields("nb"))).Expect(HttpStatusCode.Created);

        await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("en", "nb") });
        var en = (await host.Query.GetJson($"entries/{id}?site=main&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!;
        var nb = (await host.Query.GetJson($"entries/{id}?site=main&locale=nb")).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal(("Contact us", "Kontakt oss"), ((string?)en["title"], (string?)nb["title"]));
        Assert.Equal(("Name", "Navn"), ((string?)FieldsOf(InputAt(en, "name"))["label"], (string?)FieldsOf(InputAt(nb, "name"))["label"]));
        Assert.Equal(("General", "Generelt"),
            ((string?)FieldsOf(InputAt(en, "topic"))["options"]![0]!["fields"]!["label"],
             (string?)FieldsOf(InputAt(nb, "topic"))["options"]![0]!["fields"]!["label"]));
        Assert.Equal(("name", "name", true), ((string?)FieldsOf(InputAt(en, "name"))["name"],
            (string?)FieldsOf(InputAt(nb, "name"))["name"], (bool?)FieldsOf(InputAt(en, "name"))["required"]));
        Assert.Equal(14, (int?)nb["retentionDays"]);

        // Editing an English label keeps Norwegian's own label, and an invariant setting changes in both.
        (await PatchFormAsync(host, id, "en", new JsonObject
        {
            ["inputs[k:name].label"] = "Your full name",
            ["inputs[k:name].maxLength"] = 40,
        })).Expect(HttpStatusCode.OK);
        var nbDraft = (await host.Authoring.GetJson($"entries/{id}?locale=nb")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Navn", (string?)FieldsOf(InputAt(nbDraft["fields"]!, "name"))["label"]);
        Assert.Equal(40, (int?)FieldsOf(InputAt(nbDraft["fields"]!, "name"))["maxLength"]);

        // Changing the invariant name changes it in both languages.
        (await PatchFormAsync(host, id, "en", new JsonObject { ["inputs[k:name].name"] = "fullName" })).Expect(HttpStatusCode.OK);
        var nbAfterName = (await host.Authoring.GetJson($"entries/{id}?locale=nb")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("fullName", (string?)FieldsOf(InputAt(nbAfterName["fields"]!, "name"))["name"]);

        await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("en", "nb") });
        var publishedEn = (await host.Query.GetJson($"entries/{id}?site=main&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!;
        var publishedNb = (await host.Query.GetJson($"entries/{id}?site=main&locale=nb")).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal(("Your full name", "Navn"), ((string?)FieldsOf(InputAt(publishedEn, "name"))["label"], (string?)FieldsOf(InputAt(publishedNb, "name"))["label"]));
        Assert.Equal(("fullName", "fullName"), ((string?)FieldsOf(InputAt(publishedEn, "name"))["name"], (string?)FieldsOf(InputAt(publishedNb, "name"))["name"]));
        Assert.Equal((40, 40), ((int?)FieldsOf(InputAt(publishedEn, "name"))["maxLength"], (int?)FieldsOf(InputAt(publishedNb, "name"))["maxLength"]));
    }

    [Fact]
    public async Task Publishing_a_form_reports_each_input_check_at_its_field()
    {
        await using var host = await StartAsync();
        async Task<JsonObject> Refused(string fieldsType, JsonObject fields)
        {
            var id = await CreateFormAsync(host, fields);
            return (await PublishAsync(host, id)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "checkFailed");
        }

        JsonObject WithOne(JsonObject input) => new()
        {
            ["title"] = "Form", ["submitText"] = "Send", ["successMessage"] = "Thanks",
            ["inputs"] = new JsonArray(input),
        };

        var duplicate = await Refused("duplicate", new JsonObject
        {
            ["title"] = "Form", ["submitText"] = "Send", ["successMessage"] = "Thanks",
            ["inputs"] = new JsonArray(
                Input("a", "formShortTextInput", new JsonObject { ["label"] = "A", ["name"] = "contact" }),
                Input("b", "formShortTextInput", new JsonObject { ["label"] = "B", ["name"] = "contact" })),
        });
        AssertCheck(duplicate, "/fields/inputs/1/fields/name",
            "Each input's name for integrations must be unique", "Hvert inndatas navn for integrasjoner må være unikt");
        Assert.Contains("contact", (string?)duplicate["detail"], StringComparison.Ordinal);

        var lengths = await Refused("lengths", WithOne(Input("text", "formShortTextInput", new JsonObject
        {
            ["label"] = "Name", ["minLength"] = 10, ["maxLength"] = 5,
        })));
        AssertCheck(lengths, "/fields/inputs/0/fields/minLength",
            "The shortest length is longer than the longest", "Den korteste lengden er lengre enn den lengste");

        var number = await Refused("number", WithOne(Input("number", "formNumberInput", new JsonObject
        {
            ["label"] = "Count", ["min"] = 10, ["max"] = 5,
        })));
        AssertCheck(number, "/fields/inputs/0/fields/min",
            "The smallest value is above the largest", "Den minste verdien er høyere enn den største");

        var date = await Refused("date", WithOne(Input("date", "formDateInput", new JsonObject
        {
            ["label"] = "Date", ["min"] = "2026-12-31", ["max"] = "2026-01-01",
        })));
        AssertCheck(date, "/fields/inputs/0/fields/min",
            "The earliest date is after the latest", "Den tidligste datoen er etter den seneste");

        var noOptions = await Refused("options", WithOne(Input("choice", "formChoiceInput", new JsonObject { ["label"] = "Pick" })));
        AssertCheck(noOptions, "/fields/inputs/0/fields/options",
            "A choice needs at least one option", "Et valg trenger minst ett alternativ", "en");

        var choices = await Refused("choices", WithOne(Input("choices", "formMultipleChoiceInput", new JsonObject
        {
            ["label"] = "Pick some", ["minChoices"] = 2, ["maxChoices"] = 1,
            ["options"] = Choices("choices", "A", "B"),
        })));
        AssertCheck(choices, "/fields/inputs/0/fields/minChoices",
            "The fewest choices is more than the most", "Det minste antallet valg er mer enn det største");

        var tooMany = await Refused("tooMany", WithOne(Input("choices", "formMultipleChoiceInput", new JsonObject
        {
            ["label"] = "Pick some", ["maxChoices"] = 3, ["options"] = Choices("choices", "A", "B"),
        })));
        AssertCheck(tooMany, "/fields/inputs/0/fields/maxChoices",
            "The most choices is more than the options", "Det største antallet valg er mer enn antallet alternativer");
    }

    [Fact]
    public async Task Publishing_a_form_refuses_an_empty_form_a_blank_text_and_a_bad_retention()
    {
        await using var host = await StartAsync();
        async Task<JsonObject> Refused(JsonObject fields)
        {
            var id = await CreateFormAsync(host, fields);
            return (await PublishAsync(host, id)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "checkFailed");
        }

        var empty = await Refused(new JsonObject
        {
            ["title"] = "Form", ["submitText"] = "Send", ["successMessage"] = "Thanks", ["inputs"] = new JsonArray(),
        });
        AssertCheck(empty, "/fields/inputs", "The form needs at least one input", "Skjemaet trenger minst én inndata", "en");

        var blankLabel = await Refused(new JsonObject
        {
            ["title"] = "Form", ["submitText"] = "Send", ["successMessage"] = "Thanks",
            ["inputs"] = new JsonArray(Input("text", "formShortTextInput", new JsonObject { ["label"] = "   " })),
        });
        AssertCheck(blankLabel, "/fields/inputs/0/fields/label", "The input's label is required", "Inndataens etikett er obligatorisk", "en");

        var blankRichText = await Refused(new JsonObject
        {
            ["title"] = "Form", ["submitText"] = "Send", ["successMessage"] = "Thanks",
            ["inputs"] = new JsonArray(Input("intro", "formRichTextInput", new JsonObject
            {
                ["text"] = new JsonObject
                {
                    ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
                    ["content"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "paragraph",
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "   " }),
                    }),
                },
            })),
        });
        AssertCheck(blankRichText, "/fields/inputs/0/fields/text", "The rich text is empty", "Rikteksten er tom", "en");

        var retention = await Refused(new JsonObject
        {
            ["title"] = "Form", ["submitText"] = "Send", ["successMessage"] = "Thanks", ["retentionDays"] = 0,
            ["inputs"] = new JsonArray(Input("text", "formShortTextInput", new JsonObject { ["label"] = "Name" })),
        });
        AssertCheck(retention, "/fields/retentionDays", "Days to keep submissions must be at least 1", "Dager innsendinger beholdes må være minst 1");
    }

    [Fact]
    public async Task A_page_refers_to_a_form_optionally_and_requires_the_forms_language()
    {
        await using var host = await StartAsync();
        var form = await CreateFormAsync(host, FormFields("en", all: false));

        // The form is not live, and the page publishes: the reference is optional.
        var page = await CreatePageAsync(host, "contact", "Contact", form);
        (await PublishAsync(host, page)).Expect(HttpStatusCode.OK);
        var draft = (await host.Authoring.GetJson($"entries/{page}?locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(form, (string?)draft["fields"]!["form"]!["id"]);

        // The page in Norwegian needs the form's Norwegian variant, which needn't be live.
        (await AddLocaleAsync(host, page, "nb", new JsonObject { ["slug"] = "kontakt", ["heading"] = "Kontakt", ["form"] = form }))
            .Expect(HttpStatusCode.Created);
        var refused = (await PublishAsync(host, page, new JsonObject { ["locales"] = new JsonArray("nb") }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "targetLanguageMissing");
        var error = Assert.Single(refused["errors"]!.AsArray())!.AsObject();
        Assert.Equal("/fields/form", (string?)error["pointer"]);
        Assert.Equal(form, (string?)error["target"]);
        Assert.Equal("nb", (string?)error["locale"]);

        (await AddLocaleAsync(host, form, "nb", FormFields("nb", all: false))).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, page, new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        var publishedNb = (await host.Query.GetJson($"entries/{page}?site=main&locale=nb")).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal("Kontakt", (string?)publishedNb["heading"]);
    }

    [Fact]
    public async Task A_site_adds_its_own_input_and_its_check_runs()
    {
        await using var host = await StartAsync(cms => cms.AddFormInputCheck<SiteCodeInputCheck>());
        var fields = new JsonObject
        {
            ["title"] = "Sign up", ["submitText"] = "Send", ["successMessage"] = "Thanks",
            ["inputs"] = new JsonArray(Input("code", "siteCodeInput", new JsonObject
            {
                ["label"] = "Your code",
                ["helpText"] = "From your invitation.",
                ["required"] = true,
                ["name"] = "code",
                ["prefix"] = "AB",
            })),
        };
        var id = await CreateFormAsync(host, fields);
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);

        var published = (await host.Query.GetJson($"entries/{id}?site=main&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!;
        var input = InputAt(published, "code");
        Assert.Equal("siteCodeInput", (string?)input["type"]);
        Assert.Equal(("Your code", "code", true, "AB"), ((string?)input["fields"]!["label"],
            (string?)input["fields"]!["name"], (bool?)input["fields"]!["required"], (string?)input["fields"]!["prefix"]));

        using var scope = host.Services.CreateScope();
        var checker = scope.ServiceProvider.GetRequiredService<FormInputChecker>();
        var own = new SiteCodeInput { Label = "Your code", Required = true, Name = "code", Prefix = "AB" };
        Assert.Equal("This field is required.", checker.Check(own, "   ")?.En);
        Assert.Equal("The code must start with AB.", checker.Check(own, "CD-12")?.En);
        Assert.Equal("Koden må starte med AB.", checker.Check(own, "CD-12")?.Nb);
        Assert.Equal("Koden må starte med AB.", checker.CheckMessage(own, "CD-12", "nb"));
        Assert.Null(checker.Check(own, "AB-12"));
    }
}
