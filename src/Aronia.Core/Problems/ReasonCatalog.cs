namespace Aronia.Problems;

/// <summary>A problem reason: its code and its camelCase name (<c>conflict</c>, <c>revisionMismatch</c>).</summary>
public sealed record ReasonRef(string Code, string Reason)
{
    public override string ToString() => $"{Code}/{Reason}";

    /// <summary>A member of one of the typed reason enums as a reference.</summary>
    public static ReasonRef From(Enum reason) => new(CodeOf(reason.GetType()).WireName(), Fail.CamelCase(reason.ToString()));

    public static ProblemCode CodeOf(Type reasonEnum) => reasonEnum.Name switch
    {
        nameof(UsageReason) => ProblemCode.Usage,
        nameof(UnauthenticatedReason) => ProblemCode.Unauthenticated,
        nameof(RefusedReason) => ProblemCode.Refused,
        nameof(NotFoundReason) => ProblemCode.NotFound,
        nameof(ConflictReason) => ProblemCode.Conflict,
        nameof(ValidationReason) => ProblemCode.Validation,
        nameof(NeedsConfirmationReason) => ProblemCode.NeedsConfirmation,
        nameof(UnavailableReason) => ProblemCode.Unavailable,
        nameof(RateLimitedReason) => ProblemCode.RateLimited,
        _ => throw new ArgumentException($"'{reasonEnum.Name}' isn't a reason enum.", nameof(reasonEnum)),
    };
}

/// <summary>What a reason means and what to do about it: published in <c>GET /operations</c> and the OpenAPI document.</summary>
public sealed record ReasonInfo(string Code, string Reason, string Description, string Hint);

/// <summary>
/// The documentation of every typed reason (docs/spec/06-api.md#errors). Clients switch on reasons, so each has a
/// description and a hint; a docs test checks every enum member is here.
/// </summary>
public static class ReasonCatalog
{
    /// <summary>The reason enums, one per problem code that has reasons.</summary>
    public static IReadOnlyList<Type> Enums { get; } =
    [
        typeof(UsageReason), typeof(UnauthenticatedReason), typeof(RefusedReason), typeof(NotFoundReason), typeof(ConflictReason),
        typeof(ValidationReason), typeof(NeedsConfirmationReason), typeof(UnavailableReason), typeof(RateLimitedReason),
    ];

    /// <summary>Reasons any operation can return: the executor's own checks, before and around the handler.</summary>
    public static IReadOnlyList<ReasonRef> Common { get; } =
    [
        ReasonRef.From(UsageReason.BadInput),
        ReasonRef.From(UsageReason.TooComplex),
        ReasonRef.From(UsageReason.BadConfirmToken),
        ReasonRef.From(UnauthenticatedReason.MissingToken),
        ReasonRef.From(UnauthenticatedReason.InvalidToken),
        ReasonRef.From(UnauthenticatedReason.TokenExpired),
        ReasonRef.From(UnauthenticatedReason.TokenRevoked),
        ReasonRef.From(RefusedReason.MissingScope),
        ReasonRef.From(RefusedReason.MissingPermission),
        ReasonRef.From(RefusedReason.ProviderSignInRequired),
        ReasonRef.From(RefusedReason.AgentNotAllowed),
        ReasonRef.From(RefusedReason.EnvironmentPolicy),
        ReasonRef.From(ConflictReason.IdempotencyKeyReused),
        ReasonRef.From(ConflictReason.ApprovalStale),
        ReasonRef.From(ConflictReason.ConcurrentChange),
        ReasonRef.From(NeedsConfirmationReason.ConfirmTokenRequired),
        ReasonRef.From(UnavailableReason.SchemaPending),
        ReasonRef.From(UnavailableReason.Maintenance),
        ReasonRef.From(UnavailableReason.DatabaseUnavailable),
        ReasonRef.From(UnavailableReason.LockTableFull),
        ReasonRef.From(UnavailableReason.EntriesBusy),
        ReasonRef.From(UnavailableReason.ChangesetBusy),
        ReasonRef.From(UnavailableReason.WriteBusy),
    ];

