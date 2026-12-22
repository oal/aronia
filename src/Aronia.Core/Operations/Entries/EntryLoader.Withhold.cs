using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aronia.Content;
using Aronia.Events;
using Aronia.Jobs;
using Aronia.Json;
using Aronia.Operations.Changesets;
using Aronia.Operations.Runs;
using Aronia.Plans;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Sync;
using Aronia.Webhooks;

namespace Aronia.Operations.Entries;

/// <summary>
/// What an actor that <see cref="Actor.WithholdsPersonalData"/> gets instead of a <c>[PersonalData]</c> field's values
/// (docs/spec/08-agents.md#personal-data). The executor runs every result and every problem through it, so a result type
/// that carries field values is a case here (<c>WithheldResultTests</c> lists them).
/// </summary>
internal static partial class EntryLoader
{
    /// <summary>
    /// For an actor that <see cref="Actor.WithholdsPersonalData"/> (the admin assistant's, docs/spec/08-agents.md#personal-data):
    /// takes the values of the type's <c>[PersonalData]</c> fields (an entry type's own fields only, ARN0028) out of
    /// <paramref name="fields"/>, under an earlier key too, and returns the fields' keys, so the reader knows they exist and
    /// hold a value; null when nothing was withheld. A field without a value stays as it is (there is nothing to withhold).
    /// Nothing stands in for a value, so nothing can be written back: writes are patches, and a field a patch doesn't name
    /// keeps its value.
    /// </summary>
    public static IReadOnlyList<string>? Withhold(Actor actor, ContentTypeSchema type, JsonObject fields)
    {
        if (!actor.WithholdsPersonalData || !type.HoldsPersonalData)
        {
            return null;
        }
        List<string>? withheld = null;
        foreach (var key in fields.Where(f => f.Value is not null && type.IsPersonal(f.Key)).Select(f => f.Key).ToList())
        {
            fields.Remove(key);
            var name = type.Fields.FirstOrDefault(f => f.IsReadFrom(key, type))?.Key ?? key;
            if (withheld?.Contains(name) != true)
            {
                (withheld ??= []).Add(name);
            }
        }
        return withheld;
    }

