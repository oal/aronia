using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Aronia.Content;
using Aronia.Json;
using Aronia.Hosting;
using Aronia.Media.NetVips;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Operations.Tokens;
using Aronia.Problems;
using Aronia.Storage;
using Aronia.Sync;
using Aronia.TestStorage;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>What the publish checks of a test host saw and how they behave.</summary>
public sealed class CheckProbe
{
    public ConcurrentQueue<(Guid Entry, string? Locale)> Calls { get; } = new();

    public ConcurrentQueue<string> Ran { get; } = new();

    /// <summary>When set, the checks throw it.</summary>
    public Exception? Throw { get; set; }

    /// <summary>When true, the checks reject the entry with a problem at a field.</summary>
    public bool Reject { get; set; }

    /// <summary>When set, the checks return a problem at this pointer.</summary>
    public string? Pointer { get; set; }

    public int ScopeDependenciesCreated { get; set; }

    public int ScopeDependenciesDisposed { get; set; }

    public int Enumerated { get; set; }

    /// <summary>When set, a check calls it with the cancellation token it was given.</summary>
    public Action<CancellationToken>? OnValidate { get; set; }

    /// <summary>When set, the many-problems check calls it after each problem it yields.</summary>
    public Action? AfterYield { get; set; }

    /// <summary>When set, the scoped dependency throws it when disposed.</summary>
    public Exception? DisposeError { get; set; }

    public void Reset()
    {
        Throw = null;
        Reject = false;
        Pointer = null;
        Calls.Clear();
        Ran.Clear();
        ScopeDependenciesCreated = 0;
        ScopeDependenciesDisposed = 0;
        Enumerated = 0;
        OnValidate = null;
        AfterYield = null;
        DisposeError = null;
    }
}

/// <summary>A package-like module's check for a form: each input's integration name is unique in the form.</summary>
public sealed class FormInputNameCheck(CheckProbe probe) : IValidator<Form>
{
    public IEnumerable<ValidationProblem> Validate(Form value, ValidationContext context, CancellationToken cancellationToken)
    {
        probe.Calls.Enqueue((context.EntryId, context.Locale));
        probe.Ran.Enqueue("form-input-name");
        probe.OnValidate?.Invoke(cancellationToken);
        if (probe.Throw is { } error)
        {
            throw error;
        }
        if (probe.Reject)
        {
            yield return new ValidationProblem("/fields/title", new LocalizedText("The form check rejected the form", "Skjemakontrollen avviste skjemaet"))
            {
                Detail = "The probe asks the form check to reject the form.",
                Hint = "Turn the probe off, then publish again.",
            };
            yield break;
        }
        if (probe.Pointer is { } pointer)
        {
            yield return new ValidationProblem(pointer, new LocalizedText("The pointer check reported a problem", "Pekekontrollen rapporterte et problem"));
            yield break;
        }
        var firstByName = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < value.Inputs.Count; i++)
        {
            if (value.Inputs[i].Value is not FormInput input || string.IsNullOrEmpty(input.Name))
            {
                continue;
            }
            if (firstByName.TryGetValue(input.Name, out var first))
            {
                yield return new ValidationProblem($"/fields/inputs/{i}/fields/name", new LocalizedText("Each input's name must be unique", "Hvert inndatanavn må være unikt"))
                {
                    Detail = $"'{input.Name}' is used more than once (first at input {first}).",
                    Hint = "Give each input its own name, or leave it empty.",
                };
            }
            else
            {
                firstByName[input.Name] = i;
            }
        }
    }
}

/// <summary>A site's own check for an author: a given word is forbidden in each language's bio.</summary>
public sealed class AuthorBioCheck(CheckProbe probe) : IValidator<Author>
{
    public IEnumerable<ValidationProblem> Validate(Author value, ValidationContext context, CancellationToken cancellationToken)
    {
        probe.Calls.Enqueue((context.EntryId, context.Locale));
        probe.Ran.Enqueue("author-bio");
        if (probe.Throw is { } error)
        {
            throw error;
        }
        if (probe.Reject)
        {
            yield return new ValidationProblem("/fields/name", new LocalizedText("The author check rejected the author", "Forfatterkontrollen avviste forfatteren"))
            {
                Detail = "The probe asks the author check to reject the author.",
            };
            yield break;
        }
        if (probe.Pointer is { } pointer)
        {
            yield return new ValidationProblem(pointer, new LocalizedText("The pointer check reported a problem", "Pekekontrollen rapporterte et problem"));
            yield break;
        }
        if (value.Bio?.Contains("bad", StringComparison.OrdinalIgnoreCase) == true)
        {
            yield return new ValidationProblem("/fields/bio", new LocalizedText("The bio has a forbidden word", "Bioen har et forbudt ord"))
            {
                Detail = "Remove 'bad' from the bio.",
                Hint = "Rewrite the bio.",
            };
        }
    }
}

/// <summary>A second check for the same type, to prove every registered check of a type runs.</summary>
public sealed class AuthorNameCheck(CheckProbe probe) : IValidator<Author>
{
    public IEnumerable<ValidationProblem> Validate(Author value, ValidationContext context, CancellationToken cancellationToken)
    {
        probe.Calls.Enqueue((context.EntryId, context.Locale));
        probe.Ran.Enqueue("author-name");
        if (probe.Throw is { } error)
        {
            throw error;
        }
        if (value.Name.StartsWith("Bad", StringComparison.Ordinal))
        {
            yield return new ValidationProblem("/fields/name", new LocalizedText("The author name is not allowed", "Forfatternavnet er ikke tillatt"))
            {
                Detail = "Names starting with 'Bad' aren't allowed.",
            };
        }
    }
}

/// <summary>A site's check on a page's English-only fields: the heading may not repeat the summary.</summary>
public sealed class LandingPageCheck(CheckProbe probe) : IValidator<LandingPage>
{
    public IEnumerable<ValidationProblem> Validate(LandingPage value, ValidationContext context, CancellationToken cancellationToken)
    {
        probe.Calls.Enqueue((context.EntryId, context.Locale));
        probe.Ran.Enqueue("landing-page");
        if (probe.Throw is { } error)
        {
            throw error;
        }
        if (probe.Pointer is { } pointer)
        {
            yield return new ValidationProblem(pointer, new LocalizedText("The pointer check reported a problem", "Pekekontrollen rapporterte et problem"));
            yield break;
        }
        if (value.Summary is not null && value.Heading == value.Summary)
        {
            yield return new ValidationProblem("/fields/heading", new LocalizedText("The heading repeats the summary", "Overskriften gjentar sammendraget"))
            {
                Detail = "The heading is the same as the summary.",
                Hint = "Make the heading and the summary different.",
            };
        }
    }
}

/// <summary>A check for a note, to prove a retired field with a value the type no longer reads doesn't fail the read.</summary>
public sealed class NoteCheck(CheckProbe probe) : IValidator<Note>
{
    public IEnumerable<ValidationProblem> Validate(Note value, ValidationContext context, CancellationToken cancellationToken)
    {
        probe.Calls.Enqueue((context.EntryId, context.Locale));
        probe.Ran.Enqueue("note");
        yield break;
    }
}

/// <summary>A check for an article, to prove a retired field inside a plain object doesn't fail the read.</summary>
public sealed class ArticleCheck(CheckProbe probe) : IValidator<Article>
{
    public IEnumerable<ValidationProblem> Validate(Article value, ValidationContext context, CancellationToken cancellationToken)
    {
        probe.Calls.Enqueue((context.EntryId, context.Locale));
        probe.Ran.Enqueue("article");
        if (probe.Pointer is { } pointer)
        {
            yield return new ValidationProblem(pointer, new LocalizedText("The article check reported a problem", "Artikkelkontrollen rapporterte et problem"));
        }
    }
}

/// <summary>A check whose problem at the same invariant pointer has different text in each language.</summary>
public sealed class LocaleVaryingCheck(CheckProbe probe) : IValidator<Form>
{
    public IEnumerable<ValidationProblem> Validate(Form value, ValidationContext context, CancellationToken cancellationToken)
    {
        probe.Calls.Enqueue((context.EntryId, context.Locale));
        probe.Ran.Enqueue("locale-varying");
        yield return new ValidationProblem("/fields/inputs/0/fields/name", new LocalizedText(
            $"First language title ({context.Locale})", $"Norsk tittel ({context.Locale})"))
        {
            Detail = $"Detail in {context.Locale}.",
            Hint = $"Hint in {context.Locale}.",
        };
    }
}

/// <summary>A check that throws only for the bio it can't take.</summary>
public sealed class ThrowingBioCheck : IValidator<Author>
{
    public IEnumerable<ValidationProblem> Validate(Author value, ValidationContext context, CancellationToken cancellationToken)
    {
        if (value.Bio?.Contains("throws", StringComparison.OrdinalIgnoreCase) == true)
        {
            throw new InvalidOperationException("secret-check-throw-value");
        }
        return [];
    }
}

/// <summary>A check with two distinct problems at one invariant matched-item field.</summary>
public sealed class TwoProblemsFormCheck(CheckProbe probe) : IValidator<Form>
{
    public IEnumerable<ValidationProblem> Validate(Form value, ValidationContext context, CancellationToken cancellationToken)
    {
        probe.Calls.Enqueue((context.EntryId, context.Locale));
        probe.Ran.Enqueue("two-problems-form");
        yield return new ValidationProblem("/fields/inputs/1/fields/name", new LocalizedText("Must be unique.", "Må være unik."))
        {
            Detail = "It is used twice.",
        };
        yield return new ValidationProblem("/fields/inputs/1/fields/name", new LocalizedText("Must be lower case.", "Må være små bokstaver."));
    }
}

/// <summary>A second check with a problem at the same invariant matched-item field.</summary>
public sealed class ExtraFormNameCheck(CheckProbe probe) : IValidator<Form>
{
    public IEnumerable<ValidationProblem> Validate(Form value, ValidationContext context, CancellationToken cancellationToken)
    {
        probe.Calls.Enqueue((context.EntryId, context.Locale));
        probe.Ran.Enqueue("extra-form-name");
        yield return new ValidationProblem("/fields/inputs/1/fields/name", new LocalizedText("The name is reserved.", "Navnet er reservert."));
    }
}

/// <summary>A check with two distinct problems at one field on a type without languages.</summary>
public sealed class TwoProblemsLandingPageCheck(CheckProbe probe) : IValidator<LandingPage>
{
    public IEnumerable<ValidationProblem> Validate(LandingPage value, ValidationContext context, CancellationToken cancellationToken)
    {
        probe.Calls.Enqueue((context.EntryId, context.Locale));
        probe.Ran.Enqueue("two-problems-page");
        yield return new ValidationProblem("/fields/heading", new LocalizedText("The heading must be unique.", "Overskriften må være unik."));
        yield return new ValidationProblem("/fields/heading", new LocalizedText("The heading must be lower case.", "Overskriften må være små bokstaver."));
    }
}

/// <summary>A second check with a problem at the same heading field.</summary>
public sealed class ExtraLandingPageCheck(CheckProbe probe) : IValidator<LandingPage>
{
    public IEnumerable<ValidationProblem> Validate(LandingPage value, ValidationContext context, CancellationToken cancellationToken)
    {
        probe.Calls.Enqueue((context.EntryId, context.Locale));
        probe.Ran.Enqueue("extra-page");
        yield return new ValidationProblem("/fields/heading", new LocalizedText("The heading is reserved.", "Overskriften er reservert."));
    }
}

/// <summary>A scoped service a publish check depends on, to prove a check is resolved from a scope per validation.</summary>
public sealed class ScopedCheckDependency : IDisposable
{
    private readonly CheckProbe _probe;

