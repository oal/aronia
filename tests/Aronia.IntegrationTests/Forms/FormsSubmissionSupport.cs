using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Aronia.Forms;
using Aronia.FormsModel;
using Aronia.Hosting;
using Aronia.Operations;
using Aronia.Operations.Tokens;
using Aronia.Schema;
using Aronia.Testing;

namespace Aronia.IntegrationTests.Forms;

/// <summary>Hosts, forms and requests for the submission endpoint's tests, on each storage the run selects.</summary>
internal static class FormsSubmissions
{
    public const string Path = "api/authoring/v1/forms/submit";

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static Task<AroniaTestHost> StartAsync(Dictionary<string, string?>? extra = null, Action<AroniaBuilder>? configure = null,
        Action<FormsOptions>? forms = null, ILoggerProvider? logs = null, DateTimeOffset? start = null)
    {
        var configuration = new Dictionary<string, string?>
        {
            ["Aronia:Sites:main:Origin"] = "https://www.example.com",
            ["Aronia:Sites:other:Origin"] = "https://other.example.com",
        };
        foreach (var (key, value) in extra ?? [])
        {
            configuration[key] = value;
        }
        return AroniaTestHost.StartAsync<FormsTestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<OtherSite>();
            if (logs is not null)
            {
                cms.Services.AddSingleton(logs);
            }
            configure?.Invoke(cms);
            cms.AddForms(forms);
        }, start, configuration);
    }

    public static async Task<string> TokenAsync(AroniaTestHost host, params string[] scopes)
    {
        var asked = scopes.Length == 0 ? new[] { Scopes.FormsSubmit } : scopes;
        return (await host.ExecuteAsync(new CreateToken { Name = "site", Kind = TokenKinds.Service, Scopes = asked })).Secret!;
    }

    public static HttpClient Root(AroniaTestHost host) => new(host.CreateHandler()) { BaseAddress = new Uri(host.Query.BaseAddress!, "/") };

    public static async Task<Reply> SubmitAsync(HttpClient root, string? token, JsonObject body, Action<HttpRequestMessage>? configure = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Path);
        if (token is not null)
        {
            request.Headers.Authorization = new("Bearer", token);
        }
        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        configure?.Invoke(request);
        var response = await root.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        return new Reply(response.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text), response);
    }

    public static JsonObject Input(string key, string type, JsonObject fields) =>
        new() { ["key"] = key, ["type"] = type, ["fields"] = fields };

    public static JsonObject ShortText(string label, bool required = false, string? name = null, int? maxLength = null) =>
        Input("name", "formShortTextInput", new JsonObject
        {
            ["label"] = label, ["required"] = required, ["name"] = name, ["maxLength"] = maxLength,
        });

    public static JsonObject Email(string label = "Email", bool required = true, string? name = "email") =>
        Input("email", "formEmailInput", new JsonObject { ["label"] = label, ["required"] = required, ["name"] = name });

    public static JsonObject LongText(string label = "Message", bool required = true, string? name = "message") =>
        Input("message", "formLongTextInput", new JsonObject { ["label"] = label, ["required"] = required, ["name"] = name });

    public static JsonObject Option(string key, string label) => new()
    {
        ["key"] = key,
        ["type"] = "formOption",
        ["fields"] = new JsonObject { ["label"] = label },
    };

    public static JsonObject Choice(string key, string label, JsonArray options, bool required = false, string? name = null) =>
        Input(key, "formChoiceInput", new JsonObject
        {
            ["label"] = label, ["required"] = required, ["name"] = name, ["options"] = options,
        });

    public static JsonObject MultipleChoice(string key, string label, JsonArray options, bool required = false, string? name = null) =>
        Input(key, "formMultipleChoiceInput", new JsonObject
        {
            ["label"] = label, ["required"] = required, ["name"] = name, ["options"] = options,
        });

    public static JsonObject Checkbox(string key, string label, bool required = false, string? name = null) =>
        Input(key, "formCheckboxInput", new JsonObject { ["label"] = label, ["required"] = required, ["name"] = name });

    public static JsonArray DefaultInputs() =>
    [
        ShortText("Name", required: true, name: "name"),
        Email(),
    ];

    public static JsonObject FormFields(JsonArray? inputs = null, int? retentionDays = null, string title = "Contact us",
        string? successMessage = "Thank you for your message.", string? successPage = null)
    {
        var fields = new JsonObject
        {
            ["title"] = title,
            ["submitText"] = "Send",
            ["inputs"] = inputs?.DeepClone() ?? DefaultInputs(),
        };
        if (successMessage is not null)
        {
            fields["successMessage"] = successMessage;
        }
        if (retentionDays is not null)
        {
            fields["retentionDays"] = retentionDays;
        }
        if (successPage is not null)
        {
            fields["successPage"] = successPage;
        }
        return fields;
    }

    public static async Task<string> CreateFormAsync(AroniaTestHost host, JsonArray? inputs = null, int? retentionDays = null, bool publish = true,
        string site = "main", string locale = "en", string title = "Contact us", string? successMessage = "Thank you for your message.", string? successPage = null)
    {
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "form",
            ["site"] = site,
            ["locale"] = locale,
            ["target"] = "shared",
            ["fields"] = FormFields(inputs, retentionDays, title, successMessage, successPage),
        })).Expect(HttpStatusCode.Created);
        var id = (string)created.Json["entry"]!["id"]!;
        if (publish)
        {
            (await host.Authoring.PostJson($"entries/{id}/publish", new JsonObject { ["locales"] = new JsonArray(locale) })).Expect(HttpStatusCode.OK);
        }
        return id;
    }

    public static async Task<string> CreatePageAsync(AroniaTestHost host, string slug, string locale = "en", string site = "main", string? parent = null, bool publish = true)
    {
        var body = new JsonObject
        {
            ["type"] = "formPage",
            ["site"] = site,
            ["locale"] = locale,
            ["target"] = "shared",
            ["fields"] = new JsonObject { ["slug"] = slug, ["heading"] = "Page " + slug },
        };
        if (parent is not null)
        {
            body["parent"] = parent;
        }
        var created = (await host.Authoring.PostJson("entries", body)).Expect(HttpStatusCode.Created);
        var id = (string)created.Json["entry"]!["id"]!;
        if (publish)
        {
            (await host.Authoring.PostJson($"entries/{id}/publish", new JsonObject { ["locales"] = new JsonArray(locale) })).Expect(HttpStatusCode.OK);
        }
        return id;
    }

    public static async Task PublishFormAsync(AroniaTestHost host, string form, params string[] locales) =>
        (await host.Authoring.PostJson($"entries/{form}/publish", new JsonObject
        {
            ["locales"] = new JsonArray([.. (locales.Length == 0 ? ["en"] : locales).Select(l => (JsonNode)l)]),
        })).Expect(HttpStatusCode.OK);

    public static JsonObject Submission(Guid id, string form, JsonObject answers, string site = "main", string locale = "en",
        string page = "/contact", string? hidden = null, string? previewToken = null)
    {
        var body = new JsonObject
        {
            ["id"] = id.ToString(),
            ["form"] = form,
            ["site"] = site,
            ["locale"] = locale,
            ["page"] = page,
            ["answers"] = answers.DeepClone(),
        };
        if (hidden is not null)
        {
            body["hidden"] = hidden;
        }
        if (previewToken is not null)
        {
            body["previewToken"] = previewToken;
        }
        return body;
    }

    public static JsonObject GoodAnswers(string name = "Ada", string email = "ada@example.com") => new()
    {
        ["name"] = name,
        ["email"] = email,
    };

    public static void ExpectSent(Reply reply, string message = "Thank you for your message.", string? page = null)
    {
        reply.Expect(HttpStatusCode.OK);
        Assert.Equal("sent", (string?)reply.Json["status"]);
        Assert.Equal(message, (string?)reply.Json["successMessage"]);
        Assert.Equal(page, (string?)reply.Json["successPage"]);
    }

    public static void ExpectProblems(Reply reply, params (string Key, string Message)[] expected)
    {
        reply.Expect(HttpStatusCode.UnprocessableEntity);
        Assert.Equal("problems", (string?)reply.Json["status"]);
        var problems = reply.Json["problems"]!.AsObject();
        Assert.Equal(expected.Length, problems.Count);
        foreach (var (key, message) in expected)
        {
            Assert.Equal(message, (string?)problems[key]);
        }
    }

    public static void ExpectUnavailable(Reply reply)
    {
        reply.Expect(HttpStatusCode.NotFound);
        Assert.Equal("""{"status":"unavailable"}""", reply.Body?.ToJsonString());
    }
}

/// <summary>Captures warning and error logs, and any message written to them.</summary>
internal sealed class SubmissionLogs : ILoggerProvider, ILogger
{
    public System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = new();

    public ILogger CreateLogger(string categoryName) => this;

    public void Dispose()
    {
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Lines.Enqueue(formatter(state, exception) + (exception is null ? "" : " " + exception));
}