    /// <summary>
    /// The same for everything an operation returns that carries field values, wherever it was built: an entry write's
    /// <c>changes</c>, <c>sideEffects</c>, <c>undo</c> and <c>draft.conflicts</c>, a read's <c>sys.conflicts</c>, a changeset's
    /// conflicts, diff, validation and failure, a run's problem, warnings. A change or a marker of a personal-data field
    /// stays, without its values and with <c>withheld: true</c>; the undo leaves the field out (a null there would clear it)
    /// and names it in <c>undo.withheld</c>; a message that names a value says it is withheld. Withholding twice changes
    /// nothing.
    /// </summary>
    internal static object? Withhold(Actor actor, ContentSchema schema, object? result)
    {
        if (!actor.WithholdsPersonalData)
        {
            return result;
        }
        return result switch
        {
            EntryView view => View(view),
            EntryWriteResult write => Write(write),
            ComponentResult component => component with { Entry = Write(component.Entry) },
            VersionView version => Version(version),
            EntryDiff diff => Type(diff.Type) is { } type
                ? diff with { Parts = [.. diff.Parts.Select(p => p with { Changes = WithholdChanges(type, p.Changes) })] }
                : diff,
            DraftDiscardResult discard => discard with { Warnings = WithholdWarnings(schema, null, discard.Warnings) },
            ChangesetView changeset => Changeset(changeset),
            ChangesetDiff diff => diff with
            {
                Entries = [.. diff.Entries.Select(e => Type(e.Type) is { } type
                    ? e with { Parts = [.. e.Parts.Select(p => p with { Changes = WithholdChanges(type, p.Changes), Conflicts = WithholdMarkers(type, p.Conflicts) })] }
                    : e)],
            },
            ChangesetValidation validation => validation with
            {
                Problem = validation.Problem is { } problem ? Withhold(actor, schema, problem) : null,
                Problems = [.. validation.Problems.Select(p => p with { Problem = Withhold(actor, schema, p.Problem) })],
            },
            ChangesetPublishResult published => published with { Changeset = Changeset(published.Changeset), Warnings = WithholdWarnings(schema, null, published.Warnings) },
            ChangesetScheduleResult scheduled => scheduled with { Changeset = Changeset(scheduled.Changeset), Warnings = WithholdWarnings(schema, null, scheduled.Warnings) },
            PlanApplyResult plan => plan with
            {
                Run = plan.Run is { } run ? Run(run) : null,
                Warnings = WithholdWarnings(schema, null, plan.Warnings),
                Skipped = [.. plan.Skipped.Select(s => s with { Reason = WithheldText })],
            },
            RunView run => Run(run),
            RunList runs => runs with { Items = [.. runs.Items.Select(Run)] },
            SyncResult sync => sync with { Conflicts = [.. sync.Conflicts.Select(Conflict)] },
            DeliveryView delivery => Delivery(delivery),
            HandlerList handlers => handlers with { Items = [.. handlers.Items.Select(h => h with { WaitingOn = h.WaitingOn is { } waiting ? Failure(waiting) : null })] },
            HandlerFailureList failures => failures with { Items = [.. failures.Items.Select(Failure)] },
            HandlerSkipResult skipped => skipped with { Skipped = Failure(skipped.Skipped) },
            JobRunView run => JobRun(run),
            JobList jobs => jobs with { Items = [.. jobs.Items.Select(Job)] },
            JobDetail job => job with { Job = Job(job.Job), Runs = [.. job.Runs.Select(JobRun)] },
            DeliveryList deliveries => deliveries with { Items = [.. deliveries.Items.Select(Delivery)] },
            WebhookView webhook => Webhook(webhook),
            WebhookCreated created => created with { Webhook = Webhook(created.Webhook) },
            WebhookList webhooks => webhooks with { Items = [.. webhooks.Items.Select(Webhook)] },
            _ => result,
        };

        ContentTypeSchema? Type(string key) => schema.FindType(key) is { HoldsPersonalData: true } type ? type : null;

        EntryView View(EntryView view)
        {
            if (Type(view.Type) is not { } type)
            {
                return view;
            }
            var fields = (JsonObject)view.Fields.DeepClone();
            return view with
            {
                Sys = view.Sys.Conflicts is { } markers ? view.Sys with { Conflicts = WithholdMarkers(type, markers) } : view.Sys,
                Withheld = Withhold(actor, type, fields) is { } withheld ? [.. (view.Withheld ?? []).Union(withheld)] : view.Withheld,
                Fields = fields,
            };
        }

        EntryWriteResult Write(EntryWriteResult write) => Type(write.Entry.Type) is not { } type ? write : write with
        {
            Entry = View(write.Entry),
            Changes = WithholdChanges(type, write.Changes),
            SideEffects = WithholdChanges(type, write.SideEffects),
            Draft = write.Draft is { } draft ? draft with { Conflicts = WithholdMarkers(type, draft.Conflicts) } : null,
            Undo = write.Undo is { } undo ? WithholdUndo(type, undo) : null,
            Warnings = WithholdWarnings(schema, type, write.Warnings),
        };

        VersionView Version(VersionView version)
        {
            if (Type(version.Type) is not { } type)
            {
                return version;
            }
            var fields = (JsonObject)version.Fields.DeepClone();
            return version with { Withheld = Withhold(actor, type, fields) is { } withheld ? [.. (version.Withheld ?? []).Union(withheld)] : version.Withheld, Fields = fields };
        }

