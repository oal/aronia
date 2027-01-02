using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aronia.Content;
using Aronia.Events;
using Aronia.Jobs;
using Aronia.Json;
using Aronia.Operations.Changesets;
using Aronia.Operations.Comments;
using Aronia.Operations.Runs;
using Aronia.Plans;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Sync;
using Aronia.Webhooks;

namespace Aronia.Operations.Entries;

/// <summary>
/// What an actor gets instead of values that aren't its to read: one that <see cref="Actor.WithholdsPersonalData"/>, a
/// <c>[PersonalData]</c> field's (docs/spec/08-agents.md#personal-data); one that may write but not read content, every field's
/// (docs/spec/09-security.md#authorization); one with a site limit, what a problem says of an entry of another site. The executor runs every result and every problem through it, so a result type
/// that carries field values is a case here (<c>WithheldResultTests</c> lists them).
/// </summary>
internal static partial class EntryLoader
{
    /// <summary>Whether anything can be withheld from the actor, so its results and problems go through <c>Withhold</c>.</summary>
    public static bool Withholds(Actor actor) => actor.WithholdsPersonalData || !actor.ReadsContent || actor.ReadableSites is not null;

    /// <summary>
    /// For an actor that <see cref="Actor.WithholdsPersonalData"/> (the admin assistant's, docs/spec/08-agents.md#personal-data):
    /// takes the values of the type's <c>[PersonalData]</c> fields (an entry type's own fields only, ARN0028) and computed values out of
    /// <paramref name="fields"/>, under an earlier key too, and returns the fields' keys, so the reader knows they exist and
    /// hold a value; null when nothing was withheld. A field without a value stays as it is (there is nothing to withhold).
    /// Nothing stands in for a value, so nothing can be written back: writes are patches, and a field a patch doesn't name
    /// keeps its value. What an actor that reads no content gets is taken out of the operation's result alone: a handler may read an
    /// entry through a view to write it (<c>components.inline</c>).
    /// </summary>
    public static IReadOnlyList<string>? Withhold(Actor actor, ContentTypeSchema type, JsonObject fields)
    {
        if (!actor.WithholdsPersonalData || !type.HoldsPersonalData)
        {
            return null;
        }
        return TakeOut(fields, type, type.IsPersonal);
    }

