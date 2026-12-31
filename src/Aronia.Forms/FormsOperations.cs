using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using Aronia.Json;
using Aronia.Media;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Forms;

/// <summary>The module's catalog: the generator fills in Descriptors and AddHandlers.</summary>
[OperationCatalog(Module = "forms")]
public static partial class FormsOperations;

/// <summary>The most submissions one call changes or deletes.</summary>
public static class FormSubmissionLimits
{
    public const int MaxChanged = 1_000;
}

[McpTool("list_forms", Title = "List forms", Description = "List the site's forms with how many submissions each has, how many are unhandled and how many are spam. Submissions and unhandled leave out suspected spam, which spam counts. A deleted form stays in the list while it still has submissions, under the title its latest submission kept.")]
[Operation("forms.list", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "List the forms with how many submissions each has, how many are unhandled and how many are spam. Submissions and unhandled leave out suspected spam, which spam counts. A deleted form stays in the list under the title its latest submission kept while it still has submissions, and each says whether it is live.")]
[HttpEndpoint("GET", "forms")]
[OperationExample("Every form", "{}")]
[OperationReasons(RefusedReason.MissingPermission)]
public sealed record ListForms : IOperation<FormList>;

/// <summary>What a caller may open of a form's submissions.</summary>
[JsonConverter(typeof(CamelCaseEnumConverter<FormSummaryAccess>))]
public enum FormSummaryAccess
{
    /// <summary>The caller may open no submissions of the form.</summary>
    None,

    /// <summary>The caller may open submissions in some languages only, so not the whole form, export or recipients.</summary>
    Locales,

    /// <summary>The caller may open the whole form: every submission, its export and its recipients.</summary>
    Whole,
}

/// <summary>One form in the list. Counts and whether it has recipients are absent where the reader's limits leave the form out.</summary>
public sealed record FormSummary(Guid Id, string? Site, string Title, bool Live, bool Deleted, FormSummaryAccess Access,
    long? Submissions, long? Unhandled, long? Spam, bool HasRecipients);

public sealed record FormList(IReadOnlyList<FormSummary> Items, bool EmailSender);

[Operation("forms.listSubmissions", Effect = Effect.Read, Scope = Scopes.FormsRead, NoAgents = true,
    Summary = "List a form's submissions across languages, newest first, a page at a time, with optional filters for spam and handled state. A cursor belongs to its filters. Each submission says when it will be deleted. Agents may not run it.")]