        ChangesetView Changeset(ChangesetView changeset) => changeset with
        {
            Entries = [.. changeset.Entries.Select(e => Type(e.Type) is { } type ? e with { Parts = [.. e.Parts.Select(p => p with { Conflicts = WithholdMarkers(type, p.Conflicts) })] } : e)],
            Failure = StoredProblem(changeset.Failure),
            Warnings = WithholdWarnings(schema, null, changeset.Warnings),
        };

        RunView Run(RunView run) => run with { Problem = StoredProblem(run.Problem), Result = StoredWarnings(run.Result) };

        // Stored as a whole problem, or as a code, a title and perhaps a detail alone, which name no field.
        JsonObject? StoredProblem(JsonObject? stored)
        {
            if (stored is null || (stored["errors"] is not JsonArray && stored["extensions"] is not JsonObject))
            {
                return stored;
            }
            var whole = (JsonObject)stored.DeepClone();
            whole["errors"] ??= new JsonArray();
            whole["title"] ??= "";
            if (Text(whole["code"]) == ProblemCode.Internal.WireName() && whole["detail"] is not null)
            {
                whole["detail"] = WithheldText; // an exception's
            }
            return (JsonObject)JsonSerializer.SerializeToNode(Withhold(actor, schema, whole.Deserialize(AroniaJson.Context.Problem)!), AroniaJson.Context.Problem)!;
        }

        // A run's result is its operation's, kept as JSON: a plan's, whose warnings may name values.
        JsonNode? StoredWarnings(JsonNode? stored)
        {
            if (stored is not JsonObject)
            {
                return stored;
            }
            var shown = (JsonObject)stored.DeepClone();
            foreach (var skipped in (shown["skipped"] as JsonArray ?? []).OfType<JsonObject>())
            {
                skipped["reason"] = WithheldText;
            }
            foreach (var warning in (shown["warnings"] as JsonArray ?? []).OfType<JsonObject>())
            {
                if (Text(warning["path"]) is { } path && Text(warning["message"]) is { } message && PersonalKey(schema, null, path) is { } key && NamesValue(message))
                {
                    warning["message"] = WithheldMessage(key);
                }
            }
            return shown;
        }

        // An entry set aside says why in words, which may name the value that broke a rule.
        SyncConflict Conflict(SyncConflict conflict) => conflict.Reason == "invalid" && (conflict.Type is null || Type(conflict.Type) is not null)
            ? conflict with { Detail = "It can't be published here as it is. The details are withheld: the entry holds personal data." }
            : conflict;

        // What a receiver answered may repeat what it was sent. Without a status the error is an exception's, which may quote the answer,
        // unless it says that a header kept the delivery from being sent.
        static DeliveryView Delivery(DeliveryView delivery) => delivery with
        {
            LastResponse = delivery.LastResponse is null ? null : WithheldText,
            LastError = delivery.LastError is not { } error || delivery.LastStatus is not null || WebhookRules.IsUnsendable(error) ? delivery.LastError : WithheldText,
        };

        // Disabled after repeated failures, it keeps the last one's error.
        static WebhookView Webhook(WebhookView webhook) =>
            webhook.DisabledReason is { } reason ? webhook with { DisabledReason = WebhookRules.WithOwnErrorOnly(reason, WithheldText) } : webhook;

        static HandlerFailureView Failure(HandlerFailureView failure) => failure with { Error = WithheldText };

        static JobView Job(JobView job) => job.LastRun is { } last ? job with { LastRun = JobRun(last) } : job;

        static JobRunView JobRun(JobRunView run) => run.Error is null ? run : run with { Error = WithheldText };
    }

    /// <summary>
    /// Instead of text that isn't the core's own: an exception's (a handler's, a job's, a delivery's, a computed field's, a value the
    /// code's type can't hold) or a receiver's or a sync source's answer, which may repeat any value and names no field to go by.
    /// </summary>
    internal const string WithheldText = "Withheld: the text may name personal data.";