    public ScopedCheckDependency(CheckProbe probe)
    {
        _probe = probe;
        probe.ScopeDependenciesCreated++;
    }

    public void Touch()
    {
    }

    public void Dispose()
    {
        _probe.ScopeDependenciesDisposed++;
        if (_probe.DisposeError is { } error)
        {
            throw error;
        }
    }
}

/// <summary>A check whose text names an email address, to prove all text of a withheld check is withheld.</summary>
public sealed class LeakyAuthorCheck(CheckProbe probe) : IValidator<Author>
{
    public IEnumerable<ValidationProblem> Validate(Author value, ValidationContext context, CancellationToken cancellationToken)
    {
        probe.Calls.Enqueue((context.EntryId, context.Locale));
        probe.Ran.Enqueue("leaky-author");
        if (!probe.Reject && value.Name != value.Email)
        {
            yield break;
        }
        var leak = value.Email ?? "no email";
        yield return new ValidationProblem(probe.Pointer ?? "/fields/email", new LocalizedText($"Bad email {leak}", $"Dårlig e-post {leak}"))
        {
            Detail = $"Detail: {leak}",
            Hint = $"Hint: {leak}",
        };
    }
}

/// <summary>A check for a starter, to prove a retired field inside a rich-text component is left out of the checked values.</summary>
public sealed class StarterCheck(CheckProbe probe) : IValidator<Starter>
{
    public IEnumerable<ValidationProblem> Validate(Starter value, ValidationContext context, CancellationToken cancellationToken)
    {
        probe.Calls.Enqueue((context.EntryId, context.Locale));
        probe.Ran.Enqueue("starter");
        if (value.Body.ToJson().ToJsonString().Contains("\"secret\"", StringComparison.Ordinal))
        {
            yield return new ValidationProblem("/fields/body", new LocalizedText("The retired value was not stripped", "Den utgåtte verdien ble ikke fjernet"));
        }
    }
}

/// <summary>A check with a scoped dependency.</summary>
public sealed class ScopedFormCheck(ScopedCheckDependency dependency, CheckProbe probe) : IValidator<Form>
{
    public IEnumerable<ValidationProblem> Validate(Form value, ValidationContext context, CancellationToken cancellationToken)
    {
        dependency.Touch();
        probe.Calls.Enqueue((context.EntryId, context.Locale));
        probe.Ran.Enqueue("scoped-form");
        if (probe.Reject)
        {
            yield return new ValidationProblem("/fields/title", new LocalizedText("The scoped check rejected the form", "Den begrensede kontrollen avviste skjemaet"));
        }
    }
}

/// <summary>A check registered under two entry types it matches: it still runs once for a concrete type.</summary>
public sealed class DualAuthorCheck(CheckProbe probe) : IValidator<Author>, IValidator<IEntry>
{
    public IEnumerable<ValidationProblem> Validate(Author value, ValidationContext context, CancellationToken cancellationToken)
    {
        probe.Calls.Enqueue((context.EntryId, context.Locale));
        probe.Ran.Enqueue("dual-author");
        yield break;
    }

    public IEnumerable<ValidationProblem> Validate(IEntry value, ValidationContext context, CancellationToken cancellationToken)
    {
        probe.Calls.Enqueue((context.EntryId, context.Locale));
        probe.Ran.Enqueue("dual-entry");
        yield break;
    }
}

/// <summary>A check that enumerates more problems than the limit, to prove the enumeration stops at 100.</summary>
public sealed class ManyProblemsCheck(CheckProbe probe) : IValidator<Form>
{
    public IEnumerable<ValidationProblem> Validate(Form value, ValidationContext context, CancellationToken cancellationToken)
    {
        probe.Calls.Enqueue((context.EntryId, context.Locale));
        probe.Ran.Enqueue("many-problems");
        for (var i = 0; i < 150; i++)
        {
            probe.Enumerated++;
            yield return new ValidationProblem("/fields/title", new LocalizedText($"Problem {i}", $"Problem {i}"));
            probe.AfterYield?.Invoke();
        }
    }
}

internal static class TestPublishCheckModule
{
    /// <summary>Registers the module's form check on the host's builder, as a package's Add method does.</summary>
    public static AroniaBuilder AddFormChecks(this AroniaBuilder cms) => cms.AddValidator<Form, FormInputNameCheck>();
}

/// <summary>
/// Publish checks (issue 829 part 1): a module's or a site's <c>IValidator&lt;T&gt;</c> runs in the publish's transaction,
/// once for each language the publish makes live, on the values that will be live, in every way to publish and every way
/// to validate ahead of publishing.
/// </summary>
public sealed class PublishCheckTests
{
    private static readonly Guid PlanNamespace = new("9c0e5b3a-2d1f-4a6b-8c7d-3e2f1a0b9c8d");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class DbFailure(string message, string sqlState) : DbException(message)
    {
        public override string? SqlState => sqlState;
    }

    private static Exception ThrownWithInner(Exception inner, string outerMessage)
    {
        try
        {
            throw inner;
        }
        catch (Exception caught)
        {
            try
            {
                throw new InvalidOperationException(outerMessage, caught);
            }
            catch (Exception outer)
            {
                return outer;
            }
        }
    }