[HttpEndpoint("GET", "forms/{form}/submissions")]
[OperationExample("A form's submissions", """{ "form": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" }""")]
[OperationExample("Only spam", """{ "form": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "spam": true }""")]
[OperationReasons(NotFoundReason.Entry, NotFoundReason.Submission, UsageReason.BadInput, UsageReason.BadCursor, RefusedReason.MissingPermission, RefusedReason.AgentNotAllowed)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ListFormSubmissions : IOperation<FormSubmissionList>, IValidatableOperation
{
    /// <summary>The form whose submissions are listed.</summary>
    public required Guid Form { get; init; }

    /// <summary>Only suspected spam (true) or only what isn't (false); both when left out.</summary>
    public bool? Spam { get; init; }

    /// <summary>Only handled (true) or only unhandled (false); both when left out. The inbox asks for unhandled by default.</summary>
    public bool? Handled { get; init; }

    /// <summary>How many per page: 1 to 100, default 20.</summary>
    [Range(1, 100)]
    public int? Limit { get; init; }

    /// <summary>The <c>next</c> of the previous page, unchanged.</summary>
    public string? Cursor { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        if (Limit is < 1 or > 100)
        {
            yield return new ProblemError("/limit", "badInput", "between 1 and 100");
        }
    }
}

public sealed record FormSubmissionList(IReadOnlyList<FormSubmissionSummary> Items, string? Next, bool EmailSender, bool HasRecipients);

public sealed record FormSubmissionSummary(
    Guid Id,
    Guid Form,
    string Site,
    string FormTitle,
    string Locale,
    DateTimeOffset ReceivedAt,
    DateTimeOffset DeleteAt,
    bool Spam,
    bool Handled,
    ActorView? HandledBy,
    DateTimeOffset? HandledAt,
    IReadOnlyList<FormSubmissionSummaryItem> Summary,
    FormEmailFailure? EmailFailure);

[Operation("forms.getSubmission", Effect = Effect.Read, Scope = Scopes.FormsRead, NoAgents = true,
    Summary = "Read one of a form's submissions: its answers with the labels they had, when it was received and will be deleted, and whether it is handled or spam. Agents may not run it.")]
[HttpEndpoint("GET", "forms/{form}/submissions/{submission}")]
[OperationExample("Read a submission", """{ "form": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "submission": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01" }""")]
[OperationReasons(NotFoundReason.Entry, NotFoundReason.Submission, RefusedReason.MissingPermission, RefusedReason.AgentNotAllowed)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GetFormSubmission : IOperation<FormSubmissionView>
{
    /// <summary>The form the submission belongs to.</summary>
    public required Guid Form { get; init; }

    /// <summary>The submission's id.</summary>
    public required Guid Submission { get; init; }
}

/// <summary>One submission, for reading. A submission outside the actor's grant answers as one that doesn't exist.</summary>
public sealed record FormSubmissionView(
    Guid Id,
    Guid Form,
    string Site,
    string Locale,
    string FormTitle,
    IReadOnlyList<FormSubmissionAnswer> Answers,
    DateTimeOffset ReceivedAt,
    DateTimeOffset DeleteAt,
    bool Spam,
    bool Handled,
    ActorView? HandledBy,
    DateTimeOffset? HandledAt,
    string SuccessMessage,
    string? SuccessPage,
    IReadOnlyList<FormSubmissionSummaryItem> Summary,
    FormEmailFailure? EmailFailure);

[Operation("forms.exportSubmissions", Effect = Effect.Read, Scope = Scopes.FormsRead, NoAgents = true,
    Summary = "Export a form's submissions as CSV: one row per submission, one column per input as it was, with an input's name as header or else its label. Cells a spreadsheet would read as a formula are made plain text. Agents may not run it.")]
[HttpEndpoint("GET", "forms/{form}/submissions/export")]
[OperationExample("Export a form's submissions", """{ "form": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" }""")]
[OperationExample("Export only spam", """{ "form": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "spam": true }""")]
[OperationReasons(NotFoundReason.Entry, RefusedReason.MissingPermission, RefusedReason.AgentNotAllowed)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExportFormSubmissions : IOperation<FormSubmissionExport>
{
    /// <summary>The form whose submissions are exported.</summary>
    public required Guid Form { get; init; }

    /// <summary>Only suspected spam (true) or only what isn't (false); both when left out.</summary>
    public bool? Spam { get; init; }
}

/// <summary>
/// The export's result: over HTTP the CSV file itself (<see cref="IFileResult"/>), streamed a batch of rows at a time.
/// Serialized by a surface that doesn't stream, it holds only the form's id.
/// </summary>
public sealed record FormSubmissionExport(Guid Form) : IFileResult
{
    [JsonIgnore]
    public Func<CancellationToken, Task<AssetResponse>> Open { get; init; } = _ => throw new InvalidOperationException("No export to open.");
}

[Operation("forms.setHandled", Effect = Effect.Write, Scope = Scopes.FormsRead, NoAgents = true,
    Summary = "Mark a form's submissions as handled, or take that back. The result holds only the ids changed and their count. Agents may not run it.")]
[HttpEndpoint("POST", "forms/{form}/submissions/handled")]
[OperationExample("Mark handled", """{ "form": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "submissions": ["0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01"] }""")]
[OperationExample("Take it back", """{ "form": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "submissions": ["0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01"], "handled": false }""")]
[OperationReasons(NotFoundReason.Entry, NotFoundReason.Submission, UsageReason.BadInput, RefusedReason.MissingPermission, RefusedReason.AgentNotAllowed)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SetFormSubmissionsHandled : IOperation<FormSubmissionChanges>
{
    /// <summary>The form the submissions belong to.</summary>
    public required Guid Form { get; init; }

    /// <summary>The submissions to mark; at most 1 000.</summary>
    [MaxItems(FormSubmissionLimits.MaxChanged)]
    public required IReadOnlyList<Guid> Submissions { get; init; }

    /// <summary>True (the default) marks them handled; false takes that back.</summary>
    public bool? Handled { get; init; }
}

[Operation("forms.setSpam", Effect = Effect.Write, Scope = Scopes.FormsRead, NoAgents = true,
    Summary = "Move a form's submissions into spam or out of it. Spam is deleted at the earlier of the normal time and 7 days after marking, and marking it again does not extend that; not spam restores the normal time. The result holds only the ids changed and their count. Agents may not run it.")]
[HttpEndpoint("POST", "forms/{form}/submissions/spam")]
[OperationExample("Mark as spam", """{ "form": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "submissions": ["0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01"], "spam": true }""")]
[OperationExample("Say it isn't spam", """{ "form": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "submissions": ["0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01"], "spam": false }""")]
[OperationReasons(NotFoundReason.Entry, NotFoundReason.Submission, UsageReason.BadInput, RefusedReason.MissingPermission, RefusedReason.AgentNotAllowed)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SetFormSubmissionsSpam : IOperation<FormSubmissionChanges>
{
    /// <summary>The form the submissions belong to.</summary>
    public required Guid Form { get; init; }

    /// <summary>The submissions to move; at most 1 000.</summary>
    [MaxItems(FormSubmissionLimits.MaxChanged)]
    public required IReadOnlyList<Guid> Submissions { get; init; }

    /// <summary>True (the default) moves them into spam; false moves them out.</summary>
    public bool? Spam { get; init; }
}

[Operation("forms.deleteSubmissions", Effect = Effect.Destructive, Scope = Scopes.FormsRead, Destructive = true, NoAgents = true,
    Summary = "Delete a form's submissions now. It can't be undone. The result holds only the ids removed and their count. Agents may not run it.")]
[HttpEndpoint("POST", "forms/{form}/submissions/delete")]
[OperationExample("Delete a submission", """{ "form": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "submissions": ["0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01"] }""")]
[OperationReasons(NotFoundReason.Entry, NotFoundReason.Submission, UsageReason.BadInput, RefusedReason.MissingPermission, RefusedReason.AgentNotAllowed)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DeleteFormSubmissions : IOperation<FormSubmissionChanges>
{
    /// <summary>The form the submissions belong to.</summary>
    public required Guid Form { get; init; }

    /// <summary>The submissions to delete; at most 1 000.</summary>
    [MaxItems(FormSubmissionLimits.MaxChanged)]
    public required IReadOnlyList<Guid> Submissions { get; init; }
}

/// <summary>What a change to submissions did: the ids changed and how many (ids and counts only, never an answer).</summary>
public sealed record FormSubmissionChanges(Guid Form, IReadOnlyList<Guid> Submissions, long Changed);

[Operation("forms.getRecipients", Effect = Effect.Read, Scope = Scopes.FormsRead, NoAgents = true,
    Summary = "The email addresses a form passes its submissions on to. Agents may not run it.")]
[HttpEndpoint("GET", "forms/{form}/recipients")]
[OperationExample("A form's recipients", """{ "form": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" }""")]
[OperationReasons(NotFoundReason.Entry, RefusedReason.MissingPermission, RefusedReason.AgentNotAllowed)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GetFormRecipients : IOperation<FormRecipients>
{
    /// <summary>The form whose recipients are read.</summary>
    public required Guid Form { get; init; }
}

/// <summary>A form's recipients. Reading them takes forms.readSubmissions.</summary>
public sealed record FormRecipients(Guid Form, string? Site, IReadOnlyList<string> Recipients);

[Operation("forms.setRecipients", Effect = Effect.Write, Scope = Scopes.FormsRead, NoAgents = true,
    Summary = "Replace the email addresses a form passes its submissions on to: at most 50 plain email addresses, applied at once. With expected, the list the caller read, it refuses with a conflict if the stored list differs (whatever the order). The event log records who changed them, never the addresses. Agents may not run it.")]
[HttpEndpoint("PUT", "forms/{form}/recipients")]
[OperationExample("Set two recipients", """{ "form": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "recipients": ["owner@example.com", "backup@example.com"] }""")]
[OperationExample("Set recipients only if unchanged", """{ "form": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "recipients": ["owner@example.com"], "expected": ["owner@example.com", "backup@example.com"] }""")]
[OperationExample("Clear the recipients", """{ "form": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "recipients": [] }""")]
[OperationReasons(NotFoundReason.Entry, UsageReason.BadInput, ConflictReason.ConcurrentChange, RefusedReason.MissingPermission, RefusedReason.AgentNotAllowed)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SetFormRecipients : IOperation<FormRecipientsChanged>, IValidatableOperation
{
    /// <summary>The form whose recipients are changed.</summary>
    public required Guid Form { get; init; }

    /// <summary>The new recipients: at most 50 plain email addresses. An empty list removes them all.</summary>
    [MaxItems(50)]
    public required IReadOnlyList<string> Recipients { get; init; }

    /// <summary>The recipients the caller read. When the stored list differs from it (whatever the order), the call is refused as a conflict. Left out, no check is made.</summary>
    public IReadOnlyList<string>? Expected { get; init; }

    public IEnumerable<ProblemError> Validate() => FormsRecipients.Check(Recipients);
}

/// <summary>What setting recipients did: the form and how many recipients it has. Never an address.</summary>
public sealed record FormRecipientsChanged(Guid Form, int Count);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.Never, NumberHandling = JsonNumberHandling.Strict,
    RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true, AllowTrailingCommas = false, ReadCommentHandling = JsonCommentHandling.Disallow,
    Converters = [typeof(UtcInstantConverter)])]
[JsonSerializable(typeof(ListForms))]
[JsonSerializable(typeof(FormList))]
[JsonSerializable(typeof(ListFormSubmissions))]
[JsonSerializable(typeof(FormSubmissionList))]
[JsonSerializable(typeof(GetFormSubmission))]
[JsonSerializable(typeof(FormSubmissionView))]
[JsonSerializable(typeof(ExportFormSubmissions))]
[JsonSerializable(typeof(FormSubmissionExport))]
[JsonSerializable(typeof(SetFormSubmissionsHandled))]
[JsonSerializable(typeof(FormSubmissionChanges))]
[JsonSerializable(typeof(SetFormSubmissionsSpam))]
[JsonSerializable(typeof(DeleteFormSubmissions))]
[JsonSerializable(typeof(GetFormRecipients))]
[JsonSerializable(typeof(FormRecipients))]
[JsonSerializable(typeof(SetFormRecipients))]
[JsonSerializable(typeof(FormRecipientsChanged))]
[JsonSerializable(typeof(FormRecipientsChangedPayload))]
[JsonSerializable(typeof(FormSubmittedPayload))]
[JsonSerializable(typeof(FormSubmissionEmailInput))]
[JsonSerializable(typeof(FormEmailFailure))]
[JsonSerializable(typeof(FormSubmissionAnswer))]
[JsonSerializable(typeof(FormSubmissionSummaryItem))]
[JsonSerializable(typeof(FormSummaryAccess))]
public sealed partial class FormsJsonContext : JsonSerializerContext;
