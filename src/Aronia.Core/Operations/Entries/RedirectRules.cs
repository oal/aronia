using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Content;

namespace Aronia.Operations.Entries;

/// <summary>
/// The rules a manual redirect's <c>to</c> and <c>status</c> share between publishing and the warnings of a draft write
/// (docs/spec/03-content-model.md#routes): 410 is gone and has no target; the other statuses need one.
/// </summary>
internal static class RedirectRules
{
    public const int Gone = 410;

    /// <summary>The redirect's status code: 301 unless <c>status</c> is set.</summary>
    public static int Status(JsonObject fields) =>
        fields["status"] is JsonValue status && status.GetValueKind() == JsonValueKind.Number ? (int)FieldValues.AsDouble(status) : 301;

    /// <summary>Whether the redirect answers 410 Gone rather than sending visitors elsewhere.</summary>
    public static bool IsGone(JsonObject fields) => Status(fields) == Gone;

    /// <summary>Whether <c>to</c> is set (as a link).</summary>
    public static bool HasTarget(JsonObject fields) => fields["to"] is JsonObject;

    /// <summary>Why the status isn't one a redirect takes, or null when it is.</summary>
    public static RedirectProblem? StatusProblem(JsonObject fields)
    {
        var status = Status(fields);
        return status is 301 or 302 or 307 or 308 or Gone
            ? null
            : new RedirectProblem("fieldInvalid", "/fields/status", $"'status' is {status}; a redirect is 301, 302, 307, 308 or 410.");
    }

    /// <summary>Why <c>to</c> doesn't fit the status: missing when the redirect sends visitors elsewhere, or set for 410.</summary>
    public static RedirectProblem? TargetProblem(JsonObject fields)
    {
        var status = Status(fields);
        return status switch
        {
            Gone when HasTarget(fields) => new RedirectProblem("fieldInvalid", "/fields/to",
                "'to' is set, but a redirect with status 410 (gone) has no target. Clear 'to' or leave it out."),
            Gone => null,
            _ when !HasTarget(fields) => new RedirectProblem("requiredMissing", "/fields/to",
                "'to' is required to publish a redirect that isn't 410 (gone)."),
            _ => null,
        };
    }

    /// <summary>The first problem with the redirect's status or target, or null when both are in order.</summary>
    public static RedirectProblem? Problem(JsonObject fields) => StatusProblem(fields) ?? TargetProblem(fields);

    /// <summary>Whether a reference is a redirect's link to its target, which is required while the redirect isn't gone.</summary>
    public static bool IsTargetReference(ReferenceOccurrence reference) => reference.Kind == ReferenceKind.Link && reference.Path == "to";

    /// <summary>Whether a stored redirect's target reference must keep its target live: 410 has none to keep.</summary>
    public static bool TargetRequired(JsonObject fields) => !IsGone(fields) && HasTarget(fields);
}

/// <summary>A problem with a manual redirect's <c>status</c> or <c>to</c>: the draft warning's code, pointer and message, and publishing's error.</summary>
internal sealed record RedirectProblem(string Code, string Pointer, string Message);