    private sealed class Logs(LogLevel minimum = LogLevel.Warning) : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= minimum;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                Messages.Enqueue(exception is null ? formatter(state, exception) : $"{formatter(state, exception)} {exception}");
            }
        }

        public void Dispose()
        {
        }
    }

    private static Task<AroniaTestHost> StartAsync(Action<AroniaBuilder>? checks = null, ILoggerProvider? logs = null,
        IReadOnlyDictionary<string, string?>? configuration = null, bool listen = false, LogLevel minimum = LogLevel.Warning) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>();
            cms.Services.AddSingleton<CheckProbe>();
            if (logs is not null)
            {
                cms.Services.AddLogging(logging => logging.SetMinimumLevel(minimum));
                cms.Services.AddSingleton(logs);
            }
            checks?.Invoke(cms);
        }, configuration: configuration, listen: listen);

    private static CheckProbe Probe(AroniaTestHost host) => host.Services.GetRequiredService<CheckProbe>();

    private static Task<int> RunDueAsync(AroniaTestHost host) => host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct);

    private static JsonObject Input(string key, string? label, string? name = null) => new()
    {
        ["key"] = key,
        ["type"] = "formInput",
        ["fields"] = new JsonObject { ["label"] = label, ["name"] = name },
    };

    private static JsonObject FormBody(params JsonObject[] inputs) => new()
    {
        ["type"] = "form",
        ["locale"] = "en",
        ["target"] = "shared",
        ["fields"] = new JsonObject { ["title"] = "Form", ["inputs"] = new JsonArray([.. inputs.Select(i => (JsonNode)i.DeepClone())]) },
    };

    private static async Task<string> NoteAsync(AroniaTestHost host, string heading = "A note", string tagline = "Tagline", params JsonObject[] sections)
    {
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "note",
            ["locale"] = "en",
            ["fields"] = new JsonObject
            {
                ["heading"] = heading,
                ["tagline"] = tagline,
                ["sections"] = new JsonArray([.. sections.Select(s => (JsonNode)s.DeepClone())]),
            },
        })).Expect(HttpStatusCode.Created);
        return (string)created.Json["entry"]!["id"]!;
    }

    private static async Task<string> CreateFormAsync(AroniaTestHost host, params JsonObject[] inputs)
    {
        var created = (await host.Authoring.PostJson("entries", FormBody(inputs))).Expect(HttpStatusCode.Created);
        return (string)created.Json["entry"]!["id"]!;
    }

    private static Task<Reply> PublishFormAsync(AroniaTestHost host, string id, bool dryRun = false) =>
        host.Authoring.PostJson($"entries/{id}/publish" + (dryRun ? "?dryRun=true" : ""), new JsonObject());

    private static Task<Reply> PublishAuthorAsync(AroniaTestHost host, string id, params string[] locales)
    {
        var body = new JsonObject();
        if (locales.Length > 0)
        {
            body["locales"] = new JsonArray([.. locales.Select(l => (JsonNode)l)]);
        }
        return host.Authoring.PostJson($"entries/{id}/publish", body);
    }

    private static async Task<string> CreateAuthorAsync(AroniaTestHost host, string name = "Kari", string? bio = "Writes about bikes.", string? email = null)
    {
        var fields = new JsonObject { ["name"] = name, ["bio"] = bio };
        if (email is not null)
        {
            fields["email"] = email;
        }
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "author",
            ["locale"] = "en",
            ["target"] = "shared",
            ["fields"] = fields,
        })).Expect(HttpStatusCode.Created);
        return (string)created.Json["entry"]!["id"]!;
    }

    private static Task<Reply> AddLocaleAsync(AroniaTestHost host, string id, string locale, JsonObject fields) =>
        host.Authoring.PostJson($"entries/{id}/locales", new JsonObject { ["locale"] = locale, ["target"] = "shared", ["fields"] = fields });

    private static async Task<long> LivePartsAsync(AroniaTestHost host, string entry) =>
        await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", Guid.Parse(entry));

    private static async Task<string?> ChangesetStateAsync(AroniaTestHost host, string changeset) =>
        await Database.ScalarTextAsync(host, "SELECT state FROM aronia.changesets WHERE id = $1", Guid.Parse(changeset));

    private static async Task<long> ChangesetValueAsync(AroniaTestHost host, string changeset, string column) =>
        await Database.ScalarAsync(host, $"SELECT {column} FROM aronia.changesets WHERE id = $1", Guid.Parse(changeset));

    private static async Task<long> ChangesetDraftsAsync(AroniaTestHost host, string changeset) =>
        await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts WHERE changeset_id = $1", Guid.Parse(changeset));

    private static void AssertCheckFailed(JsonObject problem, string pointer, string? locale, string message, string? titleNb = null)
    {
        Assert.Equal("validation", (string?)problem["code"]);
        Assert.Equal("checkFailed", (string?)problem["reason"]);
        var error = Assert.Single(problem["errors"]!.AsArray().OfType<JsonObject>());
        Assert.Equal(pointer, (string?)error["pointer"]);
        Assert.Equal("checkFailed", (string?)error["code"]);
        Assert.Equal(locale, (string?)error["locale"]);
        Assert.Equal(message, (string?)error["message"]);
        Assert.Equal(message, (string?)error["title"]!["en"]);
        if (titleNb is not null)
        {
            Assert.Equal(titleNb, (string?)error["title"]!["nb"]);
        }
    }

    [Fact]
    public async Task A_check_from_a_module_refuses_a_duplicate_input_name_at_its_nested_pointer_in_each_publish_way()
    {
        await using var host = await StartAsync(cms => cms.AddFormChecks());
        var probe = Probe(host);
        // A form whose third input reuses the second's name: a nested pointer in a matched list.
        var form = await CreateFormAsync(host, Input("a", "A", "email"), Input("b", "B", "phone"), Input("c", "C", "email"));

        var refused = (await PublishFormAsync(host, form)).Problem(HttpStatusCode.UnprocessableContent, "validation", "checkFailed");
        AssertCheckFailed(refused, "/fields/inputs/2/fields/name", null, "Each input's name must be unique", "Hvert inndatanavn må være unikt");
        Assert.Contains("'email' is used more than once (first at input 0).", (string?)refused["detail"]);
        Assert.Contains("Give each input its own name", (string?)refused["hint"]);
        var error = refused["errors"]!.AsArray()[0]!;
        Assert.Equal(Guid.Parse(form), (Guid)error["entry"]!);
        Assert.Null(error["locale"]);
        Assert.Equal("'email' is used more than once (first at input 0).", (string?)error["detail"]);
        Assert.Equal("Give each input its own name, or leave it empty.", (string?)error["hint"]);
        Assert.Equal(0L, await LivePartsAsync(host, form));
        Assert.Equal([(Guid.Parse(form), "en")], probe.Calls.ToArray());

        // Dry run refuses the same, through the same validation.
        var dry = (await PublishFormAsync(host, form, dryRun: true)).Problem(HttpStatusCode.UnprocessableContent, "validation", "checkFailed");
        Assert.Equal(refused["detail"]!.ToJsonString(), dry["detail"]!.ToJsonString());

        // Fix the third input's name; the check passes and the form publishes.
        (await host.Authoring.PatchJson($"entries/{form}", new JsonObject
        {
            ["locale"] = "en",
            ["target"] = "shared",
            ["set"] = new JsonObject { ["inputs[k:c].name"] = "mobile" },
        })).Expect(HttpStatusCode.OK);
        (await PublishFormAsync(host, form)).Expect(HttpStatusCode.OK);
        Assert.Equal(2L, await LivePartsAsync(host, form));

        // A changeset adding a duplicate is refused by changesets.validate and changesets.publish (and its dry run).
        var changeset = await Cs.CreateAsync(host, "Duplicate input");
        (await host.Authoring.PatchJson($"entries/{form}", new JsonObject
        {
            ["locale"] = "en",
            ["changeset"] = changeset,
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("d", "D", "phone") }),
        })).Expect(HttpStatusCode.OK);

        var validation = (await host.Authoring.PostJson($"changesets/{changeset}/validate")).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)validation["valid"]!);
        Assert.Equal((Guid.Parse(form), "checkFailed"), ((Guid)validation["problem"]!["errors"]![0]!["entry"]!, (string?)validation["problem"]!["reason"]!));
        var listed = Assert.Single(validation["problems"]!.AsArray().OfType<JsonObject>());
        Assert.Equal(Guid.Parse(form), (Guid)listed["entry"]!);
        AssertCheckFailed(listed["problem"]!.AsObject(), "/fields/inputs/3/fields/name", null, "Each input's name must be unique");

        var publishDry = (await host.Authoring.PostJson($"changesets/{changeset}/publish?dryRun=true", new JsonObject()))
            .Problem(HttpStatusCode.UnprocessableContent, "validation", "checkFailed");
        AssertCheckFailed(publishDry, "/fields/inputs/3/fields/name", null, "Each input's name must be unique");
        var publish = (await host.Authoring.PostJson($"changesets/{changeset}/publish", new JsonObject()))
            .Problem(HttpStatusCode.UnprocessableContent, "validation", "checkFailed");
        Assert.Equal(publishDry["detail"]!.ToJsonString(), publish["detail"]!.ToJsonString());

        // Scheduling validates ahead the same way and refuses.
        var schedule = (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") }))
            .Problem(HttpStatusCode.UnprocessableContent, "validation", "checkFailed");
        AssertCheckFailed(schedule, "/fields/inputs/3/fields/name", null, "Each input's name must be unique");
        Assert.Equal("open", await ChangesetStateAsync(host, changeset));

        // Removing the duplicate lets the changeset publish.
        (await host.Authoring.PatchJson($"entries/{form}", new JsonObject
        {
            ["locale"] = "en",
            ["changeset"] = changeset,
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "d" }),
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        Assert.Equal("published", await ChangesetStateAsync(host, changeset));
    }

    [Fact]
    public async Task A_check_from_a_site_runs_per_language_only_for_languages_the_publish_makes_live()
    {
        await using var host = await StartAsync(cms => cms.AddValidator<Author, AuthorBioCheck>());
        var probe = Probe(host);
        var author = await CreateAuthorAsync(host, "Kari", "Writes about bikes.");
        (await AddLocaleAsync(host, author, "nb", new JsonObject { ["bio"] = "Skriver om en bad sykkel." })).Expect(HttpStatusCode.Created);

        // Publishing only en checks only en: the bad nb draft is not published yet.
        (await PublishAuthorAsync(host, author, "en")).Expect(HttpStatusCode.OK);
        Assert.Equal([(Guid.Parse(author), "en")], probe.Calls.ToArray());
        Assert.Equal(2L, await LivePartsAsync(host, author));

        // Publishing nb checks it, with the language on the error and its title in both languages; the text stays English.
        probe.Calls.Clear();
        var refused = (await PublishAuthorAsync(host, author, "nb")).Problem(HttpStatusCode.UnprocessableContent, "validation", "checkFailed");
        AssertCheckFailed(refused, "/fields/bio", "nb", "The bio has a forbidden word", "Bioen har et forbudt ord");
        Assert.Contains("Remove 'bad' from the bio.", (string?)refused["detail"]);
        Assert.Contains("Rewrite the bio.", (string?)refused["hint"]);
        Assert.Equal([(Guid.Parse(author), "nb")], probe.Calls.ToArray());
        Assert.Equal(2L, await LivePartsAsync(host, author));

        // An unpublish calls nothing.
        probe.Calls.Clear();
        (await host.Authoring.PostJson($"entries/{author}/unpublish", new JsonObject())).Expect(HttpStatusCode.OK);
        Assert.Empty(probe.Calls);
        Assert.Equal(0L, await LivePartsAsync(host, author));

        // Fix nb and publish it: the check runs for nb alone and passes.
        (await host.Authoring.PatchJson($"entries/{author}", new JsonObject
        {
            ["locale"] = "nb",
            ["target"] = "shared",
            ["set"] = new JsonObject { ["bio"] = "Skriver om sykler." },
        })).Expect(HttpStatusCode.OK);
        probe.Calls.Clear();
        (await PublishAuthorAsync(host, author, "nb")).Expect(HttpStatusCode.OK);
        Assert.Equal([(Guid.Parse(author), "nb")], probe.Calls.ToArray());
        Assert.Equal(2L, await LivePartsAsync(host, author));
    }

    [Fact]
    public async Task Two_checks_for_one_type_both_run_and_report_their_problems_together()
    {
        await using var host = await StartAsync(cms => cms.AddValidator<Author, AuthorBioCheck>().AddValidator<Author, AuthorNameCheck>());
        var probe = Probe(host);
        var author = await CreateAuthorAsync(host, "Bad name", "bad bio");

        var refused = (await PublishAuthorAsync(host, author)).Problem(HttpStatusCode.UnprocessableContent, "validation", "checkFailed");
        var errors = refused["errors"]!.AsArray().OfType<JsonObject>()
            .Select(e => ((string?)e["pointer"], (string?)e["message"], (string?)e["locale"], (string?)e["detail"], (string?)e["hint"], e.ContainsKey("hint"))).ToList();
        Assert.Equal([
            ("/fields/bio", "The bio has a forbidden word", "en", "Remove 'bad' from the bio.", "Rewrite the bio.", true),
            ("/fields/name", "The author name is not allowed", null, "Names starting with 'Bad' aren't allowed.", null, false),
        ], errors);
        Assert.Equal(["author-bio", "author-name"], probe.Ran);
        Assert.All(refused["errors"]!.AsArray(), e => Assert.Equal(Guid.Parse(author), (Guid)e!["entry"]!));
        Assert.Equal("The bio has a forbidden word in 'en'. The author name is not allowed.", (string?)refused["detail"]);
        Assert.Null(refused["hint"]);
        Assert.Equal(0L, await LivePartsAsync(host, author));
    }

    [Fact]
    public async Task An_invariant_pointer_in_two_languages_is_one_error_with_the_first_text_and_its_own_detail_and_hint()
    {
        await using var host = await StartAsync(cms => cms.AddFormChecks().AddValidator<Form, LocaleVaryingCheck>());
        var probe = Probe(host);
        var form = await CreateFormAsync(host, Input("a", "A", "email"), Input("b", "B", "email"));
        (await AddLocaleAsync(host, form, "nb", new JsonObject
        {
            ["title"] = "Skjema",
            ["inputs"] = new JsonArray(Input("a", "A", "email"), Input("b", "B", "email")),
        })).Expect(HttpStatusCode.Created);

        var refused = (await PublishFormAsync(host, form)).Problem(HttpStatusCode.UnprocessableContent, "validation", "checkFailed");
        var errors = refused["errors"]!.AsArray().OfType<JsonObject>().ToList();
        var duplicate = Assert.Single(errors, e => (string?)e["code"] == "checkFailed" && (string?)e["message"] == "Each input's name must be unique");
        Assert.Equal("/fields/inputs/1/fields/name", (string?)duplicate["pointer"]);
        Assert.Null(duplicate["locale"]);
        Assert.Equal("'email' is used more than once (first at input 0).", (string?)duplicate["detail"]);
        Assert.Equal("Give each input its own name, or leave it empty.", (string?)duplicate["hint"]);
        var varying = Assert.Single(errors, e => (string?)e["code"] == "checkFailed" && (string?)e["message"] == "First language title (en)");
        Assert.Equal("/fields/inputs/0/fields/name", (string?)varying["pointer"]);
        Assert.Null(varying["locale"]);
        Assert.Equal("Detail in en.", (string?)varying["detail"]);
        Assert.Equal("Hint in en.", (string?)varying["hint"]);
        Assert.Equal(2, probe.Ran.Count(r => r == "form-input-name"));
        Assert.Equal(2, probe.Ran.Count(r => r == "locale-varying"));
        Assert.Contains((Guid.Parse(form), "en"), probe.Calls);
        Assert.Contains((Guid.Parse(form), "nb"), probe.Calls);
        Assert.Equal("Each input's name must be unique. First language title (en).", (string?)refused["detail"]);
        Assert.Null(refused["hint"]);
    }

    [Fact]
    public async Task A_pointer_that_is_not_in_the_entry_is_reported_on_the_entry_itself()
    {
        await using var host = await StartAsync(cms => cms.AddFormChecks());
        var probe = Probe(host);
        var form = await CreateFormAsync(host, Input("a", "A", "email"));
        probe.Pointer = "/fields/inputs/7/fields/name";
        var outside = (await PublishFormAsync(host, form)).Problem(HttpStatusCode.UnprocessableContent, "validation", "checkFailed");
        AssertCheckFailed(outside, "/entry", "en", "The pointer check reported a problem");

        probe.Pointer = "/fields/missing";
        var missing = (await PublishFormAsync(host, form)).Problem(HttpStatusCode.UnprocessableContent, "validation", "checkFailed");
        AssertCheckFailed(missing, "/entry", "en", "The pointer check reported a problem");

        probe.Pointer = "fields/title";
        var relative = (await PublishFormAsync(host, form)).Problem(HttpStatusCode.UnprocessableContent, "validation", "checkFailed");
        AssertCheckFailed(relative, "/entry", "en", "The pointer check reported a problem");

        probe.Pointer = "/fields/inputs/0/fields/name";
        var inside = (await PublishFormAsync(host, form)).Problem(HttpStatusCode.UnprocessableContent, "validation", "checkFailed");
        AssertCheckFailed(inside, "/fields/inputs/0/fields/name", null, "The pointer check reported a problem");
    }

    [Fact]
    public async Task A_check_does_not_run_when_a_core_check_of_the_entry_fails()
    {
        await using var host = await StartAsync(cms => cms.AddFormChecks());
        var probe = Probe(host);
        // The input label is required; the draft accepts it empty, publishing refuses it before the check.
        var form = await CreateFormAsync(host, Input("a", null, "email"));
        var refused = (await PublishFormAsync(host, form)).Problem(HttpStatusCode.UnprocessableContent, "validation", "requiredMissing");
        Assert.Contains("/fields/inputs/0/fields/label", refused["errors"]!.ToJsonString(), StringComparison.Ordinal);
        Assert.Empty(probe.Calls);
    }

    [Fact]
    public async Task Planned_publishing_runs_the_check_and_refuses_with_its_problem()
    {
        await using var host = await StartAsync(cms => cms.AddValidator<Author, AuthorNameCheck>());
        var plan = new JsonObject
        {
            ["version"] = 1,
            ["namespace"] = PlanNamespace.ToString(),
            ["changeset"] = new JsonObject { ["title"] = "Checked plan" },
            ["steps"] = new JsonArray(new JsonObject
            {
                ["create"] = "author",
                ["key"] = "author",
                ["fields"] = new JsonObject { ["name"] = "Bad author" },
            }),
            ["publish"] = true,
        };
        var refused = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan }))
            .Problem(HttpStatusCode.UnprocessableContent, "validation", "checkFailed");
        AssertCheckFailed(refused, "/fields/name", null, "The author name is not allowed");
        Assert.Equal(0L, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE type = 'author'"));

        plan["steps"]![0]!["fields"]!["name"] = "Good author";
        var applied = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan.DeepClone() })).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)applied["published"]!);
    }

    [Fact]
    public async Task Simulation_of_a_scheduled_changeset_runs_the_check_and_a_shared_publish_that_breaks_it_is_refused()
    {
        await using var host = await StartAsync(cms => cms.AddValidator<LandingPage, LandingPageCheck>());
        var probe = Probe(host);
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var changeset = await Cs.CreateAsync(host, "Repeat the heading");
        (await Cs.PatchAsync(host, page, changeset, new JsonObject { ["summary"] = "Same" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") }))
            .Expect(HttpStatusCode.OK);

        // The shared publish makes the scheduled draft's heading and summary equal when the scheduled changeset is simulated.
        (await Cs.PatchAsync(host, page, null, new JsonObject { ["heading"] = "Same" })).Expect(HttpStatusCode.OK);
        probe.Ran.Clear();
        var refused = (await host.Authoring.PostJson($"entries/{page}/publish", new JsonObject()))
            .Problem(HttpStatusCode.UnprocessableContent, "validation", "breaksScheduled");
        Assert.Equal("checkFailed", (string?)refused["cause"]!["reason"]);
        Assert.Contains("The heading is the same as the summary.", (string?)refused["detail"]);
        Assert.Contains(refused["errors"]!.AsArray().OfType<JsonObject>(), e => (string?)e["code"] == "checkFailed" && (string?)e["pointer"] == "/fields/heading" && (string?)e["message"] == "The heading repeats the summary");
        Assert.Contains("landing-page", probe.Ran);
        Assert.Equal("Home", (string?)(await host.Query.GetJson($"entries/{page}?site=main")).Expect(HttpStatusCode.OK).Json["fields"]!["heading"]);
    }

    [Fact]
    public async Task A_scheduled_changeset_that_fails_the_check_marks_itself_failed_with_the_check_problem()
    {
        await using var host = await StartAsync(cms => cms.AddFormChecks());
        var probe = Probe(host);
        var form = await CreateFormAsync(host, Input("a", "A", "email"));
        (await PublishFormAsync(host, form)).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(host, "Scheduled check");
        (await host.Authoring.PatchJson($"entries/{form}", new JsonObject
        {
            ["locale"] = "en",
            ["changeset"] = changeset,
            ["set"] = new JsonObject { ["title"] = "Scheduled form" },
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") }))
            .Expect(HttpStatusCode.OK);

        probe.Reject = true;
        host.Clock.Advance(TimeSpan.FromHours(1));
        await RunDueAsync(host);

        Assert.Equal("failed", await ChangesetStateAsync(host, changeset));
        var view = (await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json;
        var failure = view["failure"]!.AsObject();
        AssertCheckFailed(failure, "/fields/title", "en", "The form check rejected the form");
        Assert.Equal(1L, await ChangesetDraftsAsync(host, changeset));
        // The published form keeps its old title; the failed changeset keeps its drafts.
        var read = (await host.Authoring.GetJson($"entries/{form}?locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Form", (string?)read["fields"]!["title"]);
    }

    [Fact]
    public async Task A_throwing_check_refuses_with_an_internal_problem_logged_without_content()
    {
        var logs = new Logs();
        await using var host = await StartAsync(cms => cms.AddFormChecks(), logs);
        var probe = Probe(host);
        var form = await CreateFormAsync(host, Input("a", "A", "email"));
        probe.Throw = new InvalidOperationException("secret-content-value-not-in-logs-or-problems");

        foreach (var dryRun in new[] { true, false })
        {
            var refused = (await PublishFormAsync(host, form, dryRun)).Problem(HttpStatusCode.InternalServerError, "internal", null!);
            Assert.Equal("The entry couldn't be checked", (string?)refused["title"]);
            Assert.Equal("A publish check threw an error, so nothing was published.", (string?)refused["detail"]);
            Assert.DoesNotContain("secret-content-value", refused.ToJsonString(), StringComparison.Ordinal);
            Assert.Null(refused["reason"]);
        }
        Assert.Equal(0L, await LivePartsAsync(host, form));

        probe.Throw = null;
        (await PublishFormAsync(host, form)).Expect(HttpStatusCode.OK);
        probe.Throw = new InvalidOperationException("secret-content-value-not-in-logs-or-problems");
        var changeset = await Cs.CreateAsync(host, "Throw on validate");
        (await host.Authoring.PatchJson($"entries/{form}", new JsonObject
        {
            ["locale"] = "en",
            ["changeset"] = changeset,
            ["set"] = new JsonObject { ["title"] = "Changed" },
        })).Expect(HttpStatusCode.OK);
        var validation = (await host.Authoring.PostJson($"changesets/{changeset}/validate")).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)validation["valid"]!);
        Assert.Equal("internal", (string?)validation["problem"]!["code"]);
        Assert.DoesNotContain("secret-content-value", validation.ToJsonString(), StringComparison.Ordinal);
        var listed = Assert.Single(validation["problems"]!.AsArray().OfType<JsonObject>());
        Assert.Equal(Guid.Parse(form), (Guid)listed["entry"]!);
        Assert.Equal("internal", (string?)listed["problem"]!["code"]);

        Assert.Contains(logs.Messages, m => m.Contains("FormInputNameCheck", StringComparison.Ordinal) && m.Contains("InvalidOperationException", StringComparison.Ordinal));
        Assert.Contains(logs.Messages, m => m.Contains("FormInputNameCheck", StringComparison.Ordinal) && m.Contains(" at ", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Messages, m => m.Contains("secret-content-value", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_unexpected_check_error_logs_its_stack_trace_and_sqlstate_without_its_message()
    {
        var logs = new Logs();
        await using var host = await StartAsync(cms => cms.AddFormChecks(), logs);
        var probe = Probe(host);
        var form = await CreateFormAsync(host, Input("a", "A", "email"));
        probe.Throw = new DbFailure("secret-sql-message", "23505");

        var refused = (await PublishFormAsync(host, form)).Problem(HttpStatusCode.InternalServerError, "internal", null!);
        Assert.Equal("The entry couldn't be checked", (string?)refused["title"]);
        var logged = Assert.Single(logs.Messages, m => m.Contains("FormInputNameCheck", StringComparison.Ordinal));
        Assert.Contains("DbFailure", logged, StringComparison.Ordinal);
        Assert.Contains("23505", logged, StringComparison.Ordinal);
        Assert.Contains(" at ", logged, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-sql-message", logged, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unexpected_scheduled_publish_failure_logs_its_stack_trace_and_sqlstate_without_its_message()
    {
        var faults = new FaultyStorage.Faults();
        var logs = new Logs();
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>();
            cms.Services.AddSingleton<IStorage>(sp => new FaultyStorage(TestDb.StorageOf(sp), faults));
            cms.Services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Warning));
            cms.Services.AddSingleton<ILoggerProvider>(logs);
        });
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var changeset = await Cs.CreateAsync(host, "Fails alone");
        (await Cs.PatchAsync(host, page, changeset, new JsonObject { ["heading"] = "Changed" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") }))
            .Expect(HttpStatusCode.OK);
        faults.NextCommit = new DbFailure("secret-commit-message", "40001");

        host.Clock.Advance(TimeSpan.FromHours(1));
        await RunDueAsync(host);

        var logged = Assert.Single(logs.Messages, m => m.Contains("DbFailure", StringComparison.Ordinal));
        Assert.Contains("40001", logged, StringComparison.Ordinal);
        Assert.Contains(" at ", logged, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-commit-message", logged, StringComparison.Ordinal);
        Assert.Equal(1, await ChangesetValueAsync(host, changeset, "attempts"));
    }

    [Fact]
    public async Task A_scheduled_publish_data_error_logs_the_attempt_failure_without_messages()
    {
        var faults = new FaultyStorage.Faults();
        var logs = new Logs();
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>();
            cms.Services.AddSingleton<IStorage>(sp => new FaultyStorage(TestDb.StorageOf(sp), faults));
            cms.Services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Warning));
            cms.Services.AddSingleton<ILoggerProvider>(logs);
        });
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var changeset = await Cs.CreateAsync(host, "Refused alone");
        (await Cs.PatchAsync(host, page, changeset, new JsonObject { ["heading"] = "Changed" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") }))
            .Expect(HttpStatusCode.OK);
        var refusal = TestDb.RefusedData();
        var refusalMessage = refusal.Message;
        faults.NextCommit = ThrownWithInner(refusal, "secret-commit-message");

        host.Clock.Advance(TimeSpan.FromHours(1));
        await RunDueAsync(host);

        var logged = Assert.Single(logs.Messages, m => m.Contains("failed unexpectedly", StringComparison.Ordinal));
        Assert.Contains("InvalidOperationException", logged, StringComparison.Ordinal);
        var expected = refusal switch
        {
            Npgsql.PostgresException { SqlState: { Length: > 0 } state } => $"PostgresException [{state}]",
            Microsoft.Data.Sqlite.SqliteException sqlite when sqlite.SqliteExtendedErrorCode == sqlite.SqliteErrorCode => $"SqliteException [{sqlite.SqliteErrorCode}]",
            Microsoft.Data.Sqlite.SqliteException sqlite => $"SqliteException [{sqlite.SqliteErrorCode}/{sqlite.SqliteExtendedErrorCode}]",
            _ => throw new InvalidOperationException("Unexpected refusal"),
        };
        Assert.Contains(expected, logged, StringComparison.Ordinal);
        Assert.Contains(" at ", logged, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-commit-message", logged, StringComparison.Ordinal);
        Assert.DoesNotContain(refusalMessage, logged, StringComparison.Ordinal);
        Assert.Equal("failed", await ChangesetStateAsync(host, changeset));
        var failure = (await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json["failure"]!.AsObject();
        Assert.Equal("The database refused the change.", (string?)failure["detail"]);
    }

    [Fact]
    public void A_SQLite_failure_logs_both_error_codes_and_the_inner_stack_without_messages()
    {
        var described = ProblemLog.Describe(ThrownWithInner(
            new Microsoft.Data.Sqlite.SqliteException("secret-sqlite-message", 19, 1811),
            "secret-outer-message"));

        Assert.Contains("InvalidOperationException", described, StringComparison.Ordinal);
        Assert.Contains("SqliteException [19/1811]", described, StringComparison.Ordinal);
        Assert.True(described.Split(" at ", StringSplitOptions.None).Length - 1 >= 2, described);
        Assert.DoesNotContain("secret-outer-message", described, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-sqlite-message", described, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_throwing_check_in_a_scheduled_changeset_is_retried_and_fails_as_an_internal_error(bool cancelled)
    {
        var logs = new Logs();
        await using var host = await StartAsync(cms => cms.AddFormChecks(), logs);
        var probe = Probe(host);
        var form = await CreateFormAsync(host, Input("a", "A", "email"));
        (await PublishFormAsync(host, form)).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(host, "Throwing scheduled check");
        (await host.Authoring.PatchJson($"entries/{form}", new JsonObject
        {
            ["locale"] = "en",
            ["changeset"] = changeset,
            ["set"] = new JsonObject { ["title"] = "Scheduled form" },
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") }))
            .Expect(HttpStatusCode.OK);

        var thrown = cancelled ? "OperationCanceledException" : "InvalidOperationException";
        probe.Throw = cancelled
            ? new OperationCanceledException("secret-content-value-not-in-logs-or-problems")
            : new InvalidOperationException("secret-content-value-not-in-logs-or-problems");
        host.Clock.Advance(TimeSpan.FromHours(1));
        for (var attempt = 1; attempt <= ScheduledPublisher.MaxAttempts; attempt++)
        {
            if (attempt > 1)
            {
                host.Clock.Advance(ScheduledPublisher.Backoff(attempt - 1) + TimeSpan.FromSeconds(1));
            }
            await RunDueAsync(host);
            if (attempt < ScheduledPublisher.MaxAttempts)
            {
                Assert.Equal("scheduled", await ChangesetStateAsync(host, changeset));
                Assert.Equal(attempt, await ChangesetValueAsync(host, changeset, "attempts"));
            }
        }

        Assert.Equal("failed", await ChangesetStateAsync(host, changeset));
        var view = (await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json;
        var failure = view["failure"]!.AsObject();
        Assert.Equal("internal", (string?)failure["code"]);
        Assert.Null(failure["reason"]);
        Assert.Equal("The changeset couldn't be published", (string?)failure["title"]);
        Assert.Contains($"Publishing failed {ScheduledPublisher.MaxAttempts} times with an unexpected error.", (string?)failure["detail"]);
        Assert.Equal(1L, await ChangesetDraftsAsync(host, changeset));
        Assert.DoesNotContain("secret-content-value", view.ToJsonString(), StringComparison.Ordinal);
        Assert.Contains(logs.Messages, m => m.Contains("FormInputNameCheck", StringComparison.Ordinal) && m.Contains(thrown, StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Messages, m => m.Contains("secret-content-value", StringComparison.Ordinal));
        // Nothing of the failed changeset was published.
        var read = (await host.Authoring.GetJson($"entries/{form}?locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Form", (string?)read["fields"]!["title"]);
    }

    [Fact]
    public async Task A_type_from_a_package_runs_its_packages_check_on_the_typed_values()
    {
        await using var host = await AroniaTestHost.StartAsync<Aronia.PackageModel.PackageSiteModel>(cms => cms
            .AddSite<Aronia.PackageModel.MainSite>().AddSite<Aronia.PackageModel.DocsSite>()
            .AddValidator<Aronia.TestPackage.SurveyForm, Aronia.TestPackage.SurveyFormCheck>());
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "surveyForm",
            ["site"] = "main",
            ["fields"] = new JsonObject { ["name"] = "Long survey", ["rounds"] = 10 },
        })).Expect(HttpStatusCode.Created);
        var id = (string)created.Json["entry"]!["id"]!;

        var refused = (await host.Authoring.PostJson($"entries/{id}/publish", new JsonObject()))
            .Problem(HttpStatusCode.UnprocessableContent, "validation", "checkFailed");
        AssertCheckFailed(refused, "/fields/rounds", null, "Too many rounds", "For mange runder");
        Assert.Contains("A survey takes at most 5 rounds, not 10.", (string?)refused["detail"]);
        Assert.Contains("Set rounds to 5 or fewer.", (string?)refused["hint"]);

        var fine = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "surveyForm",
            ["site"] = "main",
            ["fields"] = new JsonObject { ["name"] = "Short survey" },
        })).Expect(HttpStatusCode.Created);
        var fineId = (string)fine.Json["entry"]!["id"]!;
        // The typed default of rounds (3) passes the package's own check.
        (await host.Authoring.PostJson($"entries/{fineId}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Environment_sync_runs_the_check_and_sets_aside_an_entry_it_refuses()
    {
        var blobs = Directory.CreateTempSubdirectory("aronia-publish-check-sync-").FullName;
        try
        {
            await using var source = await AroniaTestHost.StartAsync<TestModel.TestModel>(
                cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(blobs).UseNetVips(),
                configuration: new Dictionary<string, string?> { ["Aronia:EnvironmentName"] = "prod" }, listen: true);
            var good = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari", "Writes about bikes."));
            var bad = await Entries.CreateAndPublishAsync(source, Entries.Author("Ola", "Writes a bad bio."));
            await source.WaitForEventsAsync(Ct);
            var token = (await source.ExecuteAsync(new CreateToken { Name = "Sync", Scopes = ["content:read"] })).Secret!;
            await using var target = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
            {
                cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(blobs).UseNetVips()
                    .AddValidator<Author, AuthorBioCheck>();
                cms.Services.AddSingleton<CheckProbe>();
            }, configuration: new Dictionary<string, string?>
            {
                ["Aronia:Sync:Sources:prod:Url"] = source.Address!.ToString(),
                ["Aronia:Sync:Sources:prod:Token"] = token,
            });
            var probe = Probe(target);
            var steps = new List<JsonObject>();
            for (var i = 0; i < 50; i++)
            {
                var step = (await target.Authoring.PostJson("sync/pull", new JsonObject { ["source"] = "prod" })).Expect(HttpStatusCode.OK).Json;
                steps.Add(step);
                if ((bool?)step["more"] != true)
                {
                    break;
                }
            }
            Assert.Equal("published", (string?)steps[^1]["step"]);
            var conflicts = steps.SelectMany(s => s["conflicts"]!.AsArray().OfType<JsonObject>()).ToList();
            var conflict = Assert.Single(conflicts);
            Assert.Equal(Guid.Parse(bad), (Guid)conflict["entry"]!);
            Assert.Equal("invalid", (string?)conflict["reason"]);
            Assert.Contains("Remove 'bad' from the bio.", (string?)conflict["detail"]);
            Assert.Contains("author-bio", probe.Ran);
            Assert.Contains((Guid.Parse(good), "en"), probe.Calls);
            (await target.Query.GetJson($"entries/{good}?site=docs&locale=en")).Expect(HttpStatusCode.OK);
            (await target.Query.GetJson($"entries/{bad}?site=docs&locale=en")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        }
        finally
        {
            try
            {
                Directory.Delete(blobs, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task A_retired_field_in_the_published_invariant_part_with_an_unknown_component_does_not_fail_the_check()
    {
        EditedModel.Use(_ => { });
        await using var older = await EditedModel.StartAsync(configure: cms =>
        {
            cms.Services.AddSingleton<CheckProbe>();
            cms.AddValidator<Note, NoteCheck>();
        });
        var note = await NoteAsync(older, "A note", "Tagline", new JsonObject { ["type"] = "hero", ["key"] = "h", ["fields"] = new JsonObject { ["headline"] = "Ride" } });
        (await older.Authoring.PostJson($"entries/{note}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        await Database.ExecuteAsync(older,
            """UPDATE aronia.versions SET data = jsonb_set(data, '{sections}', '[{"key":"p","type":"promo","fields":{}}]') WHERE entry_id = $1::uuid AND locale = ''""",
            Guid.Parse(note));

        EditedModel.Use(m => EditedModel.Field(m, "note", "sections")["retired"] = true);
        await using var host = await older.RestartAsync();
        var probe = Probe(host);
        (await host.Authoring.PatchJson($"entries/{note}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = "Changed" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{note}/publish", new JsonObject { ["locales"] = new JsonArray("en"), ["invariant"] = false })).Expect(HttpStatusCode.OK);
        Assert.Contains("note", probe.Ran);
        Assert.Contains((Guid.Parse(note), "en"), probe.Calls);
    }

    [Fact]
    public async Task A_retired_field_inside_a_component_with_an_unknown_component_does_not_fail_the_check()
    {
        EditedModel.Use(_ => { });
        await using var older = await EditedModel.StartAsync(configure: cms =>
        {
            cms.Services.AddSingleton<CheckProbe>();
            cms.AddValidator<Note, NoteCheck>();
        });
        var note = await NoteAsync(older, "A note", "Tagline", new JsonObject { ["type"] = "faq", ["key"] = "f", ["fields"] = new JsonObject { ["items"] = new JsonArray() } });
        (await older.Authoring.PostJson($"entries/{note}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        await Database.ExecuteAsync(older,
            """UPDATE aronia.versions SET data = jsonb_set(data, '{sections}', '[{"key":"f","type":"faq","fields":{"items":[{"key":"i","type":"promo","fields":{}}]}}]') WHERE entry_id = $1::uuid AND locale = ''""",
            Guid.Parse(note));

        EditedModel.Use(m => EditedModel.Field(m, "faq", "items")["retired"] = true);
        await using var host = await older.RestartAsync();
        var probe = Probe(host);
        (await host.Authoring.PatchJson($"entries/{note}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = "Changed" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{note}/publish", new JsonObject { ["locales"] = new JsonArray("en"), ["invariant"] = false })).Expect(HttpStatusCode.OK);
        Assert.Contains("note", probe.Ran);
        Assert.Contains((Guid.Parse(note), "en"), probe.Calls);
    }

    [Fact]
    public async Task A_retired_field_with_a_wrong_json_type_in_a_plain_object_does_not_fail_the_check()
    {
        // The article's computed values are left out so this tests the check's own read of the retired field.
        EditedModel.Use(m => SchemaPlanTests.Type(m, "article")["computed"] = new JsonArray());
        await using var host = await EditedModel.StartAsync(configure: cms =>
        {
            cms.Services.AddSingleton<CheckProbe>();
            cms.AddValidator<Article, ArticleCheck>();
        });
        var probe = Probe(host);
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari", "Writes about bikes."));
        var article = await Entries.CreateAsync(host, Entries.Article("seo", "Seo", author, extra: new JsonObject { ["seo"] = new JsonObject { ["title"] = "T" } }));
        await Database.ExecuteAsync(host, """UPDATE aronia.drafts SET data = jsonb_set(data, '{seo,robots}', '5') WHERE entry_id = $1::uuid AND data ? 'seo'""", Guid.Parse(article));
        (await host.Authoring.PostJson($"entries/{article}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        Assert.Contains("article", probe.Ran);
    }

    [Fact]
    public async Task A_retired_field_with_a_wrong_json_type_in_a_list_of_plain_objects_does_not_fail_the_check()
    {
        EditedModel.Use(m =>
        {
            var objectSchema = m["objects"]!.AsArray().Single(o => (string?)o!["name"] == "FormChoice")!;
            objectSchema["fields"]!.AsArray().Single(f => (string?)f!["key"] == "text")!["retired"] = true;
        });
        await using var host = await EditedModel.StartAsync(configure: cms =>
        {
            cms.Services.AddSingleton<CheckProbe>();
            cms.AddValidator<Form, FormInputNameCheck>();
        });
        var probe = Probe(host);
        var form = await CreateFormAsync(host, new JsonObject
        {
            ["key"] = "a",
            ["type"] = "formInput",
            ["fields"] = new JsonObject
            {
                ["label"] = "A",
                ["name"] = "email",
                ["choices"] = new JsonArray(new JsonObject { ["key"] = "c", ["fields"] = new JsonObject { ["value"] = "v" } }),
            },
        });
        await Database.ExecuteAsync(host,
            """UPDATE aronia.drafts SET data = jsonb_set(data, '{inputs,0,fields,choices,0,fields,text}', '5') WHERE entry_id = $1::uuid AND data ? 'inputs'""",
            Guid.Parse(form));
        (await PublishFormAsync(host, form)).Expect(HttpStatusCode.OK);
        Assert.Contains("form-input-name", probe.Ran);
    }

    [Fact]
    public async Task A_retired_field_in_a_rich_text_component_is_left_out_of_the_checked_values()
    {
        EditedModel.Use(m =>
        {
            var notice = SchemaPlanTests.Type(m, "starterNotice");
            notice["fields"]!.AsArray().Single(f => (string?)f!["key"] == "secret")!["retired"] = true;
        });
        await using var host = await EditedModel.StartAsync(configure: cms =>
        {
            cms.Services.AddSingleton<CheckProbe>();
            cms.AddValidator<Starter, StarterCheck>();
        });
        var probe = Probe(host);
        var body = new JsonObject
        {
            ["type"] = "doc",
            ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
            ["content"] = new JsonArray(new JsonObject
            {
                ["type"] = "component",
                ["attrs"] = new JsonObject
                {
                    ["key"] = "n1",
                    ["componentType"] = "starterNotice",
                    ["fields"] = new JsonObject { ["text"] = "Notice" },
                },
            }),
        };
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "starter",
            ["locale"] = "en",
            ["fields"] = new JsonObject { ["heading"] = "Starter", ["body"] = body },
        })).Expect(HttpStatusCode.Created);
        var starter = (string)created.Json["entry"]!["id"]!;
        await Database.ExecuteAsync(host,
            """UPDATE aronia.drafts SET data = jsonb_set(data, '{body,content,0,attrs,fields,secret}', '5') WHERE entry_id = $1::uuid AND data ? 'body'""",
            Guid.Parse(starter));
        (await host.Authoring.PostJson($"entries/{starter}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        Assert.Contains("starter", probe.Ran);
    }

    [Fact]
    public async Task A_type_without_variants_runs_its_check_once_with_no_locale()
    {
        await using var host = await StartAsync(cms => cms.AddValidator<LandingPage, LandingPageCheck>());
        var probe = Probe(host);
        var page = await Entries.CreateAsync(host, Entries.LandingPage("home", "Home", site: "docs", extra: new JsonObject { ["summary"] = "Home" }));
        var refused = (await host.Authoring.PostJson($"entries/{page}/publish", new JsonObject())).Problem(HttpStatusCode.UnprocessableContent, "validation", "checkFailed");
        AssertCheckFailed(refused, "/fields/heading", null, "The heading repeats the summary", "Overskriften gjentar sammendraget");
        Assert.Equal([(Guid.Parse(page), (string?)null)], probe.Calls.ToArray());
    }

    [Fact]
    public async Task A_publish_check_is_resolved_from_one_scope_per_validation_created_only_when_a_check_runs()
    {
        await using var host = await StartAsync(cms =>
        {
            cms.Services.AddScoped<ScopedCheckDependency>();
            cms.AddValidator<Form, ScopedFormCheck>();
        });
        var probe = Probe(host);

        // A core check fails before the publish check: no scope and no scoped dependency.
        var invalid = await CreateFormAsync(host, Input("a", null, "email"));
        (await PublishFormAsync(host, invalid)).Problem(HttpStatusCode.UnprocessableContent, "validation", "requiredMissing");
        Assert.Equal(0, probe.ScopeDependenciesCreated);
        Assert.Equal(0, probe.ScopeDependenciesDisposed);

        // Two languages in one publish validation share one scope and one scoped dependency, disposed afterwards.
        var form = await CreateFormAsync(host, Input("a", "A", "email"));
        (await AddLocaleAsync(host, form, "nb", new JsonObject { ["title"] = "Skjema", ["inputs"] = new JsonArray(Input("a", "A", "email")) })).Expect(HttpStatusCode.Created);
        probe.Calls.Clear();
        (await PublishFormAsync(host, form)).Expect(HttpStatusCode.OK);
        Assert.Equal(2, probe.Calls.Count);
        Assert.Equal(1, probe.ScopeDependenciesCreated);
        Assert.Equal(1, probe.ScopeDependenciesDisposed);
    }

    [Fact]
    public async Task The_same_check_registered_twice_runs_once()
    {
        await using var host = await StartAsync(cms => cms.AddValidator<Author, AuthorBioCheck>().AddValidator<Author, AuthorBioCheck>());
        var probe = Probe(host);
        var author = await CreateAuthorAsync(host, "Kari", "bad bio");
        var refused = (await PublishAuthorAsync(host, author)).Problem(HttpStatusCode.UnprocessableContent, "validation", "checkFailed");
        AssertCheckFailed(refused, "/fields/bio", "en", "The bio has a forbidden word");
        Assert.Equal(["author-bio"], probe.Ran);
        Assert.Single(probe.Calls);
        Assert.Single(refused["errors"]!.AsArray());
    }

    [Fact]
    public async Task One_validator_registered_for_two_matching_entry_types_runs_once_for_the_concrete_type()
    {
        await using var host = await StartAsync(cms => cms
            .AddValidator<Author, DualAuthorCheck>()
            .AddValidator<IEntry, DualAuthorCheck>());
        var probe = Probe(host);
        var author = await CreateAuthorAsync(host, "Kari", "Writes about bikes.");
        (await PublishAuthorAsync(host, author, "en")).Expect(HttpStatusCode.OK);
        Assert.Equal(["dual-author"], probe.Ran);
        Assert.Single(probe.Calls);
    }

    [Fact]
    public async Task A_check_returns_at_most_100_problems_and_stops_enumerating()
    {
        await using var host = await StartAsync(cms => cms.AddValidator<Form, ManyProblemsCheck>());
        var probe = Probe(host);
        var form = await CreateFormAsync(host, Input("a", "A", "email"));
        var refused = (await PublishFormAsync(host, form)).Problem(HttpStatusCode.UnprocessableContent, "validation", "checkFailed");
        var errors = refused["errors"]!.AsArray();
        Assert.Equal(100, errors.Count);
        Assert.Equal("Problem 0", (string?)errors[0]!["message"]);
        Assert.Equal("Problem 99", (string?)errors[^1]!["message"]);
        Assert.Equal(100, probe.Enumerated);
    }

    [Fact]
    public async Task A_live_entry_failing_its_check_does_not_block_its_end_time_unpublish_or_another_entrys_publish()
    {
        await using var host = await StartAsync(cms => cms.AddFormChecks());
        var probe = Probe(host);
        var form = await CreateFormAsync(host, Input("a", "A", "email"));
        (await PublishFormAsync(host, form)).Expect(HttpStatusCode.OK);
        probe.Reject = true;
        probe.Calls.Clear();

        (await host.Authoring.PostJson($"entries/{form}/publish-until", new JsonObject
        {
            ["publishUntil"] = host.Clock.GetUtcNow().AddHours(1).ToString("O"),
            ["target"] = "shared",
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{form}/unpublish", new JsonObject())).Expect(HttpStatusCode.OK);
        var author = await CreateAuthorAsync(host, "Kari", "Writes about bikes.");
        (await PublishAuthorAsync(host, author)).Expect(HttpStatusCode.OK);
        Assert.Empty(probe.Calls);
    }

    [Fact]
    public async Task Publishing_one_language_of_a_live_two_language_entry_checks_only_that_language()
    {
        await using var host = await StartAsync(cms => cms.AddValidator<Author, AuthorBioCheck>());
        var probe = Probe(host);
        var author = await CreateAuthorAsync(host, "Kari", "Writes about bikes.");
        (await AddLocaleAsync(host, author, "nb", new JsonObject { ["bio"] = "Skriver om sykler." })).Expect(HttpStatusCode.Created);
        (await PublishAuthorAsync(host, author)).Expect(HttpStatusCode.OK);
        Assert.Equal(2, probe.Calls.Count);

        (await host.Authoring.PatchJson($"entries/{author}", new JsonObject
        {
            ["locale"] = "en",
            ["target"] = "shared",
            ["set"] = new JsonObject { ["bio"] = "bad bio" },
        })).Expect(HttpStatusCode.OK);
        probe.Calls.Clear();
        var refused = (await PublishAuthorAsync(host, author, "en")).Problem(HttpStatusCode.UnprocessableContent, "validation", "checkFailed");
        AssertCheckFailed(refused, "/fields/bio", "en", "The bio has a forbidden word");
        Assert.Equal([(Guid.Parse(author), "en")], probe.Calls.ToArray());
    }

    [Fact]
    public async Task A_pointer_into_a_component_in_rich_text_is_kept()
    {
        await using var host = await StartAsync(cms => cms.AddValidator<LandingPage, LandingPageCheck>());
        var probe = Probe(host);
        var content = new JsonObject
        {
            ["type"] = "doc",
            ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
            ["content"] = new JsonArray(new JsonObject
            {
                ["type"] = "component",
                ["attrs"] = new JsonObject { ["key"] = "h1", ["componentType"] = "hero", ["fields"] = new JsonObject { ["headline"] = "H" } },
            }),
        };
        var page = await Entries.CreateAsync(host, Entries.LandingPage("home", "Home", site: "main", extra: new JsonObject { ["content"] = content }));
        probe.Pointer = "/fields/content/content/0/attrs/fields/headline";
        var refused = (await host.Authoring.PostJson($"entries/{page}/publish", new JsonObject())).Problem(HttpStatusCode.UnprocessableContent, "validation", "checkFailed");
        AssertCheckFailed(refused, probe.Pointer, null, "The pointer check reported a problem");
    }

    [Fact]
    public async Task A_check_gets_the_operations_cancellation_token_and_cancellation_stops_the_publish()
    {
        await using var host = await StartAsync(cms => cms.AddFormChecks());
        var probe = Probe(host);
        var form = await CreateFormAsync(host, Input("a", "A", "email"));
        using var cts = new CancellationTokenSource();
        probe.OnValidate = token =>
        {
            Assert.Equal(cts.Token, token);
            cts.Cancel();
            token.ThrowIfCancellationRequested();
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            host.Executor.ExecuteAsync(new PublishEntry { Entry = new EntryRef(Guid.Parse(form)) }, new ExecutionOptions(host.Actor), cts.Token));
        Assert.Equal(0L, await LivePartsAsync(host, form));
    }

    [Fact]
    public async Task An_operation_cancelled_exception_from_a_check_when_the_operation_is_not_cancelled_is_internal()
    {
        var logs = new Logs();
        await using var host = await StartAsync(cms => cms.AddFormChecks(), logs);
        var probe = Probe(host);
        var form = await CreateFormAsync(host, Input("a", "A", "email"));
        probe.Throw = new OperationCanceledException("not cancelled");
        var refused = (await PublishFormAsync(host, form)).Problem(HttpStatusCode.InternalServerError, "internal", null!);
        Assert.Equal("The entry couldn't be checked", (string?)refused["title"]);
        Assert.Equal("A publish check threw an error, so nothing was published.", (string?)refused["detail"]);
        Assert.Contains(logs.Messages, m => m.Contains("FormInputNameCheck", StringComparison.Ordinal) && m.Contains("OperationCanceledException", StringComparison.Ordinal));
        Assert.Equal(0L, await LivePartsAsync(host, form));
    }

    [Fact]
    public async Task Cancellation_between_a_checks_problems_stops_the_publish()
    {
        await using var host = await StartAsync(cms => cms.AddValidator<Form, ManyProblemsCheck>());
        var probe = Probe(host);
        var form = await CreateFormAsync(host, Input("a", "A", "email"));
        using var cts = new CancellationTokenSource();
        probe.AfterYield = () => cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            host.Executor.ExecuteAsync(new PublishEntry { Entry = new EntryRef(Guid.Parse(form)) }, new ExecutionOptions(host.Actor), cts.Token));
        Assert.Equal(0L, await LivePartsAsync(host, form));
    }

    [Fact]
    public async Task A_withheld_publish_check_problem_keeps_only_its_structure_and_fixed_text()
    {
        const string leak = "kari@example.org";
        await using var host = await StartAsync(cms => cms.AddValidator<Author, LeakyAuthorCheck>());
        var probe = Probe(host);
        var author = await CreateAuthorAsync(host, "Kari", "Writes about bikes.", leak);
        probe.Reject = true;
        var withholding = host.Actor with { WithholdsPersonalData = true };
        foreach (var (pointer, kept, keptLocale) in new[] { ("/fields/email", "/entry", (string?)null), ("/fields/name", "/fields/name", (string?)null), ("/fields/bio", "/fields/bio", "en"), ("/entry", "/entry", "en") })
        {
            probe.Pointer = pointer;
            var refused = await Assert.ThrowsAsync<ProblemException>(() =>
                host.Executor.ExecuteAsync(new PublishEntry { Entry = new EntryRef(Guid.Parse(author)) }, new ExecutionOptions(withholding), Ct));
            var problem = refused.Problem;
            Assert.DoesNotContain(leak, JsonSerializer.Serialize(problem, AroniaJson.Context.Problem), StringComparison.Ordinal);
            Assert.Equal("checkFailed", problem.Reason);
            Assert.Null(problem.Detail);
            Assert.Null(problem.Hint);
            var error = Assert.Single(problem.Errors);
            Assert.Equal(kept, error.Pointer);
            Assert.Equal("checkFailed", error.Code);
            Assert.Equal(Guid.Parse(author), error.Entry);
            Assert.Equal(keptLocale, error.Locale);
            Assert.Equal(EntryLoader.WithheldText, error.Message);
            Assert.Equal((EntryLoader.WithheldText, EntryLoader.WithheldText), (error.Title?.En, error.Title?.Nb));
            Assert.Null(error.Detail);
            Assert.Null(error.Hint);
        }
        // A person reads the check's text.
        probe.Pointer = "/fields/email";
        var own = await Assert.ThrowsAsync<ProblemException>(() =>
            host.Executor.ExecuteAsync(new PublishEntry { Entry = new EntryRef(Guid.Parse(author)) }, new ExecutionOptions(host.Actor), Ct));
        Assert.Contains(leak, own.Problem.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_withheld_publish_check_is_withheld_in_breaks_scheduled_and_changesets_validate()
    {
        const string leak = "kari@example.org";
        await using var host = await StartAsync(cms => cms.AddValidator<Author, LeakyAuthorCheck>());
        var probe = Probe(host);
        var author = await CreateAuthorAsync(host, "Kari", "Writes about bikes.", "other@example.org");
        (await PublishAuthorAsync(host, author)).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(host, "Leaky check");
        (await Cs.PatchAsync(host, author, changeset, new JsonObject { ["name"] = leak })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") }))
            .Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, author, null, new JsonObject { ["email"] = leak })).Expect(HttpStatusCode.OK);

        var withholding = host.Actor with { WithholdsPersonalData = true };
        var refused = await Assert.ThrowsAsync<ProblemException>(() =>
            host.Executor.ExecuteAsync(new PublishEntry { Entry = new EntryRef(Guid.Parse(author)) }, new ExecutionOptions(withholding), Ct));
        var problem = refused.Problem;
        Assert.Equal("breaksScheduled", problem.Reason);
        Assert.Null(problem.Detail);
        Assert.Null(problem.Hint);
        var serialized = JsonSerializer.Serialize(problem, AroniaJson.Context.Problem);
        Assert.DoesNotContain(leak, serialized, StringComparison.Ordinal);
        Assert.Contains(problem.Errors, e => e.Pointer == $"/scheduled/{changeset}");
        Assert.Contains(problem.Errors, e => e.Pointer == "/entry");
        Assert.DoesNotContain(problem.Errors, e => e.Pointer == "/fields/email");
        foreach (var error in problem.Errors)
        {
            Assert.Equal("checkFailed", error.Code);
            Assert.Equal(EntryLoader.WithheldText, error.Message);
            Assert.Equal((EntryLoader.WithheldText, EntryLoader.WithheldText), (error.Title?.En, error.Title?.Nb));
            Assert.Null(error.Detail);
            Assert.Null(error.Hint);
            if (error.Pointer == "/entry")
            {
                Assert.Equal(Guid.Parse(author), error.Entry);
                Assert.Null(error.Locale);
            }
            else
            {
                Assert.Equal($"/scheduled/{changeset}", error.Pointer);
            }
        }

        probe.Reject = true;
        var validation = await host.Executor.ExecuteAsync(new ValidateChangeset { Changeset = Guid.Parse(changeset) }, new ExecutionOptions(withholding), Ct);
        Assert.DoesNotContain(leak, JsonSerializer.Serialize(validation.Problem, AroniaJson.Context.Problem), StringComparison.Ordinal);
        Assert.NotNull(validation.Problem);
        Assert.Null(validation.Problem!.Detail);
        Assert.Null(validation.Problem.Hint);
        var listed = Assert.Single(validation.Problems);
        Assert.DoesNotContain(leak, JsonSerializer.Serialize(listed.Problem, AroniaJson.Context.Problem), StringComparison.Ordinal);
        Assert.Null(listed.Problem.Detail);
        Assert.Null(listed.Problem.Hint);
        var validationError = Assert.Single(listed.Problem.Errors);
        Assert.Equal("/entry", validationError.Pointer);
        Assert.Equal(EntryLoader.WithheldText, validationError.Message);
        Assert.Equal((EntryLoader.WithheldText, EntryLoader.WithheldText), (validationError.Title?.En, validationError.Title?.Nb));
        Assert.Null(validationError.Detail);
        Assert.Null(validationError.Hint);
    }

    [Fact]
    public async Task A_stored_changeset_failure_withholds_a_publish_checks_text()
    {
        const string leak = "kari@example.org";
        await using var host = await StartAsync(cms => cms.AddValidator<Author, LeakyAuthorCheck>());
        var probe = Probe(host);
        var author = await CreateAuthorAsync(host, "Kari", "Writes about bikes.", leak);
        (await PublishAuthorAsync(host, author)).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(host, "Failing check");
        (await Cs.PatchAsync(host, author, changeset, new JsonObject { ["name"] = "Kari N" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") }))
            .Expect(HttpStatusCode.OK);
        probe.Reject = true;
        host.Clock.Advance(TimeSpan.FromHours(1));
        await RunDueAsync(host);
        Assert.Equal("failed", await ChangesetStateAsync(host, changeset));

        var withholding = host.Actor with { WithholdsPersonalData = true };
        var view = await host.Executor.ExecuteAsync(new GetChangeset { Changeset = Guid.Parse(changeset) }, new ExecutionOptions(withholding), Ct);
        Assert.NotNull(view.Failure);
        var serialized = view.Failure!.ToJsonString();
        Assert.DoesNotContain(leak, serialized, StringComparison.Ordinal);
        Assert.Null(view.Failure["detail"]);
        Assert.Null(view.Failure["hint"]);
        var error = Assert.Single(view.Failure["errors"]!.AsArray().OfType<JsonObject>());
        Assert.Equal("/entry", (string?)error["pointer"]);
        Assert.Equal("checkFailed", (string?)error["code"]);
        Assert.Equal(EntryLoader.WithheldText, (string?)error["message"]);
        Assert.Equal((EntryLoader.WithheldText, EntryLoader.WithheldText), ((string?)error["title"]!["en"], (string?)error["title"]!["nb"]));
        Assert.Null(error["detail"]);
        Assert.Null(error["hint"]);
        Assert.Equal(Guid.Parse(author), (Guid)error["entry"]!);
        Assert.Null(error["locale"]);
    }

    [Fact]
    public async Task A_disposal_error_from_the_check_scope_is_logged_and_the_checks_result_stands()
    {
        var logs = new Logs();
        await using var host = await StartAsync(cms =>
        {
            cms.Services.AddScoped<ScopedCheckDependency>();
            cms.AddValidator<Form, ScopedFormCheck>();
        }, logs);
        var probe = Probe(host);
        var form = await CreateFormAsync(host, Input("a", "A", "email"));
        probe.Reject = true;
        probe.DisposeError = new OperationCanceledException("secret-dispose-content");
        var refused = (await PublishFormAsync(host, form)).Problem(HttpStatusCode.UnprocessableContent, "validation", "checkFailed");
        AssertCheckFailed(refused, "/fields/title", "en", "The scoped check rejected the form");
        Assert.Equal(1, probe.ScopeDependenciesDisposed);
        Assert.Contains(logs.Messages, m => m.Contains("Disposing publish check", StringComparison.Ordinal) && m.Contains("OperationCanceledException", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Messages, m => m.Contains("secret-dispose-content", StringComparison.Ordinal));

        probe.Reject = false;
        probe.DisposeError = new InvalidOperationException("secret-dispose-content");
        (await PublishFormAsync(host, form)).Expect(HttpStatusCode.OK);
        Assert.Equal(2, probe.ScopeDependenciesDisposed);
        Assert.Contains(logs.Messages, m => m.Contains("Disposing publish check", StringComparison.Ordinal) && m.Contains("InvalidOperationException", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Messages, m => m.Contains("secret-dispose-content", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_pointer_to_a_computed_field_is_kept()
    {
        await using var host = await StartAsync(cms => cms.AddValidator<Article, ArticleCheck>());
        var probe = Probe(host);
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari", "Writes about bikes."));
        var article = await Entries.CreateAsync(host, Entries.Article("seo", "Seo", author));
        probe.Pointer = "/fields/memberNoteLine";
        var refused = (await host.Authoring.PostJson($"entries/{article}/publish", new JsonObject()))
            .Problem(HttpStatusCode.UnprocessableContent, "validation", "checkFailed");
        AssertCheckFailed(refused, "/fields/memberNoteLine", "en", "The article check reported a problem", "Artikkelkontrollen rapporterte et problem");
    }

    [Fact]
    public async Task Environment_sync_sets_aside_an_entry_whose_check_throws_and_publishes_the_rest()
    {
        var blobs = Directory.CreateTempSubdirectory("aronia-publish-check-sync-throw-").FullName;
        try
        {
            await using var source = await AroniaTestHost.StartAsync<TestModel.TestModel>(
                cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(blobs).UseNetVips(),
                configuration: new Dictionary<string, string?> { ["Aronia:EnvironmentName"] = "prod" }, listen: true);
            var good = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari", "Writes about bikes."));
            var bad = await Entries.CreateAndPublishAsync(source, Entries.Author("Ola", "Writes a bio that throws."));
            await source.WaitForEventsAsync(Ct);
            var token = (await source.ExecuteAsync(new CreateToken { Name = "Sync", Scopes = ["content:read"] })).Secret!;
            await using var target = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
            {
                cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(blobs).UseNetVips()
                    .AddValidator<Author, ThrowingBioCheck>();
            }, configuration: new Dictionary<string, string?>
            {
                ["Aronia:Sync:Sources:prod:Url"] = source.Address!.ToString(),
                ["Aronia:Sync:Sources:prod:Token"] = token,
            });
            var steps = new List<JsonObject>();
            for (var i = 0; i < 50; i++)
            {
                var step = (await target.Authoring.PostJson("sync/pull", new JsonObject { ["source"] = "prod" })).Expect(HttpStatusCode.OK).Json;
                steps.Add(step);
                if ((bool?)step["more"] != true)
                {
                    break;
                }
            }
            Assert.Equal("published", (string?)steps[^1]["step"]);
            var conflicts = steps.SelectMany(s => s["conflicts"]!.AsArray().OfType<JsonObject>()).ToList();
            var conflict = Assert.Single(conflicts);
            Assert.Equal(Guid.Parse(bad), (Guid)conflict["entry"]!);
            Assert.Equal("invalid", (string?)conflict["reason"]);
            Assert.Equal("The entry couldn't be checked. It was set aside and comes again when it changes at the source or with --reset.", (string?)conflict["detail"]);
            Assert.DoesNotContain("secret-check-throw-value", conflict.ToJsonString(), StringComparison.Ordinal);
            (await target.Query.GetJson($"entries/{good}?site=docs&locale=en")).Expect(HttpStatusCode.OK);
            (await target.Query.GetJson($"entries/{bad}?site=docs&locale=en")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        }
        finally
        {
            try
            {
                Directory.Delete(blobs, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task A_joint_due_plan_is_logged_with_its_code_reason_and_changeset_but_not_the_check_text()
    {
        var logs = new Logs(LogLevel.Information);
        await using var host = await StartAsync(cms => cms.AddValidator<LandingPage, LandingPageCheck>(), logs, minimum: LogLevel.Information);
        var at = host.Clock.GetUtcNow().AddHours(1);
        var ending = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("ending", "Ending", site: "docs"));
        (await host.Authoring.PostJson($"entries/{ending}/publish-until", new JsonObject
        {
            ["publishUntil"] = at.ToString("O"),
            ["target"] = "shared",
        })).Expect(HttpStatusCode.OK);
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("checked", "Home", site: "main"));
        var later = await Cs.CreateAsync(host, "Later");
        (await Cs.PatchAsync(host, page, later, new JsonObject { ["summary"] = "Other" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{later}/schedule", new JsonObject { ["publishAt"] = at.AddHours(1).ToString("O") })).Expect(HttpStatusCode.OK);
        var due = await Cs.CreateAsync(host, "Due");
        (await Cs.PatchAsync(host, page, due, new JsonObject { ["heading"] = "Same" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{due}/schedule", new JsonObject { ["publishAt"] = at.ToString("O") })).Expect(HttpStatusCode.OK);
        await Database.ExecuteAsync(host, TestDb.Either(
            "UPDATE aronia.drafts SET data = jsonb_set(data, '{summary}', $3::jsonb) WHERE changeset_id = $1::uuid AND entry_id = $2::uuid",
            "UPDATE drafts SET data = json_set(data, '$.summary', json($3)) WHERE changeset_id = $1 AND entry_id = $2"),
            Guid.Parse(later), Guid.Parse(page), JsonValue.Create("Same")!.ToJsonString());

        host.Clock.Advance(TimeSpan.FromHours(1));
        await RunDueAsync(host);

        var message = Assert.Single(logs.Messages, m => m.Contains("refused together", StringComparison.Ordinal));
        Assert.Contains(due, message, StringComparison.Ordinal);
        Assert.Contains("validation", message, StringComparison.Ordinal);
        Assert.Contains("breaksScheduled", message, StringComparison.Ordinal);
        Assert.DoesNotContain("The heading is the same as the summary.", message, StringComparison.Ordinal);
        Assert.DoesNotContain("Make the heading and the summary different.", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_internal_problem_publishing_a_changeset_with_several_entries_gets_no_validate_hint()
    {
        var logs = new Logs();
        await using var host = await StartAsync(cms => cms.AddFormChecks(), logs);
        var probe = Probe(host);
        var form = await CreateFormAsync(host, Input("a", "A", "email"));
        (await PublishFormAsync(host, form)).Expect(HttpStatusCode.OK);
        var author = await CreateAuthorAsync(host, "Kari", "Writes about bikes.");
        (await PublishAuthorAsync(host, author)).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(host, "Two entries, one throws");
        (await Cs.PatchAsync(host, form, changeset, new JsonObject { ["title"] = "Changed form" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, author, changeset, new JsonObject { ["bio"] = "Changed bio" })).Expect(HttpStatusCode.OK);
        probe.Throw = new InvalidOperationException("secret-multi-entry");
        var refused = (await host.Authoring.PostJson($"changesets/{changeset}/publish", new JsonObject()))
            .Problem(HttpStatusCode.InternalServerError, "internal", null!);
        Assert.Equal("The entry couldn't be checked", (string?)refused["title"]);
        Assert.Equal("A publish check threw an error, so nothing was published.", (string?)refused["detail"]);
        Assert.Equal("Check the host's log for the error, then publish again.", (string?)refused["hint"]);
        Assert.DoesNotContain("changesets.validate lists every problem", refused.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain(logs.Messages, m => m.Contains("secret-multi-entry", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Entries_get_withholds_a_stored_check_failure_on_a_type_without_personal_data()
    {
        const string leak = "kari@example.org";
        await using var host = await StartAsync();
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var stored = new Problem
        {
            Code = ProblemCode.Validation,
            Reason = "breaksScheduled",
            Title = "The change would break a scheduled changeset",
            Detail = $"The changeset would fail when it comes due: Bad email {leak}",
            Errors = [new("/scheduled/1", "checkFailed", $"Bad email {leak}")
            {
                Title = new LocalizedText($"Bad email {leak}"),
                Detail = $"Detail: {leak}",
                Hint = $"Hint: {leak}",
            }],
            Extensions = new JsonObject { ["cause"] = new JsonObject { ["code"] = "validation", ["reason"] = "checkFailed" } },
        };
        await Database.ExecuteAsync(host, TestDb.Either(
            "UPDATE aronia.parts SET publish_until_failure = $2::jsonb WHERE entry_id = $1::uuid AND locale = ''",
            "UPDATE parts SET publish_until_failure = json($2) WHERE entry_id = $1 AND locale = ''"),
            Guid.Parse(page), JsonSerializer.Serialize(stored, AroniaJson.Context.Problem));
        var withholding = host.Actor with { WithholdsPersonalData = true };

        var read = await host.Executor.ExecuteAsync(new GetEntry { Entry = new EntryRef(Guid.Parse(page)) }, new ExecutionOptions(withholding), Ct);
        Assert.NotNull(read.Sys.PublishUntilFailed);
        var failure = read.Sys.PublishUntilFailed!.ToJsonString();
        Assert.DoesNotContain(leak, failure, StringComparison.Ordinal);
        Assert.Null(read.Sys.PublishUntilFailed["detail"]);
        Assert.Null(read.Sys.PublishUntilFailed["hint"]);
        var error = Assert.Single(read.Sys.PublishUntilFailed["errors"]!.AsArray().OfType<JsonObject>());
        Assert.Equal(EntryLoader.WithheldText, (string?)error["message"]);
        Assert.Null(error["detail"]);
        Assert.Null(error["hint"]);

        var found = await host.Executor.ExecuteAsync(new FindEntries { Type = ["landingPage"] }, new ExecutionOptions(withholding), Ct);
        var summary = Assert.Single(found.Items);
        Assert.NotNull(summary.PublishUntilFailed);
        Assert.DoesNotContain(leak, summary.PublishUntilFailed!.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal(failure, summary.PublishUntilFailed.ToJsonString());
    }

    [Fact]
    public async Task A_withholding_actor_keeps_a_non_personal_types_check_text_in_breaks_scheduled()
    {
        await using var host = await StartAsync(cms => cms.AddValidator<LandingPage, LandingPageCheck>());
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var changeset = await Cs.CreateAsync(host, "Repeat the heading");
        (await Cs.PatchAsync(host, page, changeset, new JsonObject { ["summary"] = "Same" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") }))
            .Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, page, null, new JsonObject { ["heading"] = "Same" })).Expect(HttpStatusCode.OK);
        var withholding = host.Actor with { WithholdsPersonalData = true };
        var refused = await Assert.ThrowsAsync<ProblemException>(() =>
            host.Executor.ExecuteAsync(new PublishEntry { Entry = new EntryRef(Guid.Parse(page)) }, new ExecutionOptions(withholding), Ct));
        var problem = refused.Problem;
        Assert.Equal("breaksScheduled", problem.Reason);
        Assert.Contains("The heading is the same as the summary.", problem.Detail, StringComparison.Ordinal);
        Assert.Contains(problem.Errors, e => e.Pointer == "/fields/heading" && e.Code == "checkFailed" && e.Message == "The heading repeats the summary");
        Assert.DoesNotContain(problem.Errors, e => e.Message == EntryLoader.WithheldText);
    }

    [Fact]
    public async Task Checks_keep_distinct_problems_at_one_invariant_pointer_and_language()
    {
        await using var host = await StartAsync(cms => cms
            .AddValidator<Form, TwoProblemsFormCheck>()
            .AddValidator<Form, ExtraFormNameCheck>());
        var probe = Probe(host);
        var form = await CreateFormAsync(host, Input("a", "A"), Input("b", "B"));
        (await AddLocaleAsync(host, form, "nb", new JsonObject
        {
            ["title"] = "Skjema",
            ["inputs"] = new JsonArray(Input("a", "A"), Input("b", "B")),
        })).Expect(HttpStatusCode.Created);

        var refused = (await PublishFormAsync(host, form)).Problem(HttpStatusCode.UnprocessableContent, "validation", "checkFailed");
        var errors = refused["errors"]!.AsArray().OfType<JsonObject>()
            .Select(e => ((string?)e["pointer"], (string?)e["message"], (string?)e["locale"])).ToList();
        Assert.Equal([
            ("/fields/inputs/1/fields/name", "Must be unique.", null),
            ("/fields/inputs/1/fields/name", "Must be lower case.", null),
            ("/fields/inputs/1/fields/name", "The name is reserved.", null),
        ], errors);
        Assert.Equal("Must be unique. Must be lower case. The name is reserved.", (string?)refused["detail"]);
        Assert.DoesNotContain("..", (string?)refused["detail"], StringComparison.Ordinal);
        Assert.Equal(2, probe.Ran.Count(r => r == "two-problems-form"));
        Assert.Equal(2, probe.Ran.Count(r => r == "extra-form-name"));
    }

    [Fact]
    public async Task Checks_keep_distinct_problems_at_one_field_on_a_type_without_languages()
    {
        await using var host = await StartAsync(cms => cms
            .AddValidator<LandingPage, TwoProblemsLandingPageCheck>()
            .AddValidator<LandingPage, ExtraLandingPageCheck>());
        var probe = Probe(host);
        var page = await Entries.CreateAsync(host, Entries.LandingPage("home", "Home", site: "main"));

        var refused = (await host.Authoring.PostJson($"entries/{page}/publish", new JsonObject()))
            .Problem(HttpStatusCode.UnprocessableContent, "validation", "checkFailed");
        var errors = refused["errors"]!.AsArray().OfType<JsonObject>()
            .Select(e => ((string?)e["pointer"], (string?)e["message"], (string?)e["locale"])).ToList();
        Assert.Equal([
            ("/fields/heading", "The heading must be unique.", null),
            ("/fields/heading", "The heading must be lower case.", null),
            ("/fields/heading", "The heading is reserved.", null),
        ], errors);
        Assert.Equal("The heading must be unique. The heading must be lower case. The heading is reserved.", (string?)refused["detail"]);
        Assert.DoesNotContain("..", (string?)refused["detail"], StringComparison.Ordinal);
        Assert.Equal(1, probe.Ran.Count(r => r == "two-problems-page"));
        Assert.Equal(1, probe.Ran.Count(r => r == "extra-page"));
    }

    [Fact]
    public async Task A_key_pointer_is_invariant_across_languages()
    {
        await using var host = await StartAsync(cms => cms.AddFormChecks());
        var probe = Probe(host);
        var form = await CreateFormAsync(host, Input("a", "A", "email"));
        (await AddLocaleAsync(host, form, "nb", new JsonObject
        {
            ["title"] = "Skjema",
            ["inputs"] = new JsonArray(Input("a", "A", "email")),
        })).Expect(HttpStatusCode.Created);
        probe.Pointer = "/fields/inputs/0/key";
        var refused = (await PublishFormAsync(host, form)).Problem(HttpStatusCode.UnprocessableContent, "validation", "checkFailed");
        AssertCheckFailed(refused, "/fields/inputs/0/key", null, "The pointer check reported a problem");
        Assert.Equal(2, probe.Calls.Count);
    }
}