    /// <summary>
    /// A problem as an actor that withholds personal data gets it: a conflict's <c>current</c> and <c>yours</c> are null with
    /// <c>withheld: true</c>, as is a page's title that comes from such a field (<see cref="TreeCycles"/>), and a message that names a personal-data field's value says it is withheld, wherever the
    /// problem repeats it. A detail that holds text that isn't the core's own is <see cref="WithheldText"/> (<see cref="HoldsForeignText"/>).
    /// </summary>
    internal static Problem Withhold(Actor actor, ContentSchema schema, Problem problem)
    {
        if (!actor.WithholdsPersonalData)
        {
            return problem;
        }
        var type = problem.EntryType is { } named ? schema.FindType(named) : null;
        var extensions = problem.Extensions;
        if (extensions?["fields"] is JsonArray listed && listed.OfType<JsonObject>().Any(Personal))
        {
            extensions = (JsonObject)extensions.DeepClone();
            foreach (var field in extensions["fields"]!.AsArray().OfType<JsonObject>().Where(Personal))
            {
                field["current"] = null;
                field["yours"] = null;
                field["withheld"] = true;
            }
        }

        if (TreeCycles.PagesOf(extensions).Any(PersonalTitle))
        {
            extensions = (JsonObject)extensions!.DeepClone();
            foreach (var page in TreeCycles.PagesOf(extensions).Where(PersonalTitle))
            {
                page["title"] = null;
                page["withheld"] = true;
            }
        }

        var replaced = new List<(string From, string To)>();
        var targets = new HashSet<string>(StringComparer.Ordinal);
        List<ProblemError> errors = [];
        foreach (var error in problem.Errors)
        {
            if (PersonalKey(schema, type, error.Pointer) is { } key && error.Code is not ("requiredMissing" or "fieldConflict") && NamesValue(error.Message))
            {
                replaced.Add((error.Message, WithheldMessage(key)));
                if (error.Target is { } target)
                {
                    targets.Add(target.ToString());
                }
                errors.Add(error with { Message = WithheldMessage(key), Target = null });
            }
            else
            {
                errors.Add(error);
            }
        }
        var foreign = HoldsForeignText(schema, type, problem);
        if (foreign)
        {
            // A scheduled changeset's problem is repeated whole in the first error of the one that tells of it.
            errors = [.. errors.Select(e => e.Pointer.StartsWith("/scheduled/", StringComparison.Ordinal) ? e with { Message = WithheldText } : e)];
        }
        if (replaced.Count == 0)
        {
            return problem with { Extensions = extensions, Errors = foreign ? errors : problem.Errors, Detail = foreign ? WithheldText : problem.Detail };
        }
        // Longest first: one message may begin as another does.
        replaced.Sort((a, b) => b.From.Length.CompareTo(a.From.Length));
        var said = replaced.TrueForAll(r => problem.Detail?.Contains(r.From, StringComparison.Ordinal) == true);
        return problem with
        {
            Extensions = extensions,
            Errors = [.. errors.Select(e => e with { Message = Replace(e.Message) })],
            // A detail that puts it in other words than its errors do is written from them.
            Detail = foreign ? WithheldText : said ? Replace(problem.Detail!) : string.Join(" ", errors.Select(e => e.Message + ".").Distinct()),
            Fix = problem.Fix is { } fix && targets.Any(t => fix.Input.ToJsonString().Contains(t, StringComparison.Ordinal)) ? null : problem.Fix,
        };

        bool PersonalTitle(JsonObject page) => page["title"] is not null && Text(page["type"]) is { } key && schema.FindType(key) is { } titled && titled.TitleFields.Any(titled.IsPersonal);

        bool Personal(JsonObject field) => Text(field["field"]) is { } key && IsPersonalField(schema, type, TopOf(key));

        string Replace(string text) => replaced.Aggregate(text, (t, r) => t.Replace(r.From, r.To, StringComparison.Ordinal));
    }