    public static IReadOnlyList<ReasonInfo> All { get; } =
    [
        Info(UsageReason.BadInput, "The input doesn't match the operation's schema, or a value is out of range.", "Check the input against GET /operations/{name}; errors[] points at each problem."),
        Info(UsageReason.UnknownField, "A field the content type doesn't have.", "Use the field keys from the schema (GET /schema)."),
        Info(UsageReason.UnknownType, "A content type the model doesn't have.", "Use a type key from the schema (GET /schema)."),
        Info(UsageReason.BadRef, "An entry reference in a form the operation doesn't accept here (a version ref for a write, say).", "Name the entry by its id (or id:locale)."),
        Info(UsageReason.MissingLocale, "The site serves each locale on its own host, so a path doesn't say its locale.", "Send the locale with the path (locale=nb), or resolve the full URL with GET /resolve?url=, whose host names the locale."),
        Info(UsageReason.BadPath, "A field path that doesn't address a field, an object's field or a component by key.", "Write paths like heading, seo.title or sections[k:7Hq2].headline."),
        Info(UsageReason.NotSupported, "The change isn't supported (a schema step that can't apply, an unsupported value).", "Follow the hint: often expand/contract with a content migration."),
        Info(UsageReason.ReadOnlyField, "The field is retired or computed, so it can't be written.", "Leave it out of the input; a retired field is read-only until it is pruned."),
        Info(UsageReason.NotFilterable, "A where names a field that isn't a system field or [Filterable], or an operator the field doesn't take.", "Filter on the fields the problem lists, or mark the field [Filterable] in the model."),
        Info(UsageReason.ModelChanged, "An admin assistant turn names another model than the conversation's earlier messages were made with: a conversation keeps its model.", "Send the model the conversation started with, or start a new conversation with the other model."),
        Info(UsageReason.ConversationTooLong, "The admin assistant's conversation is longer than Aronia:Assistant:MaxConversationTokens allows.", "Start a new conversation."),
        Info(UsageReason.FieldHidden, "A where or sort names a field whose visibility doesn't admit the reader (it is left out of their documents).", "Filter and sort on fields every reader of the query gets, or read with a token (and visitor groups) the field admits."),
        Info(UsageReason.NotSortable, "A sort names a field that isn't a system field or [Sortable].", "Sort on the fields the problem lists, or mark the field [Sortable] in the model."),
        Info(UsageReason.BadSelect, "A select doesn't parse, names an unknown field or preset, or nests deeper than allowed.", "Write select like heading,author{name},sections{...hero{headline}}; errors[] points at the problem."),
        Info(UsageReason.BadCursor, "The cursor is malformed, was tampered with, belongs to another query, or comes from before a language-sort key version.", "Send back the next value of the previous page unchanged, with the same query; reload the first page after a key version change."),
        Info(UsageReason.BadTransform, "An image transform's parameters don't parse, or ask for something the image can't give (a transform of an SVG, say).", "Use w, h, fit, fmt, q, dpr, fp or preset as documented; see GET /media/policy."),
        Info(UsageReason.BadUpload, "An upload isn't multipart/form-data with one file part, or its detected type isn't allowed where it is used.", "Send the file as the 'file' part; an image asset needs an image, a video asset a video."),
        Info(UsageReason.UploadTooLarge, "The upload is larger than the size limit for its kind.", "Upload a smaller file, or raise Aronia:Media:MaxUploadBytes for that kind."),
        Info(UsageReason.ImageTooLarge, "The image's dimensions exceed the pixel limit (read from its header, before decoding).", "Scale the image down before uploading it (Aronia:Media:MaxPixels)."),
        Info(UsageReason.BadDocument, "A GraphQL document doesn't parse, isn't valid against the schema (aronia.graphql), or doesn't say which operation to run.", "Check the document against the committed aronia.graphql; errors[] carries the locations."),
        Info(UsageReason.BadVariables, "A GraphQL operation's variables don't coerce to their declared types (a missing required one, an unknown input field, a wrong type).", "Send variables that match the operation's declarations; the error names the variable and the path inside it."),
        Info(UsageReason.TooComplex, "A request is over a limit: a GraphQL document's length, tokens, fields, aliases, depth or root fields; the cost budget of what a read, a batch or a GraphQL operation asks for; a where with too many terms; a request body that is too large; a plan whose steps come before too many of the parents they need; an answer whose references and shared components come to too much.", "Ask for less (smaller pages, fewer expansions or conditions), or split it (Aronia:GraphQL, Aronia:Query:CostBudget, Aronia:Query:MaxWhereTerms, Aronia:Query:MaxRequestBytes, Aronia:Query:MaxExpandedSize)."),
        Info(UsageReason.UnsafeUrl, "A webhook URL isn't an absolute http(s) URL, or points to a private, loopback or link-local address outside development.", "Use a public https URL, or allow private targets in development (Aronia:Webhooks:AllowPrivateTargets)."),
        Info(UsageReason.MethodNotAllowed, "The API has the path, but not for the request's method (HTTP 405).", "Use a method the Allow header lists."),
        Info(UsageReason.BadConfirmToken, "The confirm token is unknown, expired, or was issued for another actor, operation or input.", "Run the operation with dryRun=true again and confirm with the token it returns."),

        Info(UnauthenticatedReason.MissingToken, "The request carries no token.", "Send Authorization: Bearer <token> (a personal access token, or aronia login)."),
        Info(UnauthenticatedReason.InvalidToken, "The token isn't known here, or is a Query API token.", "Check the token; read and preview tokens work only on the Query API."),
        Info(UnauthenticatedReason.TokenExpired, "The token has expired.", "Create a new token (tokens.create) or sign in again."),
        Info(UnauthenticatedReason.TokenRevoked, "The token was revoked.", "Create a new token, or ask whoever revoked it."),
        Info(UnauthenticatedReason.Restricted, "The entry is live, but only signed-in readers may read it; the request read as an anonymous visitor.",
            "Sign the visitor in, then read with the site's read token naming their groups (Aronia-Visitor-Groups); visibility says which are needed."),

        Info(RefusedReason.MissingPermission, "The actor's grants don't include a permission the operation (or a field it writes) needs.", "Ask for a role that has it. A refusal is final: don't reach the same result another way."),
        Info(RefusedReason.ProviderSignInRequired, "The permission comes from a role an identity provider's groups map to, and the person's last sign-in through it is longer ago than Aronia:Identity:MappedRolesMaxAge: it counts only in a browser session that sign-in started. Problems name it in provider.", "The person signs in through the provider again on the host's sign-in page; the same connection or token works again at once."),
        Info(RefusedReason.MissingScope, "The token's scopes don't cover the operation.", "Use a token with the scope. Don't work around the refusal."),
        Info(RefusedReason.SyncPushNotAccepted, "The environment pushed to doesn't list the sender in Aronia:Sync:PushFrom (with none listed, only a development environment takes pushes).", "Whoever runs the receiving environment adds the sender's name to the list Aronia:Sync:PushFrom, beside what is there, and restarts it."),
        Info(RefusedReason.EnvironmentPolicy, "The environment's policy doesn't allow this here (a reset in production, say).", "Do it in an environment that allows it, or change the policy."),
        Info(RefusedReason.ConfiguredInCode, "The resource comes from code or configuration, so the API can't change or delete it.", "Change it where it is declared (appsettings, Aronia:Webhooks:Endpoints)."),
        Info(RefusedReason.SignatureRequired, "An image transform outside the transform policy needs a valid signature.", "Use a preset or the policy's widths, formats and qualities, or sign the URL on the server."),
        Info(RefusedReason.DestructiveNotAllowed, "The change removes data, and this environment doesn't allow that as asked.", "Keep the data (retire instead of removing), or apply with allowDestructive and a confirm token."),
        Info(RefusedReason.OwnUser, "An administrator can't disable or delete their own user, or take roles.manage away from themselves (nobody could undo it).", "Ask another administrator."),
        Info(RefusedReason.LastRoleManager, "The change (new roles, a disable or a deletion) would take roles.manage from the last who can give roles back: nobody else who has signed in holds it through stored roles, and no configuration grant gives it to someone who isn't disabled.", "Give a person who has signed in a role that grants roles.manage first, or grant one in configuration (Aronia:Access:Grants)."),
        Info(RefusedReason.ApprovalRequired, "This environment's policy needs a person's approval first: of the changeset (bound to its content hash) to publish or schedule it, or of the schema plan (bound to its hash) to apply destructive steps.", "Request a review (changesets.requestReview) and have a person approve it on the approval page; don't look for another way to publish."),
        Info(RefusedReason.PersonRequired, "Only the person can do this: approving (and changing passkeys) needs a first-party session on the host's pages, which a token with API scopes alone (personal, OAuth, service or agent) isn't; an agent can't change its person's preferences.", "Open the approval page in a browser (aronia cs approve opens it) and approve there; set preferences yourself."),
        Info(RefusedReason.AgentNotAllowed, "Only people and the site's own code can run this operation; an agent token or the admin assistant can't.", "Do it yourself in the admin, or don't try to reach the same result through another operation."),
        Info(RefusedReason.LiveOff, "Presence and the live stream are turned off on this host (Aronia:Live:Enabled).", "Turn them on in the host's configuration; field claims keep working without them."),
        Info(RefusedReason.StepUpRequired, "Approving, changing passkeys, a destructive job run, minting a token or a client secret, or (in People) inviting, recovering, enabling or deleting someone or changing their roles, from a session, needs a recent step-up in the session: a passkey with user verification, or the identity provider's multi-factor sign-in.", "Confirm it's you on the step-up page (the problem's stepUp link), then try again."),
        Info(RefusedReason.AuthorCannotApprove, "Four-eyes is on: whoever wrote to the changeset (themselves or through an agent) can't approve it.", "Ask a colleague who didn't write to it to approve."),
        Info(RefusedReason.AdHocDocumentsOff, "Ad-hoc GraphQL documents are accepted in development; elsewhere only with a read or preview token on a site that enables them (trusted documents come with M9-B2).", "Send a read token for a site with Aronia:GraphQL:Sites:{site}:AdHoc on, or use the REST endpoints."),
        Info(RefusedReason.IntrospectionOff, "GraphQL introspection is answered in development only.", "Read the committed aronia.graphql beside aronia.schema.json (or GET /api/query/v1/graphql/schema)."),
        Info(RefusedReason.LastSignInMethod, "Removing the passkey would leave you no way to sign in here: no other passkey, no password and no identity provider.", "Add another passkey first; or remove it anyway (allowLastSignInMethod) and sign in again through a recovery link: by email where this host sends it, from an administrator, or with the host's recovery-link command."),
        Info(RefusedReason.ServiceClient, "A service client acting with its own access token can't create tokens or clients: they would outlive its secret's rotation and its deletion.", "Sign in as a person, or use a service token, for that."),
        Info(RefusedReason.UserRequired, "Preferences belong to a stored user: a service token or client, Aronia itself, or an identity without a user (the local developer before it signs in on the host's pages) has none.", "Set them as a person signed in to the host (the local developer: sign in on the host's pages once)."),
        Info(RefusedReason.SessionRequired, "The admin assistant takes only a token bound to a person's session on the host's own pages (the admin's); a personal access token, an outside client's OAuth token or a service token can't spend the host's model budget.", "Use the assistant in the admin, or bring your own assistant through the MCP server."),
        Info(RefusedReason.OutsideChangeset, "The admin assistant writes only in its conversation's changeset, and the tool would have written elsewhere (the shared drafts, another changeset) or published.", "Make the change in the conversation's changeset; a person makes the others, and publishes."),
        Info(RefusedReason.DraftLeased, "Someone else holds the edit lease on the part (an open form), and this environment makes edit leases blocking (Aronia:Leases:Blocking): only the holder writes to it.", "Wait until they close it (a lease lapses two minutes after its last renewal), or take it over with drafts.lease and takeOver: true."),
        Info(RefusedReason.Restricted, "The entry is live, but its visibility doesn't admit the reader (the read token's groups, narrowed to the visitor's).",
            "Show the visitor that the page is for others (visibility says who); a read token or visitor groups that include one of them read it."),
        Info(RefusedReason.LocalIdentityNotAllowed, "The local developer identity is issued only by a development environment, over loopback.", "Use a personal access token, or sign in."),

        Info(NotFoundReason.Entry, "No entry has the id, or the actor can't read it.", "Check the id; content the actor can't read is not found too."),
        Info(NotFoundReason.Version, "The entry has no such version.", "List the entry's versions, or read the entry without @version."),
        Info(NotFoundReason.Route, "No route matches the path.", "Check the site, the locale prefix and the path."),
        Info(NotFoundReason.Site, "No site has the id.", "Use a site id from the schema."),
        Info(NotFoundReason.Operation, "No operation has the name.", "See GET /operations for the catalog."),
        Info(NotFoundReason.Endpoint, "The Authoring or Query API has no endpoint at the path.", "Check the path against the API's OpenAPI document (GET openapi.json under its base path)."),
        Info(NotFoundReason.Changeset, "No changeset has the id.", "List changesets with changesets.list."),
        Info(NotFoundReason.Gone, "The path was published once; what was there isn't live any more.", "Remove links to it, or publish the entry again."),
        Info(NotFoundReason.Singleton, "The site has no singleton of the type (and key) yet.", "Create it with entries.create."),
        Info(NotFoundReason.Run, "No run has the id, or it belongs to another actor.", "Use the run id the long-running operation returned."),
        Info(NotFoundReason.Token, "No token has the id, or it belongs to another actor.", "List your tokens with tokens.list."),
        Info(NotFoundReason.Migration, "No content migration with the id is registered in the host.", "Register it with AddContentMigration, or check the id."),
        Info(NotFoundReason.Component, "The entry has no component with the key in that field.", "Read the entry and use a key it returns."),
        Info(NotFoundReason.Job, "The host declares no job with the name.", "List the jobs with jobs.list (aronia jobs ls)."),
        Info(NotFoundReason.JobRun, "There is no job run with the id (finished runs are kept 30 days).", "List a job's runs with jobs.get."),
        Info(NotFoundReason.Webhook, "There is no webhook with the id.", "List the webhooks with webhooks.list."),
        Info(NotFoundReason.Handler, "No event handler of the name is declared here, and none has a cursor.", "List the event handlers with handlers.list (aronia handlers ls)."),
        Info(NotFoundReason.Finding, "The site's statistics hold no finding with the id now.", "List the findings with statistics.findings: one goes away once what it asked for is done."),
        Info(NotFoundReason.HandlerFailure, "The event handler has no parked event (or failing one) with the id.", "List its parked events with handlers.failures (aronia handlers failures)."),
        Info(NotFoundReason.Submission, "There is no form submission with the id, or it is past its time, or the actor's grant for forms.readSubmissions doesn't reach its site or form.",
            "List a form's submissions with forms.listSubmissions; a submission outside the grant answers as one that doesn't exist."),
        Info(NotFoundReason.Delivery, "There is no webhook delivery with the id (deliveries are kept 30 days).", "List a webhook's deliveries with webhooks.deliveries."),
        Info(NotFoundReason.Blob, "No uploaded file has the SHA-256.", "Upload the file first (POST /uploads, aronia upload)."),
        Info(NotFoundReason.Asset, "The asset isn't published, has no file, or its file changed since the URL was made.", "Read the asset again for its current URL; publish it to serve it."),
        Info(NotFoundReason.Draft, "The entry has no draft in that layer, so there is nothing to checkpoint.", "Change the entry first, or name the changeset that holds its draft."),
        Info(NotFoundReason.User, "There is no user with the id.", "List the users with users.list (aronia users ls)."),
        Info(NotFoundReason.Passkey, "You have no passkey with the id.", "List your passkeys with passkeys.list (the account page)."),
        Info(NotFoundReason.Connection, "There is no connection with the id, or it is another user's.", "List your connections with connections.list (aronia connections ls)."),
        Info(NotFoundReason.Client, "There is no registered OAuth client with the id.", "List the registered clients with clients.list (aronia clients ls)."),
        Info(NotFoundReason.SyncSource, "No sync source of the name is configured.", "Add it under Aronia:Sync:Sources:{name} (Url and Token, a read-only token of the source) on this environment's host."),
        Info(NotFoundReason.TrustedDocument, "No trusted GraphQL document is registered with the id (the SHA-256 of its text).", "Register the front end's documents (aronia graphql register, graphql.registerDocuments) before deploying it."),
        Info(NotFoundReason.Host, "No site served here is configured for the URL's host.", "Use the host of a site's origin or one of its aliases (Aronia:Sites:{site}:Origin, :Aliases), or resolve by path with /sites/{site}/resolve."),

        Info(ConflictReason.RevisionMismatch, "The draft or changeset moved on since the revision or version sent, or the revision was read in another view.", "Read it again where the write goes (an entry with the same changeset, or without one for the shared draft) and retry with that revision (sys.revision, or the ETag)."),
        Info(ConflictReason.FieldConflict, "A field the patch changes was changed since the base revision.", "fields[] has both values: merge them and patch again with the revision of the entry read where the write goes (the same changeset, or the shared draft)."),
        Info(ConflictReason.RouteTaken, "Another live page has the route.", "Choose another slug or parent."),
        Info(ConflictReason.NoRoomBetween, "No sort key fits between the two neighbors' keys: they are equal, or adjacent (as 'b' and 'b0').", "Move one of the neighbors (it gets a new key), then try again."),
        Info(ConflictReason.EntryExists, "An entry with the id exists already.", "Update it instead, or use another key."),
        Info(ConflictReason.EntryInAnotherChangeset, "The entry exists only in another changeset that isn't finished, so the plan can't create or update it in its own.",
            "Publish or abandon that changeset (named in 'changeset'; abandoning removes the entries created in it; unschedule a scheduled one first), then apply the plan again; an open one can also take the plan (changeset.id)."),
        Info(ConflictReason.SyncChangesetWaiting, "Another sync changeset is waiting here, with entries in sites the actor doesn't read, so this sync can't continue or finish.",
            "Someone who reads those sites must publish or abandon it, or sync; then sync again."),
        Info(ConflictReason.ConcurrentChange, "A concurrent change got there first, the same idempotency key or confirm token is still claimed, or an external operation failed after it may have acted outside Aronia.", "Retry; read the current state first. If an external operation may already have acted outside Aronia, check there (for a webhook, at its receiver) before confirming again with a new dry run or retrying with a new key."),
        Info(ConflictReason.VariantExists, "The entry already has a variant in the locale.", "Update that variant instead."),
        Info(ConflictReason.ChangesetNotOpen, "The changeset is scheduled, published, failed or abandoned, so it takes no writes.", "Unschedule it, or write into another changeset."),
        Info(ConflictReason.ContentChanged, "The changeset's content changed since the content hash sent.", "Review the changeset again (changesets.diff) and send its new contentHash."),
        Info(ConflictReason.SingletonExists, "The site already has the singleton.", "Update the existing singleton."),
        Info(ConflictReason.IdempotencyKeyReused, "The Idempotency-Key was used for a different request in the last 24 hours.", "Use a new key for a new request; reuse a key only to retry the same request."),
        Info(ConflictReason.ApprovalStale, "What was confirmed or approved has changed since: the confirm token's dry run, or the changeset or plan a person approved (an edit after approval drops it).", "Run the dry run again and confirm with its new token; for an approval, request a review again and have it approved as it is now."),
        Info(ConflictReason.RunFinished, "The run has finished, so it can't be canceled.", "Read the run's result instead."),
        Info(ConflictReason.TooManyRuns, "You have as many unfinished runs as one actor may have at once.", "Wait until one of them ends (runs.list), or cancel one (runs.cancel), then start this one."),
        Info(ConflictReason.SchemaMismatch, "The sync source runs another schema than this environment: sync moves content, not schema.",
            "Deploy the same content model to both environments (apply the schema plan on the older one), then sync again."),
        Info(ConflictReason.SyncSourceChanged, "The sync source is another environment or database than the one the stored cursor was read from (it was restored or replaced).",
            "Pull again with reset: true (aronia sync pull --reset) to read its change feed from the start; the three-way check still protects this environment's changes."),
        Info(ConflictReason.HandlerDeclared, "The event handler is declared by this host, so its cursor and parked events stay.", "Remove the handler from the host's code and deploy first; forget it after that."),
        Info(ConflictReason.HandlerNotBlocked, "The event handler isn't waiting on an event, so there is nothing to skip.", "See handlers.list for where it is; parked events are replayed with handlers.replay."),
        Info(ConflictReason.ChangesetNotPublished, "The changeset isn't published, so it has no versions a version overlay could read.", "Preview an open changeset with changesets (and shared), or name a published one."),
        Info(ConflictReason.PreviewOutdated, "The preview token reads a version overlay built for a model that is no longer applied.", "Make a new preview token with the same versions: it builds the overlay again for the applied model."),
        Info(ConflictReason.TurnRunning, "The admin assistant is already answering the person, in this tab or another: one turn runs at a time.", "Wait until it ends or stop it, then send again. A turn whose host died stops counting after half a minute."),
        Info(ConflictReason.UserExists, "The address is a user who has signed in already, or a disabled user.", "Change their roles with users.setRoles, or enable them with users.enable; a user who lost their passkey recovers it by email."),

        Info(ValidationReason.FieldInvalid, "A field value breaks the field's rules.", "errors[] names the field and the rule."),
        Info(ValidationReason.RequiredMissing, "A required field has no value, and publishing needs one.", "Set the field, then publish."),
        Info(ValidationReason.NotAllowedChild, "The parent doesn't take children of this type.", "Choose a parent whose type allows it."),
        Info(ValidationReason.ParentNotLive, "The page's parent isn't live in the locale.", "Publish the parent first, or in the same changeset."),
        Info(ValidationReason.InvariantNotPublished, "A variant can't go live before the entry's invariant part is published.", "Publish the invariant part first, or with it."),
        Info(ValidationReason.RequiredRefNotLive, "A required reference points to an entry that won't be live.", "Publish the referenced entry first, or with it."),
        Info(ValidationReason.TargetLanguageMissing, "A reference marked [RequiresTargetLanguage] points to an entry with no variant in a language the publishing entry will be live in.",
            "Add the language to the referenced entry (entries.addLocale), or point the reference to an entry that has it; the variant needn't be published."),
        Info(ValidationReason.Referenced, "Published content requires the entry, so it can't be unpublished or deleted.", "Remove the references first (entries.whereUsed lists them)."),
        Info(ValidationReason.LiveChildren, "A page with live children can't stop being live in their locale.", "Unpublish or move the children first."),
        Info(ValidationReason.DraftedChildren, "Pages created in the changeset or moved there by environment sync are drafted under the page being removed from it.", "Remove those pages from the changeset first, or move them elsewhere."),
        Info(ValidationReason.CreatedInChangeset, "What is moved out of the changeset refers to, or is under, entries that exist only there.", "Move the entries in 'entries' out first (changesets.removeEntry with move)."),
        Info(ValidationReason.VisibilityLeftOut, "The entry has a narrower visibility in the changeset, which can't go along into the shared draft.", "Set it outside the changeset first (entries.setVisibility), then move the entry out."),
        Info(ValidationReason.NotUnique, "Another live entry of the type has the value ([Unique]).", "Choose another value."),
        Info(ValidationReason.BreaksScheduled, "The change would make a scheduled changeset fail when it comes due.", "Unschedule that changeset (the fix does), or change it."),
        Info(ValidationReason.EntryDeleted, "The entry is deleted, so its drafts can't be published.", "Restore it first."),
        Info(ValidationReason.ReferenceRestricted, "A required reference points to an entry fewer readers may read than the referrer, so some would get null where the type promises a value.",
            "Make the referenced entry at least as visible as the referrer, narrow the referrer, or make the reference optional."),
        Info(ValidationReason.PublishUntilConflict, "The change would make an end time impossible: something that stays published longer needs it.",
            "Change the end times so what is needed stays live while it is needed, or remove the reference."),
        Info(ValidationReason.PublishUntilPassed, "The entry's end time has already passed, so it would not stay published.",
            "Publish with a later publishUntil, or cancel the end time first with entries.setPublishUntil."),
        Info(ValidationReason.CrossSite, "A reference crosses sites in a way the model doesn't allow.", "Create the entry in the referenced entry's site (set `site`), or reference an entry of the same site or a shared entry."),
        Info(ValidationReason.MountNotLive, "A collection's route needs its mount page, live in the locale.", "Publish the settings singleton's page reference first."),
        Info(ValidationReason.MountInUse, "The mount would disappear while routes below it are live.", "Move or unpublish the pages below it first."),
        Info(ValidationReason.TreeCycle, "The move would make a page its own ancestor, or a changeset's moves and the tree they publish into would together; pages names the pages, each under the next.",
            "Move it under a page outside its subtree; for a changeset that can't publish, move one of the pages out of the loop in the changeset."),
        Info(ValidationReason.RedirectLoop, "The redirect would lead back to itself.", "Point it at a page, not a redirect chain back to it."),
        Info(ValidationReason.AddressReserved, "The address belongs to the CMS, which shares its host name with the site (/admin, /api and the rest), or to the site's front end (/__aronia).", "Choose another address, or give the CMS a host name of its own."),
        Info(ValidationReason.PathTooLong, "The change would put the page, or one below it, at a path of more than 2048 bytes (UTF-8), longer than the one it has. A draft of such a page has no URL.", "Give the page, or one above it, a shorter slug, or move it up."),
        Info(ValidationReason.TreeTooDeep, "The change would put the page, or one below it, more than 64 levels below its site's root page, deeper than it is.", "Put the page further up."),
        Info(ValidationReason.Singleton, "Singletons can't be deleted.", "Change its fields instead."),
        Info(ValidationReason.CheckFailed, "A publish check registered for the entry's content type reported a problem.", "Fix what the check reports, then publish again."),

        Info(NeedsConfirmationReason.ConfirmTokenRequired, "The operation needs the confirm token from its dry run here (an agent publishing, say).", "Run it with dryRun=true, show the result, then repeat it with the confirmToken."),
        Info(NeedsConfirmationReason.ReferencesWillBreak, "The change breaks references.", "Review them in the dry run, then confirm with its token."),
        Info(NeedsConfirmationReason.DestructiveSteps, "The schema plan removes data.", "Review the steps, then apply with allowDestructive: true (and, outside development, the dry run's confirm token)."),

        Info(UnavailableReason.Maintenance, "The host is in maintenance.", "Retry later."),
        Info(UnavailableReason.SchemaPending, "The content model's schema hasn't been applied to this database yet.", "Run schema.apply, or restart the host so it applies the plan."),
        Info(UnavailableReason.SchemaAhead, "The database runs a newer schema this host can't safely run beside.", "Deploy the newer model."),
        Info(UnavailableReason.QueryTimeout, "A Query API read ran longer than the statement timeout (Aronia:Query:StatementTimeout).", "Narrow the query: a smaller limit, a more selective where, fewer expansions."),
        Info(UnavailableReason.ConfirmationTimeout, "A person didn't answer the MCP server's confirmation question within the confirm token's ten minutes, so the call ended. Nothing changed.",
            "Ask again, or show the user the dry run and call again with its confirm token; a new dry run issues a new one."),
        Info(UnavailableReason.EmailUnavailable, "Email can't go out here: no sender (Aronia:Email), no sign-in pages to link to (AddIdentity), or the send failed.", "Configure Aronia:Email and Aronia:Identity:Issuer, then try again."),
        Info(UnavailableReason.EmbeddingsUnavailable, "The embedding provider vector search uses didn't answer.", "Try again, or search with mode=fts; check the provider (Aronia:Search:Vector)."),
        Info(UnavailableReason.SyncSourceUnavailable, "The sync source didn't answer, refused the token, or answered something that isn't its change feed.",
            "Check Aronia:Sync:Sources:{name}:Url and Token (a token of the source with content:read), and that the source runs the same Aronia version."),
        Info(UnavailableReason.DatabaseUnavailable, "The database didn't answer: it is restarting, or the connection to it was lost. Nothing was written.",
            "Retry in a moment (Retry-After); the host reconnects by itself."),
        Info(UnavailableReason.LockTableFull, "The database had no room for another lock, so the operation was rolled back.", "Try again when less is running; if it happens again, raise max_locks_per_transaction on the Postgres server and restart it."),
        Info(UnavailableReason.EntriesBusy, "Another operation was writing very many entries at once and held every entry's lock for longer than a write waits. Nothing was changed.", "Try again when it is done (Retry-After); raising max_locks_per_transaction on the Postgres server lets larger operations run beside other writes."),
        Info(UnavailableReason.ChangesetBusy, "Another operation held the changeset (a schema plan, a large publish or a plan into it) for longer than a write waits. Nothing was changed.", "Try again when it is done (Retry-After)."),
        Info(UnavailableReason.WriteBusy, "Another operation held something the write needs (the publish lock, an entry, a place in the tree, the draft routes, a user's access) for longer than it waits; on SQLite, the database's one right to write. Nothing was changed.", "Try again when it is done (Retry-After); the detail says what was held."),
        Info(UnavailableReason.AssistantOff, "The admin assistant is off on this host: no model is configured (Aronia:Assistant:Models), the database was restored from another environment, or this is a site-only host.", "Configure a model, or adopt the database (aronia env adopt); aronia doctor says why it is off."),
        Info(UnavailableReason.RunInterrupted, "A run was taken up several times and never finished its next steps: its worker stopped, or lost the database, each time. What it finished before is kept in its changeset, unpublished.",
            "See the host's log for why it stopped, then apply the plan again, which resumes the run."),
        Info(UnavailableReason.BlobStoreUnavailable, "The blob store didn't take the file (a folder that isn't writable, a bucket or container out of reach). Nothing was uploaded.",
            "Upload it again later; the host's log says why."),
        Info(UnavailableReason.RestoredDatabase, "The database belongs to another environment (a restored copy): jobs, webhooks, email and other outbound work are off here.",
            "Check that nothing in it points at the other environment, then run aronia env adopt (environment.adopt) to make it this environment's."),

        Info(RateLimitedReason.TooManyStreams, "Too many long-lived streams are open for the token, for the person or on the replica.", "Close another stream, or wait for one to end."),
        Info(RateLimitedReason.TooManyEmails, "Too many emails went to the address in the last hour.", "Wait an hour, or check the address."),
        Info(RateLimitedReason.BudgetSpent, "The person has spent their admin assistant budget for the day (Aronia:Assistant:DailyBudget, in weighted tokens; a day in UTC).", "Wait for the next day (UTC), or ask an administrator to raise the budget."),
        Info(RateLimitedReason.TooManySessions, "The person has as many MCP sessions as one may (Aronia:Mcp:MaxSessionsPerPerson), each with a request running or its event stream open.", "Close an assistant that isn't used, then connect again."),
        Info(RateLimitedReason.TooManyBytes, "The actor's requests under way hold more bytes of JSON bodies than Aronia:RateLimits:BodyBytesPerActor, over the Authoring API and MCP together.", "Wait for the other requests to be answered (Retry-After), and send large ones one after another."),
        Info(RateLimitedReason.TooManyRequests, "Too many requests from the actor, the client or the network in the rate limit's window.", "Wait for Retry-After (RateLimit says what is left), then send fewer requests."),
    ];

    public static ReasonInfo? Find(string code, string reason) => All.FirstOrDefault(r => r.Code == code && r.Reason == reason);

    private static ReasonInfo Info(Enum reason, string description, string hint)
    {
        var r = ReasonRef.From(reason);
        return new ReasonInfo(r.Code, r.Reason, description, hint);
    }
}
