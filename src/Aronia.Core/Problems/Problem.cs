using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Aronia.Problems;

/// <summary>
/// A typed problem: the domain core's error shape, rendered by every surface (RFC 9457 problem details over HTTP,
/// exit codes in the CLI, tool errors in MCP). <see cref="Reason"/> comes from the typed enum for its
/// <see cref="Code"/>.
/// </summary>
public sealed record Problem
{
    public required ProblemCode Code { get; init; }

    /// <summary>The reason in camelCase, from the typed enum for <see cref="Code"/>.</summary>
    public string? Reason { get; init; }

    public required string Title { get; init; }

    public string? Detail { get; init; }

    /// <summary>What a person or an agent should do next.</summary>
    public string? Hint { get; init; }

    /// <summary>A machine-applicable next step: an operation with its input.</summary>
    public ProblemFix? Fix { get; init; }

    public IReadOnlyList<ProblemError> Errors { get; init; } = [];

    /// <summary>Values specific to the problem, such as the conflicting fields.</summary>
    public JsonObject? Extensions { get; init; }

    /// <summary>The entry type its fields are of, where one entry's fields are the problem: what finds the field's rules. Not on the wire.</summary>
    internal string? EntryType { get; init; }

    /// <summary>
    /// The site of the entry the problem is about, where publishing names one: an actor who doesn't read the site gets the problem
    /// without what it says of the entry (<c>EntryLoader.Withhold</c>). Null for an entry of no site. Not on the wire.
    /// </summary>
    internal string? EntrySite { get; init; }

    /// <summary>The HTTP status: the code's (<see cref="ProblemCodeExtensions.HttpStatus"/>) unless a surface sets a more
    /// specific one (405 for a <c>usage</c> problem about the method).</summary>
    [JsonIgnore]
    public int Status
    {
        get => _status ?? Code.HttpStatus();
        init => _status = value;
    }

    private readonly int? _status;
}

/// <summary>
/// A field-scoped problem, addressed by JSON Pointer. Publishing's field problems also name the <see cref="Entry"/> and,
/// for a variant's field, the <see cref="Locale"/> (M12-A: the admin links each to its field), written only when set.
/// </summary>
public sealed record ProblemError(string Pointer, string Code, string Message)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? Entry { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Locale { get; init; }

    /// <summary>
    /// The other entry the problem is about: for <c>requiredRefNotLive</c> the referenced entry, and for <c>parentNotLive</c> the
    /// parent page, that must be live first (publish it before, or with, the entry that has the problem). <see cref="Locale"/>
    /// is then the locale it isn't live in. For <c>targetLanguageMissing</c>, the target that must get the language
    /// (<c>entries.addLocale</c>). For <c>referenced</c> and <c>liveChildren</c>, the live entry that stands in the way, and the
    /// locale it is live in.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? Target { get; init; }

    /// <summary>
    /// A publish check's title in English and Norwegian (<c>checkFailed</c> errors): the admin shows it in its UI
    /// language. Null for the core's own errors and omitted from the wire.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LocalizedText? Title { get; init; }

    /// <summary>A publish check error's longer explanation in English (<c>checkFailed</c> errors only); omitted from the wire when null.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Detail { get; init; }

    /// <summary>A publish check error's hint in English (<c>checkFailed</c> errors only); omitted from the wire when null.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Hint { get; init; }
}

/// <summary>A machine-applicable next step.</summary>
public sealed record ProblemFix(string Operation, JsonObject Input);

/// <summary>The small, stable set of problem codes.</summary>
[JsonConverter(typeof(ProblemCodeConverter))]
public enum ProblemCode
{
    Usage,
    Unauthenticated,
    Refused,
    NotFound,
    Conflict,
    Validation,
    NeedsConfirmation,
    RateLimited,
    Unavailable,
    Internal,
}

public static class ProblemCodeExtensions
{
    /// <summary>The wire name: <c>not_found</c>, <c>needs_confirmation</c> and so on.</summary>
    public static string WireName(this ProblemCode code) => code switch
    {
        ProblemCode.Usage => "usage",
        ProblemCode.Unauthenticated => "unauthenticated",
        ProblemCode.Refused => "refused",
        ProblemCode.NotFound => "not_found",
        ProblemCode.Conflict => "conflict",
        ProblemCode.Validation => "validation",
        ProblemCode.NeedsConfirmation => "needs_confirmation",
        ProblemCode.RateLimited => "rate_limited",
        ProblemCode.Unavailable => "unavailable",
        _ => "internal",
    };

    public static int HttpStatus(this ProblemCode code) => code switch
    {
        ProblemCode.Usage => 400,
        ProblemCode.Unauthenticated => 401,
        ProblemCode.Refused => 403,
        ProblemCode.NotFound => 404,
        ProblemCode.Conflict => 409,
        ProblemCode.Validation => 422,
        ProblemCode.NeedsConfirmation => 428,
        ProblemCode.RateLimited => 429,
        ProblemCode.Unavailable => 503,
        _ => 500,
    };

    public static ProblemCode? FromWireName(string name)
    {
        foreach (var code in Enum.GetValues<ProblemCode>())
        {
            if (code.WireName() == name)
            {
                return code;
            }
        }
        return null;
    }
}

internal sealed class ProblemCodeConverter : JsonConverter<ProblemCode>
{
    public override ProblemCode Read(ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert, System.Text.Json.JsonSerializerOptions options) =>
        ProblemCodeExtensions.FromWireName(reader.GetString() ?? "") ?? ProblemCode.Internal;

    public override void Write(System.Text.Json.Utf8JsonWriter writer, ProblemCode value, System.Text.Json.JsonSerializerOptions options) =>
        writer.WriteStringValue(value.WireName());
}

/// <summary>Thrown by the domain core to stop an operation with a typed problem.</summary>
public sealed class ProblemException(Problem problem) : Exception(problem.Detail ?? problem.Title)
{
    public Problem Problem { get; } = problem;

    /// <summary>
    /// The entry the problem is about, when publishing validated several entries at once (the publishing pipeline
    /// names it): what lets environment sync set one bad entry aside and publish the rest. Not on the wire.
    /// </summary>
    public Guid? Entry { get; init; }

    /// <summary>
    /// What the operation decided by changed while it ran, so it is rolled back and runs again from the start, as after a
    /// deadlock; this is the answer only when that keeps happening. Not on the wire.
    /// </summary>
    public bool RunAgain { get; init; }

    /// <summary>
    /// Planning an entry's routes raised it (<c>Routing.PlanAsync</c>): a path that is taken or reserved, or a value a URL
    /// pattern needs, for a page of this type in this site. A scheduled changeset whose page fails so while a schema plan
    /// recomputes that type's or site's routes fails by the plan. Not on the wire.
    /// </summary>
    internal (string Type, string? Site)? RoutesOf { get; init; }

    /// <summary>The route a refusal of a reserved address is about (<c>addressReserved</c>): its locale and kind (canonical or fallback). Not on the wire.</summary>
    internal (string Locale, string Kind)? ReservedRoute { get; init; }
}