    private static List<string>? TakeOut(JsonObject fields, ContentTypeSchema? type, Func<string, bool> hidden)
    {
        List<string>? withheld = null;
        foreach (var key in fields.Where(f => f.Value is not null && hidden(f.Key)).Select(f => f.Key).ToList())
        {
            fields.Remove(key);
            var name = type?.DocumentFields.FirstOrDefault(f => f.IsReadFrom(key, type))?.Key ?? key;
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
        if (!Withholds(actor))
        {
            return result;
        }
        var personal = actor.WithholdsPersonalData;
        return result switch
        {
            EntryView view => View(view),
            EntryReads reads => reads with { Items = [.. reads.Items.Select(item => item with { Locales = [.. item.Locales.Select(View)] })] },
            EntryList list => list with { Items = [.. list.Items.Select(Summary)] },
            EntrySearchResult search => search with { Items = [.. search.Items.Select(hit => hit with { Entry = Summary(hit.Entry) })] },
            RedirectList redirects => redirects with { Items = [.. redirects.Items.Select(Redirect)] },
            AddressCheck check => check with { Steps = [.. check.Steps.Select(Step)] },
            ReferenceList references => references with
            {
                Items = [.. references.Items.Select(item => item with { Summary = item.Summary is { } summary ? Summary(summary) : null })],
            },
            CommentList comments => comments with { Items = [.. comments.Items.Select(Comment)] },
            CommentView comment => Comment(comment),
            EntryWriteResult write => Write(write),
            ComponentResult component => component with { Entry = Write(component.Entry) },
            VersionView version => Version(version),
            EntryDiff diff => Hidden(diff.Type) is { } hidden
                ? diff with { Parts = [.. diff.Parts.Select(p => p with { Changes = WithholdChanges(hidden, p.Changes) })] }
                : diff,
            DraftDiscardResult discard => discard with { Warnings = WithholdWarnings(actor, schema, null, discard.Warnings) },
            ChangesetView changeset => Changeset(changeset),
            ChangesetDiff diff => diff with
            {
                Entries = [.. diff.Entries.Select(e => Hidden(e.Type) is { } hidden
                    ? e with
                    {
                        Parts = [.. e.Parts.Select(p => p with { Changes = WithholdChanges(hidden, p.Changes), Conflicts = WithholdMarkers(hidden, p.Conflicts) })],
                        Since = e.Since is { } since ? since with { Parts = [.. since.Parts.Select(p => p with { Changes = WithholdChanges(hidden, p.Changes) })] } : null,
                    }
                    : e)],
            },
            ChangesetValidation validation => validation with
            {
                Problem = validation.Problem is { } problem ? Withhold(actor, schema, problem) : null,
                Problems = [.. validation.Problems.Select(p => p with { Problem = Withhold(actor, schema, p.Problem) })],
                Warnings = WithholdWarnings(actor, schema, null, validation.Warnings),
            },
            EntryValidation validation => validation with
            {
                Problem = validation.Problem is { } problem ? Withhold(actor, schema, problem) : null,
                Problems = [.. validation.Problems.Select(p => p with { Problem = Withhold(actor, schema, p.Problem) })],
                Warnings = WithholdWarnings(actor, schema, null, validation.Warnings),
            },
            ChangesetPublishResult published => published with { Changeset = Changeset(published.Changeset), Warnings = WithholdWarnings(actor, schema, null, published.Warnings) },
            ChangesetScheduleResult scheduled => scheduled with { Changeset = Changeset(scheduled.Changeset), Warnings = WithholdWarnings(actor, schema, null, scheduled.Warnings) },
            ChangesetUpdateScheduledResult updated => updated with { Changeset = Changeset(updated.Changeset), Warnings = WithholdWarnings(actor, schema, null, updated.Warnings) },
            PlanApplyResult plan => plan with
            {
                Steps = [.. plan.Steps.Select(StepResult)],
                Run = plan.Run is { } run ? Run(run) : null,
                Warnings = WithholdWarnings(actor, schema, null, plan.Warnings),
                Skipped = [.. plan.Skipped.Select(s => s with { Reason = personal || !actor.ReadsContent ? ForeignText(actor) : s.Reason })],
            },
            RunView run => Run(run),
            RunList runs => runs with { Items = [.. runs.Items.Select(Run)] },
            SyncResult sync => sync with { Applied = [.. sync.Applied.Select(StepResult)], Conflicts = [.. sync.Conflicts.Select(Conflict)] },
            DeliveryView delivery when personal => Delivery(delivery),
            HandlerList handlers when personal => handlers with { Items = [.. handlers.Items.Select(h => h with { WaitingOn = h.WaitingOn is { } waiting ? Failure(waiting) : null })] },
            HandlerFailureList failures when personal => failures with { Items = [.. failures.Items.Select(Failure)] },
            HandlerSkipResult skipped when personal => skipped with { Skipped = Failure(skipped.Skipped) },
            JobRunView run when personal => JobRun(run),
            JobList jobs when personal => jobs with { Items = [.. jobs.Items.Select(Job)] },
            JobDetail job when personal => job with { Job = Job(job.Job), Runs = [.. job.Runs.Select(JobRun)] },
            DeliveryList deliveries when personal => deliveries with { Items = [.. deliveries.Items.Select(Delivery)] },
            WebhookView webhook when personal => Webhook(webhook),
            WebhookCreated created when personal => created with { Webhook = Webhook(created.Webhook) },
            WebhookList webhooks when personal => webhooks with { Items = [.. webhooks.Items.Select(Webhook)] },
            _ => result,
        };

        // Which of a type's fields are withheld; null when none are. A type this host doesn't know has no personal data it can name.
        Func<string, bool>? Hidden(string key) =>
            !actor.ReadsContent ? _ => true
            : personal && schema.FindType(key) is { HoldsPersonalData: true } type ? type.IsPersonal
            : null;

        EntrySummary Summary(EntrySummary summary)
        {
            var result = summary with { PublishUntilFailed = StoredProblem(summary.PublishUntilFailed) };
            if (result.Fields is not { } fields || Hidden(result.Type) is not { } hidden)
            {
                return result;
            }
            var shown = (JsonObject)fields.DeepClone();
            if (TakeOut(shown, schema.FindType(result.Type), hidden) is { } taken)
            {
                result = result with { Withheld = result.Withheld is null ? taken : [.. result.Withheld.Union(taken)] };
            }
            return result with { Fields = shown };
        }

        // The words quoted from a field are its value. A field the type no longer has may have been a personal one.
        CommentView Comment(CommentView comment)
        {
            var type = schema.FindType(comment.Entry.Type);
            var untitled = !actor.ReadsContent || (personal && type?.TitleFields.Any(type.IsPersonal) != false);
            var shown = untitled ? comment with { Entry = comment.Entry with { Title = null } } : comment;
            return comment.Anchor is { Quote: not null, Path: { } path } anchor
                && (!actor.ReadsContent || (personal && (type is null || CommentText.TopField(type, path) is not { } field || type.IsPersonal(field.Key))))
                ? shown with { Anchor = anchor with { Quote = null, Before = null, After = null, Withheld = true } }
                : shown;
        }

        PlanStepResult StepResult(PlanStepResult step) => step.Title is not null
            && (!actor.ReadsContent || (personal && (step.Type is not { } type || schema.FindType(type) is not { } titled || titled.TitleFields.Any(titled.IsPersonal))))
            ? step with { Title = null }
            : step;

        RedirectItem Redirect(RedirectItem redirect) => redirect with { Entry = redirect.Entry is { } entry ? Summary(entry) : null };

        AddressStep Step(AddressStep step) => step with
        {
            Redirect = step.Redirect is { } redirect ? redirect with { Entry = redirect.Entry is { } entry ? Summary(entry) : null } : null,
            Waiting = step.Waiting is { } waiting ? Redirect(waiting) : null,
        };

        EntryView View(EntryView view)
        {
            var sys = view.Sys with { PublishUntilFailed = StoredProblem(view.Sys.PublishUntilFailed) };
            if (!actor.ReadsContent)
            {
                sys = sys with { Title = null, Address = sys.Url };
            }
            if (Hidden(view.Type) is not { } hidden)
            {
                // The type holds no personal data, but the stored failure may tell of another type's check.
                return view with { Sys = sys };
            }
            var fields = (JsonObject)view.Fields.DeepClone();
            return view with
            {
                Sys = sys.Conflicts is { } markers ? sys with { Conflicts = WithholdMarkers(hidden, markers) } : sys,
                Withheld = TakeOut(fields, schema.FindType(view.Type), hidden) is { } withheld ? [.. (view.Withheld ?? []).Union(withheld)] : view.Withheld,
                Fields = fields,
            };
        }

        EntryWriteResult Write(EntryWriteResult write)
        {
            // A warning about one of the entries published with it goes by that entry's type (null: one whose type isn't told, so any type's).
            var own = WriteOne(write) with
            {
                Warnings = [.. write.Warnings.SelectMany(w => WithholdWarnings(actor, schema,
                    schema.FindType(w.Entry is { } about && about != write.Entry.Id ? write.With?.FirstOrDefault(e => e.Entry == about)?.Type ?? "" : write.Entry.Type), [w]))],
            };
            return own.With is { } with
                ? own with { With = [.. with.Select(w => Hidden(w.Type) is { } hidden ? w with { Changes = WithholdChanges(hidden, w.Changes) } : w)] }
                : own;
        }

        EntryWriteResult WriteOne(EntryWriteResult write) => Hidden(write.Entry.Type) is not { } hidden ? write : write with
        {
            Entry = View(write.Entry),
            Changes = WithholdChanges(hidden, write.Changes),
            SideEffects = WithholdChanges(hidden, write.SideEffects),
            Draft = write.Draft is { } draft ? draft with { Conflicts = WithholdMarkers(hidden, draft.Conflicts) } : null,
            Undo = write.Undo is { } undo ? WithholdUndo(actor, hidden, undo) : null,
        };

        VersionView Version(VersionView version)
        {
            if (Hidden(version.Type) is not { } hidden)
            {
                return version;
            }
            var fields = (JsonObject)version.Fields.DeepClone();
            return version with { Withheld = TakeOut(fields, schema.FindType(version.Type), hidden) is { } withheld ? [.. (version.Withheld ?? []).Union(withheld)] : version.Withheld, Fields = fields };
        }

        ChangesetView Changeset(ChangesetView changeset) => changeset with
        {
            Entries = [.. changeset.Entries.Select(e => Hidden(e.Type) is { } hidden ? e with { Parts = [.. e.Parts.Select(p => p with { Conflicts = WithholdMarkers(hidden, p.Conflicts) })] } : e)],
            Failure = StoredProblem(changeset.Failure),
            Warnings = WithholdWarnings(actor, schema, null, changeset.Warnings),
        };

        RunView Run(RunView run) => run with { Problem = StoredProblem(run.Problem), Result = StoredWarnings(run.Result) };

        // Stored as a whole problem, or as a code, a title and perhaps a detail alone, which name no field.
        JsonObject? StoredProblem(JsonObject? stored)
        {
            if (stored is null || (!personal && actor.ReadsContent) || (stored["errors"] is not JsonArray && stored["extensions"] is not JsonObject))
            {
                return stored;
            }
            var whole = (JsonObject)stored.DeepClone();
            whole["errors"] ??= new JsonArray();
            whole["title"] ??= "";
            if (Text(whole["code"]) == ProblemCode.Internal.WireName() && whole["detail"] is not null)
            {
                whole["detail"] = ForeignText(actor); // an exception's
            }
            return (JsonObject)JsonSerializer.SerializeToNode(Withhold(actor, schema, whole.Deserialize(AroniaJson.Context.Problem)!), AroniaJson.Context.Problem)!;
        }

        // A run's result is its operation's, kept as JSON: a plan's, whose warnings may name values.
        JsonNode? StoredWarnings(JsonNode? stored)
        {
            if (stored is not JsonObject || (!personal && actor.ReadsContent))
            {
                return stored;
            }
            var shown = (JsonObject)stored.DeepClone();
            foreach (var skipped in (shown["skipped"] as JsonArray ?? []).OfType<JsonObject>())
            {
                skipped["reason"] = ForeignText(actor);
            }
            foreach (var warning in (shown["warnings"] as JsonArray ?? []).OfType<JsonObject>())
            {
                if (Text(warning["path"]) is { } path && Text(warning["message"]) is { } message && HiddenKey(actor, schema, null, path) is { } key && NamesValue(message))
                {
                    warning["message"] = WithheldMessage(actor, key);
                }
            }
            return shown;
        }

        // An entry set aside says why in words, which may name the value that broke a rule.
        SyncConflict Conflict(SyncConflict conflict) => (personal || !actor.ReadsContent) && conflict.Reason == "invalid" && (conflict.Type is null || Hidden(conflict.Type) is not null)
            ? conflict with { Detail = "It can't be published here as it is. The details are withheld: " + (actor.ReadsContent ? "the entry holds personal data." : "they may name values, and this needs 'content.read'.") }
            : conflict;

        // What a receiver answered may repeat what it was sent. Without a status the error is an exception's, which may quote the answer.
        static DeliveryView Delivery(DeliveryView delivery) => delivery with
        {
            LastResponse = delivery.LastResponse is null ? null : WithheldText,
            LastError = delivery.LastError is null || delivery.LastStatus is not null ? delivery.LastError : WithheldText,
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

    private static string ForeignText(Actor actor) => actor.ReadsContent ? WithheldText : "Withheld: the text may name an entry's values, and reading them needs 'content.read'.";

    private static string ForeignText(Actor actor, Problem problem) => actor.ReadsContent && QuotesSitesNotRead(actor, problem)
        ? "Withheld: the text may name values of entries in sites you don't have access to."
        : ForeignText(actor);

    /// <summary>
    /// Whether a problem quotes what a computed field's code threw for entries of any site (a schema plan's refusal, the only usage
    /// problem that does), to an actor that reads some sites only. A problem about one entry has its site (<see cref="WithholdSite"/>).
    /// </summary>
    private static bool QuotesSitesNotRead(Actor actor, Problem problem) =>
        actor.ReadableSites is not null && problem.Code == ProblemCode.Usage && problem.Errors.Any(e => e.Message == ComputedValues.NotComputed);

    /// <summary>
    /// A problem about an entry in a site the actor doesn't read (<see cref="Problem.EntrySite"/>): its code and reason, the
    /// scheduled changeset it names and a tree loop's pages by id and type, without what else it says of the entry. Any other problem as it is.
    /// </summary>
    internal static Problem WithholdSite(Actor actor, Problem problem)
    {
        if (problem.EntrySite is null || actor.ReadsSite(problem.EntrySite))
        {
            return problem;
        }
        JsonObject? extensions = null;
        foreach (var key in new[] { "changeset", "cause", "pages", "acrossLayers" })
        {
            if (problem.Extensions?[key] is { } kept)
            {
                (extensions ??= [])[key] = kept.DeepClone();
            }
        }
        foreach (var page in TreeCycles.PagesOf(extensions))
        {
            page["title"] = null;
        }
        return problem with
        {
            Detail = "It is about an entry in a site you don't have access to.",
            Hint = "Ask someone with access to that site.",
            Fix = null,
            Errors = [],
            Extensions = extensions,
        };
    }

    /// <summary>
    /// A problem as an actor that withholds personal data gets it: a conflict's <c>current</c> and <c>yours</c> are null with
    /// <c>withheld: true</c>, as is a page's title that comes from such a field (<see cref="TreeCycles"/>), and a message that names a personal-data field's value says it is withheld, wherever the
    /// problem repeats it. A detail that holds text that isn't the core's own is <see cref="WithheldText"/> (<see cref="HoldsForeignText"/>).
    /// </summary>
    internal static Problem Withhold(Actor actor, ContentSchema schema, Problem problem)
    {
        problem = WithholdSite(actor, problem);
        if (actor.ReadsContent && !actor.WithholdsPersonalData && !QuotesSitesNotRead(actor, problem))
        {
            return problem;
        }
        var type = problem.EntryType is { } named ? schema.FindType(named) : null;
        // A usage problem is about the input, which is the actor's own, unless it quotes what the model's code threw.
        if (!actor.WithholdsPersonalData && problem.Code == ProblemCode.Usage && !HoldsForeignText(actor, schema, type, problem))
        {
            return problem;
        }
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

        if (WithholdsCheckText(actor, schema, type, problem))
        {
            var withheld = ForeignText(actor);
            return problem with
            {
                Extensions = extensions,
                Detail = null,
                Hint = null,
                Errors = [.. problem.Errors.Select(e => e with
                {
                    Pointer = HiddenKey(actor, schema, type, e.Pointer) is not null ? "/entry" : e.Pointer,
                    Message = withheld,
                    Title = new LocalizedText(withheld),
                    Detail = null,
                    Hint = null,
                })],
            };
        }

        var replaced = new List<(string From, string To)>();
        var targets = new HashSet<string>(StringComparer.Ordinal);
        List<ProblemError> errors = [];
        foreach (var error in problem.Errors)
        {
            if (HiddenKey(actor, schema, type, error.Pointer) is { } key && error.Code is not ("requiredMissing" or "fieldConflict") && NamesValue(error.Message))
            {
                replaced.Add((error.Message, WithheldMessage(actor, key)));
                if (error.Target is { } target)
                {
                    targets.Add(target.ToString());
                }
                errors.Add(error with { Message = WithheldMessage(actor, key), Target = null, Title = null, Detail = null, Hint = null });
            }
            else
            {
                errors.Add(error);
            }
        }
        var foreign = HoldsForeignText(actor, schema, type, problem);
        if (foreign)
        {
            // A scheduled changeset's problem is repeated whole in the first error of the one that tells of it.
            errors = [.. errors.Select(e => e.Pointer.StartsWith("/scheduled/", StringComparison.Ordinal) ? e with { Message = ForeignText(actor, problem), Title = null, Detail = null, Hint = null } : e)];
        }
        if (replaced.Count == 0)
        {
            return problem with { Extensions = extensions, Errors = foreign ? errors : problem.Errors, Detail = foreign ? ForeignText(actor, problem) : problem.Detail };
        }
        // Longest first: one message may begin as another does.
        replaced.Sort((a, b) => b.From.Length.CompareTo(a.From.Length));
        var said = replaced.TrueForAll(r => problem.Detail?.Contains(r.From, StringComparison.Ordinal) == true);
        return problem with
        {
            Extensions = extensions,
            Errors = [.. errors.Select(e => e with { Message = Replace(e.Message) })],
            // A detail that puts it in other words than its errors do is written from them.
            Detail = foreign ? ForeignText(actor, problem) : said ? Replace(problem.Detail!) : string.Join(" ", errors.Select(e => e.Message + ".").Distinct()),
            Fix = problem.Fix is { } fix && targets.Any(t => fix.Input.ToJsonString().Contains(t, StringComparison.Ordinal)) ? null : problem.Fix,
        };

        bool PersonalTitle(JsonObject page) => page["title"] is not null && Text(page["type"]) is { } key && (!actor.ReadsContent || (schema.FindType(key) is { } titled && titled.TitleFields.Any(titled.IsPersonal)));

        bool Personal(JsonObject field) => Text(field["field"]) is { } key && IsHidden(actor, schema, type, EntryWrites.ChangedField(key));

        string Replace(string text) => replaced.Aggregate(text, (t, r) => t.Replace(r.From, r.To, StringComparison.Ordinal));
    }

    /// <summary>
    /// Whether a problem's detail quotes text that isn't the core's own: the exception of a computed field's code, which reads every
    /// field of its entry, or what a sync source answered. A problem kept on a changeset doesn't say which type it is about, and the
    /// model may have changed since (the computed field renamed or removed), so then any type with personal data is reason enough.
    /// </summary>
    private static bool HoldsForeignText(Actor actor, ContentSchema schema, ContentTypeSchema? type, Problem problem) =>
        (problem.Reason == "syncSourceUnavailable" && actor.WithholdsPersonalData)
        || problem.Errors.Any(e => e.Message == ComputedValues.NotComputed) && (!actor.ReadsContent || QuotesSitesNotRead(actor, problem) || (type?.HoldsPersonalData ?? schema.Types.Any(t => t.HoldsPersonalData)));

    /// <summary>
    /// Whether all text of a publish check's problem is withheld from the actor: a check can quote anything it reads, so
    /// for an actor that withholds personal data it is withheld as a whole when the entry's type holds personal data
    /// anywhere; a problem kept without its type counts when any type does. An actor that reads no content gets no check
    /// text either. A problem that repeats a check's problem (<c>breaksScheduled</c>) is withheld the same way.
    /// </summary>
    private static bool WithholdsCheckText(Actor actor, ContentSchema schema, ContentTypeSchema? type, Problem problem) =>
        (problem.Reason == "checkFailed"
            || problem.Errors.Any(e => e.Code == "checkFailed")
            || problem.Extensions?["cause"] is JsonObject cause && (string?)cause["reason"] == "checkFailed")
        && (!actor.ReadsContent || (actor.WithholdsPersonalData && (type?.HoldsPersonalData ?? schema.Types.Any(t => t.HoldsPersonalData))));

    private static IReadOnlyList<FieldChange> WithholdChanges(Func<string, bool> hidden, IReadOnlyList<FieldChange> changes) =>
        [.. changes.Select(c => hidden(EntryWrites.ChangedField(c.Path)) ? c with { Before = null, After = null, Withheld = true } : c)];

    internal static IReadOnlyList<WriteWarning> WithholdWarnings(Actor actor, ContentSchema schema, ContentTypeSchema? type, IReadOnlyList<WriteWarning> warnings) =>
        [.. warnings.Select(w => w.Path is { } path && HiddenKey(actor, schema, type, path) is { } key && NamesValue(w.Message) ? w with { Message = WithheldMessage(actor, key), Target = null } : w)];

    private static UndoCall? WithholdUndo(Actor actor, Func<string, bool> hidden, UndoCall undo)
    {
        if (!actor.ReadsContent)
        {
            // An undo that puts values back holds them; one that names only the entry (publishing's) stays.
            return undo.Input["set"] is null && undo.Input["ops"] is null && undo.Input["fields"] is null ? undo : null;
        }
        var personal = undo.Input["set"] is JsonObject set ? set.Select(f => f.Key).Where(hidden).ToList() : [];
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

    private static JsonArray WithholdMarkers(Func<string, bool> hidden, JsonArray markers)
    {
        var shown = (JsonArray)markers.DeepClone();
        foreach (var marker in shown.OfType<JsonObject>().Where(m => Text(m["field"]) is { } field && hidden(EntryWrites.ChangedField(field))))
        {
            marker["theirs"] = null;
            marker["mine"] = null;
            marker["withheld"] = true;
        }
        return shown;
    }

    /// <summary>The withheld field a JSON Pointer goes into (<c>/fields/email</c>, <c>/steps/2/set/email</c>), or null.</summary>
    private static string? HiddenKey(Actor actor, ContentSchema schema, ContentTypeSchema? type, string pointer)
    {
        var segments = pointer.Split('/');
        var at = Array.FindIndex(segments, s => s is "fields" or "set");
        return at >= 0 && at + 1 < segments.Length && IsHidden(actor, schema, type, segments[at + 1]) ? segments[at + 1] : null;
    }

    /// <summary>Whether a field's values are withheld: every one for an actor that reads no content, else a personal-data field's, of the type when it is known and of any type when it isn't.</summary>
    private static bool IsHidden(Actor actor, ContentSchema schema, ContentTypeSchema? type, string key) =>
        !actor.ReadsContent || (actor.WithholdsPersonalData && (type?.IsPersonal(key) ?? schema.Types.Any(t => t.IsPersonal(key))));

    /// <summary>Whether a message about a field may name its value: every one that isn't only about what is accepted.</summary>
    private static bool NamesValue(string message) => !AcceptedOnly().IsMatch(message);

    private static string WithheldMessage(Actor actor, string key) =>
        $"'{key}' holds a value that can't be published as it is (withheld: {(actor.ReadsContent ? "personal data" : "reading it needs 'content.read'")})";

    private static string? Text(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    [GeneratedRegex(@"^'[^']+' (?:must be |must have |can't be null|can't hold |can't contain |is required |doesn't match the pattern |took too long to check against the pattern |holds a value that )|^(?:Set when created|Couldn't be computed)\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex AcceptedOnly();
}