    /// <summary>
    /// Whether a problem's detail quotes text that isn't the core's own: the exception of a computed field's code, which reads every
    /// field of its entry, or what a sync source answered. A problem kept on a changeset doesn't say which type it is about, and the
    /// model may have changed since (the computed field renamed or removed), so then any type with personal data is reason enough.
    /// </summary>
    private static bool HoldsForeignText(ContentSchema schema, ContentTypeSchema? type, Problem problem) =>
        problem.Reason == "syncSourceUnavailable"
        || problem.Errors.Any(e => e.Message == ComputedValues.NotComputed) && (type?.HoldsPersonalData ?? schema.Types.Any(t => t.HoldsPersonalData));

    private static IReadOnlyList<FieldChange> WithholdChanges(ContentTypeSchema type, IReadOnlyList<FieldChange> changes) =>
        [.. changes.Select(c => type.IsPersonal(TopOf(c.Path)) ? c with { Before = null, After = null, Withheld = true } : c)];

    private static IReadOnlyList<WriteWarning> WithholdWarnings(ContentSchema schema, ContentTypeSchema? type, IReadOnlyList<WriteWarning> warnings) =>
        [.. warnings.Select(w => w.Path is { } path && PersonalKey(schema, type, path) is { } key && NamesValue(w.Message) ? w with { Message = WithheldMessage(key) } : w)];

    private static UndoCall? WithholdUndo(ContentTypeSchema type, UndoCall undo)
    {
        var personal = undo.Input["set"] is JsonObject set ? set.Select(f => f.Key).Where(type.IsPersonal).ToList() : [];
        if (personal.Count == 0)
        {
            return undo;
        }
        var input = (JsonObject)undo.Input.DeepClone();
        foreach (var key in personal)
        {
            input["set"]!.AsObject().Remove(key);
        }
        // Nothing left to put back: there is no undo to offer.
        return input["set"]!.AsObject().Count == 0 ? null : undo with { Input = input, Withheld = personal };
    }

    private static JsonArray WithholdMarkers(ContentTypeSchema type, JsonArray markers)
    {
        var shown = (JsonArray)markers.DeepClone();
        foreach (var marker in shown.OfType<JsonObject>().Where(m => Text(m["field"]) is { } field && type.IsPersonal(TopOf(field))))
        {
            marker["theirs"] = null;
            marker["mine"] = null;
            marker["withheld"] = true;
        }
        return shown;
    }

    /// <summary>The personal-data field a JSON Pointer goes into (<c>/fields/email</c>, <c>/steps/2/set/email</c>), or null.</summary>
    private static string? PersonalKey(ContentSchema schema, ContentTypeSchema? type, string pointer)
    {
        var segments = pointer.Split('/');
        var at = Array.FindIndex(segments, s => s is "fields" or "set");
        return at >= 0 && at + 1 < segments.Length && IsPersonalField(schema, type, segments[at + 1]) ? segments[at + 1] : null;
    }

    /// <summary>Whether a key is a personal-data field's: of the type when it is known, else of any type.</summary>
    private static bool IsPersonalField(ContentSchema schema, ContentTypeSchema? type, string key) => type?.IsPersonal(key) ?? schema.Types.Any(t => t.IsPersonal(key));

    /// <summary>A path's own field (a list's <c>#order</c> left out).</summary>
    private static string TopOf(string path) => EntryWrites.TopField(path.Split('#')[0]);

    /// <summary>Whether a message about a field may name its value: every one that isn't only about what is accepted.</summary>
    private static bool NamesValue(string message) => !AcceptedOnly().IsMatch(message);

    private static string WithheldMessage(string key) => $"'{key}' holds a value that can't be published as it is (withheld: personal data)";

    private static string? Text(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    [GeneratedRegex(@"^'[^']+' (?:must be |must have |can't be null|can't hold |can't contain |is required |doesn't match the pattern |took too long to check against the pattern |holds a value that )|^(?:Set when created|Couldn't be computed)\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex AcceptedOnly();
}
