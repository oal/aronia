namespace Aronia.Problems;

// Typed reasons per problem code. They are part of the public contract: clients switch on them.
// Add members freely; never rename or remove one.

public enum UsageReason
{
    BadInput,
    UnknownField,
    UnknownType,
    BadRef,
    BadPath,
    NotSupported,

    /// <summary>The field is retired (read-only until it is pruned), or computed.</summary>
    ReadOnlyField,

    /// <summary>The confirm token is unknown, expired, or was issued for another actor, operation or input.</summary>
    BadConfirmToken,

    /// <summary>A Query API <c>where</c> names a field that isn't a system field or <c>[Filterable]</c>, or an operator the field doesn't take.</summary>
    NotFilterable,

    /// <summary>A Query API <c>sort</c> names a field that isn't a system field or <c>[Sortable]</c>.</summary>
    NotSortable,

    /// <summary>A Query API <c>select</c> doesn't parse, names an unknown field or preset, or nests deeper than allowed.</summary>
    BadSelect,

    /// <summary>A Query API cursor is malformed, tampered with, or belongs to another query.</summary>
    BadCursor,

    /// <summary>An image transform's parameters don't parse, or ask for something the image can't give.</summary>
    BadTransform,

    /// <summary>An upload isn't multipart with one file, or its type isn't allowed where it is used.</summary>
    BadUpload,

    /// <summary>An upload is larger than its kind's size limit.</summary>
    UploadTooLarge,

    /// <summary>An image's dimensions exceed the pixel limit (checked from its header, before decoding).</summary>
    ImageTooLarge,

    /// <summary>A webhook URL isn't an absolute http(s) URL, or points where webhooks may not go.</summary>
    UnsafeUrl,

    /// <summary>A GraphQL document doesn't parse, or isn't valid against the schema, or names no operation to run.</summary>
    BadDocument,

    /// <summary>A GraphQL operation's variables don't coerce to their declared types.</summary>
    BadVariables,

    /// <summary>A GraphQL document is over a limit: its length, tokens, fields, aliases, depth, root fields or the cost budget.</summary>
    TooComplex,

    /// <summary>The API has the path, but not for the request's method (HTTP 405, with <c>Allow</c>).</summary>
    MethodNotAllowed,

    /// <summary>A read by path on a site with a host per locale names no locale: the path alone doesn't say which locale's it is.</summary>
    MissingLocale,

    /// <summary>A Query API <c>where</c> or <c>sort</c> names a field whose visibility doesn't admit the reader (M20-B).</summary>
    FieldHidden,

    /// <summary>An admin assistant turn names another model than its conversation was made with (M22: a conversation keeps its model).</summary>
    ModelChanged,

    /// <summary>An admin assistant conversation is over <c>Aronia:Assistant:MaxConversationTokens</c> (M22): continue in a new one.</summary>
    ConversationTooLong,
}

public enum UnauthenticatedReason
{
    MissingToken,
    InvalidToken,
    TokenExpired,
    TokenRevoked,

    /// <summary>The entry is live, but its visibility admits only signed-in readers; the reader has no read token or visitor groups (M20).</summary>
    Restricted,
}

public enum RefusedReason
{
    MissingPermission,

    /// <summary>The permission comes from a role mapped by an identity provider, whose last sign-in is too long ago for connections, personal tokens and stored work.</summary>
    ProviderSignInRequired,
    MissingScope,
    EnvironmentPolicy,

    /// <summary>This environment's <c>Aronia:Sync:PushFrom</c> doesn't list the environment pushing content to it.</summary>
    SyncPushNotAccepted,
    DestructiveNotAllowed,

    /// <summary>The resource is configured in code or configuration, so the API can't change it.</summary>
    ConfiguredInCode,

    /// <summary>An image transform outside the transform policy has no valid signature.</summary>
    SignatureRequired,

    /// <summary>Only a development environment, over loopback, issues the local developer identity.</summary>
    LocalIdentityNotAllowed,

    /// <summary>An administrator can't disable or delete their own user.</summary>
    OwnUser,

    /// <summary>
    /// The change would leave nobody holding <c>roles.manage</c>: it takes it from the last user who holds it through
    /// stored roles, and no configuration grant gives it (M15-B2).
    /// </summary>
    LastRoleManager,

    /// <summary>The environment policy requires a person's approval (of the changeset, or of the schema plan) first.</summary>
    ApprovalRequired,

    /// <summary>Approving needs a person in a first-party session: a token with API scopes alone can't approve (and an agent can't set its person's preferences).</summary>
    PersonRequired,

    /// <summary>Only people and the site's own code may run the operation: an agent token or the admin assistant is refused.</summary>
    AgentNotAllowed,

    /// <summary>Presence and the live stream are turned off on this host (<c>Aronia:Live:Enabled</c>). Field claims still work.</summary>
    LiveOff,

    /// <summary>Approving needs a recent step-up in the session (a passkey with user verification, or the provider's multi-factor sign-in).</summary>
    StepUpRequired,

    /// <summary>Four-eyes: the approver wrote to the changeset (themselves or through an agent).</summary>
    AuthorCannotApprove,

    /// <summary>A service client acting with its own access token can't create tokens or clients.</summary>
    ServiceClient,

    /// <summary>Removing the passkey would leave the user no way to sign in (no other passkey, password or identity provider).</summary>
    LastSignInMethod,

    /// <summary>Ad-hoc GraphQL documents aren't accepted here: outside development, only with a read or preview token on a site that enables them.</summary>
    AdHocDocumentsOff,

    /// <summary>GraphQL introspection is answered in development only.</summary>
    IntrospectionOff,

    /// <summary>The entry is live, but its visibility doesn't admit the reader (M20).</summary>
    Restricted,

    /// <summary>Preferences belong to a user: a service, Aronia itself, or a user id without a stored user has none.</summary>
    UserRequired,

    /// <summary>Someone else holds the edit lease on the part, and edit leases are blocking (<c>Aronia:Leases:Blocking</c>).</summary>
    DraftLeased,

    /// <summary>The admin assistant's turns take only a token bound to a person's session on the host's pages (M22, ADR 0025).</summary>
    SessionRequired,

    /// <summary>The admin assistant's write would go outside its conversation's changeset (M22).</summary>
    OutsideChangeset,
}

public enum NotFoundReason
{
    Entry,
    Version,
    Route,
    Site,
    Operation,

    /// <summary>There is no changeset with the id.</summary>
    Changeset,

    /// <summary>The user has no passkey with the id.</summary>
    Passkey,

    /// <summary>The path was published once; what was there is no longer live.</summary>
    Gone,

    /// <summary>A singleton of the type doesn't exist in the site yet.</summary>
    Singleton,

    /// <summary>There is no run with the id (or it belongs to someone else).</summary>
    Run,

    /// <summary>There is no token with the id (or it belongs to someone else).</summary>
    Token,

    /// <summary>No content migration with the id is registered.</summary>
    Migration,

    /// <summary>The entry has no component with the key.</summary>
    Component,

    Job,

    JobRun,

    Webhook,

    Delivery,

    Blob,

    /// <summary>An asset that isn't published, has no file, or whose file changed since the URL was made.</summary>
    Asset,

    /// <summary>The entry has no draft in the layer named (nothing to checkpoint).</summary>
    Draft,

    /// <summary>No served site is configured for the URL's host (<c>GET /resolve?url=</c>).</summary>
    Host,

    /// <summary>The Authoring or Query API has no endpoint at the path.</summary>
    Endpoint,

    /// <summary>There is no user with the id.</summary>
    User,

    /// <summary>There is no connection with the id (or it is someone else's).</summary>
    Connection,

    /// <summary>There is no registered OAuth client with the id.</summary>
    Client,

    /// <summary>No trusted GraphQL document is registered with the id (<c>graphql.registerDocuments</c>).</summary>
    TrustedDocument,

    /// <summary>No sync source of the name is configured (<c>Aronia:Sync:Sources</c>; M10-B).</summary>
    SyncSource,

    /// <summary>The site's statistics hold no finding with the id now (<c>statistics.dismiss</c>).</summary>
    Finding,

    /// <summary>No event handler of the name is declared here or has a cursor (M18-A).</summary>
    Handler,

    /// <summary>The event handler has no parked or failing event with the id (M18-A).</summary>
    HandlerFailure,

    /// <summary>There is no form submission with the id that the actor may read (issue 829).</summary>
    Submission,

    /// <summary>There is no comment (or reply) with the id on an entry the actor can read.</summary>
    Comment,
}

public enum ConflictReason
{
    RevisionMismatch,
    FieldConflict,
    RouteTaken,
    EntryExists,
    ConcurrentChange,

    /// <summary>The entry already has a variant in the locale.</summary>
    VariantExists,

    /// <summary>The changeset isn't open for writing (it is scheduled, published, failed or abandoned).</summary>
    ChangesetNotOpen,

    /// <summary>The changeset's content changed since the content hash the caller sent.</summary>
    ContentChanged,

    /// <summary>The site already has the singleton (of the key) being created.</summary>
    SingletonExists,

    /// <summary>The idempotency key was used before for a different request.</summary>
    IdempotencyKeyReused,

    /// <summary>What the confirm token's dry run showed has changed since: run the dry run again and confirm what it shows now.</summary>
    ApprovalStale,

    /// <summary>The run has finished, so it can't be cancelled.</summary>
    RunFinished,

    /// <summary>The caller has as many unfinished runs as one actor may have: another starts when one of them ends.</summary>
    TooManyRuns,

    /// <summary>The address is a user who has signed in already (or is disabled), so there is nobody to invite.</summary>
    UserExists,

    /// <summary>A sync source runs another schema than this environment (sync moves content, not schema; M10-B).</summary>
    SchemaMismatch,

    /// <summary>A sync source is another environment (or database) than the one the stored cursor came from (M10-B).</summary>
    SyncSourceChanged,

    /// <summary>No sort key fits between two siblings' stored keys (written outside Aronia: equal, or adjacent like "b" and "b0").</summary>
    NoRoomBetween,

    /// <summary>
    /// A plan's create step names an entry that exists only in another changeset that isn't finished (open, in review,
    /// scheduled or failed): publish or abandon that changeset, or apply the plan into it.
    /// </summary>
    EntryInAnotherChangeset,

    /// <summary>A sync source's pending changeset is waiting, with entries in sites the actor doesn't read: someone who reads them must publish or abandon it, or sync.</summary>
    SyncChangesetWaiting,

    /// <summary>The event handler is declared by this host, so its cursor stays (M18-A: only one no longer declared is forgotten).</summary>
    HandlerDeclared,

    /// <summary>The event handler isn't blocked on an event (nothing failing at its cursor), so there is nothing to skip (M18-A).</summary>
    HandlerNotBlocked,

    /// <summary>The person already has a running turn of the admin assistant, in any tab, session or replica (M22).</summary>
    TurnRunning,

    /// <summary>The changeset isn't published, so it has no versions to read as a version overlay (M24-B).</summary>
    ChangesetNotPublished,

    /// <summary>A preview token's version overlay was built for a model that is no longer applied (M24-B): a new token builds it again.</summary>
    PreviewOutdated,

    /// <summary>The comment is resolved, so it can't be marked as fixed in a changeset.</summary>
    CommentResolved,

    /// <summary>The entry has as many open comments as one may have, or the comment as many replies.</summary>
    TooManyComments,
}

public enum NeedsConfirmationReason
{
    /// <summary>The operation needs the confirm token from its dry run.</summary>
    ConfirmTokenRequired,

    /// <summary>The change breaks references; confirm it with the token from its dry run.</summary>
    ReferencesWillBreak,

    /// <summary>The schema plan removes data; it applies only when asked to (and, outside development, confirmed).</summary>
    DestructiveSteps,
}

public enum ValidationReason
{
    FieldInvalid,
    RequiredMissing,
    NotAllowedChild,
    ParentNotLive,

    /// <summary>A variant can't go live while the entry's invariant part has never been published.</summary>
    InvariantNotPublished,

    /// <summary>A required reference points to an entry that won't be live.</summary>
    RequiredRefNotLive,

    /// <summary>A reference marked <c>[RequiresTargetLanguage]</c> points to an entry with no variant in a language the publishing entry will be live in.</summary>
    TargetLanguageMissing,

    /// <summary>Published content requires the entry (a required reference), so it can't be unpublished or deleted.</summary>
    Referenced,

    /// <summary>A tree page with live children can't stop being live in their locale.</summary>
    LiveChildren,

    /// <summary>
    /// Pages created in the changeset or moved there by environment sync are drafted under the entry being removed from
    /// it, so it can't go: their drafts name it as their parent.
    /// </summary>
    DraftedChildren,

    /// <summary>What is moved out of a changeset refers to, or is under, other entries that only the changeset has.</summary>
    CreatedInChangeset,

    /// <summary>An entry moved out of a changeset would lose the narrower visibility it has there.</summary>
    VisibilityLeftOut,

    /// <summary>Another live entry of the type already has this value (<c>[Unique]</c>).</summary>
    NotUnique,

    /// <summary>The change would make a scheduled changeset fail when it comes due.</summary>
    BreaksScheduled,

    /// <summary>The entry is deleted, so its drafts can't be published without restoring it.</summary>
    EntryDeleted,

    /// <summary>
    /// A reference crosses sites: a site-scoped entry points to another site's entry, or a shared entry has a required
    /// reference to a site-scoped one.
    /// </summary>
    CrossSite,

    /// <summary>A collection's route needs its mount: the singleton's page reference, live in the locale.</summary>
    MountNotLive,

    /// <summary>The mount would disappear while routes below it are live.</summary>
    MountInUse,

    /// <summary>A move would make a page its own ancestor.</summary>
    TreeCycle,

    /// <summary>A manual redirect would redirect to itself, directly or through other redirects.</summary>
    RedirectLoop,

    /// <summary>A page or manual redirect would be at an address of the CMS, which shares its host name with the site, or of the front end.</summary>
    AddressReserved,

    /// <summary>A page would be at a path longer than one may be (<c>RoutePaths.MaxBytes</c>).</summary>
    PathTooLong,

    /// <summary>A page would be more levels below its site's root than one may be (<c>RoutePaths.MaxDepth</c>).</summary>
    TreeTooDeep,

    /// <summary>Singletons can't be deleted.</summary>
    Singleton,

    /// <summary>A required reference points to an entry fewer readers may read than the referrer (its effective visibility is narrower; M20).</summary>
    ReferenceRestricted,

    /// <summary>The change would make an end time impossible: a reference, a page below, or a mount would outlive what it needs.</summary>
    PublishUntilConflict,

    /// <summary>The entry being published has an end time that has already passed; it is taken down before it goes live again.</summary>
    PublishUntilPassed,

    /// <summary>A publish check registered for the entry's content type reported a problem (<c>IValidator&lt;T&gt;</c>).</summary>
    CheckFailed,
}

public enum UnavailableReason
{
    Maintenance,
    SchemaPending,

    /// <summary>The database has applied a newer schema that this host's model can't safely run beside.</summary>
    SchemaAhead,

    /// <summary>A Query API read ran longer than its statement timeout.</summary>
    QueryTimeout,

    /// <summary>A person didn't answer an MCP confirmation question within the confirm token's lifetime.</summary>
    ConfirmationTimeout,

    /// <summary>Email can't go out: no sender, no sign-in pages to link to, or the send failed.</summary>
    EmailUnavailable,

    /// <summary>The embedding provider vector search uses didn't answer (M10-A).</summary>
    EmbeddingsUnavailable,

    /// <summary>The database was restored from another environment: outbound work is off until it is adopted (M10-B).</summary>
    RestoredDatabase,

    /// <summary>A sync source didn't answer, or answered something that isn't its change feed (M10-B).</summary>
    SyncSourceUnavailable,

    /// <summary>The database didn't answer: it is restarting, or the connection to it was lost.</summary>
    DatabaseUnavailable,

    /// <summary>The database had no room for another lock (Postgres' <c>max_locks_per_transaction</c>).</summary>
    LockTableFull,

    /// <summary>Another operation writes very many entries and holds every entry's lock, longer than a write waits for it.</summary>
    EntriesBusy,

    /// <summary>Another operation held a changeset for longer than a write waits for it.</summary>
    ChangesetBusy,

    /// <summary>Another operation held something a write needs, such as the publish lock or an entry, for longer than it waits.</summary>
    WriteBusy,

    /// <summary>The blob store didn't take a file (a folder that isn't writable, a bucket or container out of reach).</summary>
    BlobStoreUnavailable,

    /// <summary>The admin assistant is off on this host (M22): no model configured, a restored database, or a site-only host.</summary>
    AssistantOff,

    /// <summary>A run was taken up several times without getting further: its workers stopped each time.</summary>
    RunInterrupted,
}

public enum RateLimitedReason
{
    /// <summary>The actor has more bytes of request bodies in flight than <c>Aronia:RateLimits:BodyBytesPerActor</c>.</summary>
    TooManyBytes,

    /// <summary>Too many long-lived streams (preview and live streams) are open for the token, for the person or on the replica.</summary>
    TooManyStreams,

    /// <summary>Too many emails to one address (invitations) in the last hour.</summary>
    TooManyEmails,

    /// <summary>Too many requests from the actor, the client or the network in the rate limit's window (M10-A).</summary>
    TooManyRequests,

    /// <summary>The person has spent the admin assistant's daily budget (M22, <c>Aronia:Assistant:DailyBudget</c>, a day in UTC).</summary>
    BudgetSpent,

    /// <summary>The person has as many MCP sessions as one may (<c>Aronia:Mcp:MaxSessionsPerPerson</c>), none of them idle.</summary>
    TooManySessions,
}

/// <summary>Builds problem exceptions with typed reasons: <c>throw Fail.Validation(...)</c>.</summary>
public static class Fail
{
    public static ProblemException Usage(UsageReason reason, string detail, string? hint = null, IReadOnlyList<ProblemError>? errors = null) =>
        Create(ProblemCode.Usage, reason.ToString(), "The request is invalid", detail, hint, errors);

    public static ProblemException Unauthenticated(UnauthenticatedReason reason, string detail, string? hint = null) =>
        Create(ProblemCode.Unauthenticated, reason.ToString(), "Authentication is required", detail, hint);

    public static ProblemException Refused(RefusedReason reason, string detail, string? hint = null) =>
        Create(ProblemCode.Refused, reason.ToString(), "The operation was refused", detail, hint);

    /// <summary>A refusal with a fix (the next step a person or agent can take) and extension members (an approval page, say).</summary>
    public static ProblemException Refused(RefusedReason reason, string detail, string? hint, ProblemFix? fix, System.Text.Json.Nodes.JsonObject? extensions) =>
        Create(ProblemCode.Refused, reason.ToString(), "The operation was refused", detail, hint, null, extensions, fix);

    /// <summary>
    /// A direct read of a live entry the reader isn't admitted to (docs/spec/09-security.md#visibility-m20): 401 for a reader
    /// who isn't signed in (no read token, or one narrowed to no visitor), 403 otherwise, with the effective visibility it
    /// needs as <c>visibility</c> (its requirements, each a list of names any of which admits a reader).
    /// </summary>
    public static ProblemException Restricted(bool signedIn, IReadOnlyList<IReadOnlyList<string>> visibility, string detail)
    {
        var extensions = new System.Text.Json.Nodes.JsonObject
        {
            ["visibility"] = new System.Text.Json.Nodes.JsonArray([.. visibility.Select(r => (System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonArray([.. r.Select(n => (System.Text.Json.Nodes.JsonNode)System.Text.Json.Nodes.JsonValue.Create(n))]))]),
        };
        return signedIn
            ? Create(ProblemCode.Refused, nameof(RefusedReason.Restricted), "The content is restricted", detail,
                "The reader isn't in a group the content's visibility admits.", null, extensions)
            : Create(ProblemCode.Unauthenticated, nameof(UnauthenticatedReason.Restricted), "The content is restricted", detail,
                "Sign the visitor in and read with a read token that names their groups.", null, extensions);
    }
    /// <summary>A refusal naming what it refuses, one error each (the entries outside a grant's limits).</summary>
    public static ProblemException Refused(RefusedReason reason, string detail, string? hint, IReadOnlyList<ProblemError> errors) =>
        Create(ProblemCode.Refused, reason.ToString(), "The operation was refused", detail, hint, errors);

    public static ProblemException NotFound(NotFoundReason reason, string detail, string? hint = null) =>
        Create(ProblemCode.NotFound, reason.ToString(), "Not found", detail, hint);

    public static ProblemException Conflict(ConflictReason reason, string detail, string? hint = null, IReadOnlyList<ProblemError>? errors = null, System.Text.Json.Nodes.JsonObject? extensions = null,
        ProblemFix? fix = null) =>
        Create(ProblemCode.Conflict, reason.ToString(), "The change conflicts with the current state", detail, hint, errors, extensions, fix);

    public static ProblemException Validation(ValidationReason reason, string title, string? detail, string? hint = null, IReadOnlyList<ProblemError>? errors = null, ProblemFix? fix = null,
        System.Text.Json.Nodes.JsonObject? extensions = null) =>
        Create(ProblemCode.Validation, reason.ToString(), title, detail, hint, errors, extensions, fix);

    public static ProblemException NeedsConfirmation(NeedsConfirmationReason reason, string title, string detail, string? hint = null, IReadOnlyList<ProblemError>? errors = null, ProblemFix? fix = null) =>
        Create(ProblemCode.NeedsConfirmation, reason.ToString(), title, detail, hint, errors, null, fix);

    public static ProblemException RateLimited(RateLimitedReason reason, string detail, string? hint = null) =>
        Create(ProblemCode.RateLimited, reason.ToString(), "Too many requests", detail, hint);

    public static ProblemException Unavailable(UnavailableReason reason, string detail, string? hint = null) =>
        Create(ProblemCode.Unavailable, reason.ToString(), "The service is unavailable", detail, hint);

    /// <summary>The database had no room for another lock (<see cref="Storage.IStorage.IsOutOfLocks"/>).</summary>
    public static ProblemException LockTableFull() =>
        Unavailable(UnavailableReason.LockTableFull,
            "The database has no room for more locks: Postgres' lock table is full, and its size follows max_locks_per_transaction. Nothing was changed.",
            "Try again when less is running. If it happens again, raise max_locks_per_transaction (64 by default) on the Postgres server and restart it.");

    /// <summary>A write waited too long for an operation over very many entries (<see cref="Storage.IStorage.IsEntriesBusy"/>).</summary>
    public static ProblemException EntriesBusy() =>
        Unavailable(UnavailableReason.EntriesBusy,
            "Another operation is writing very many entries at once (a schema plan, a large publish, a move of a large section), and every entry waits for it. Nothing was changed.",
            "Try again when it is done (Retry-After). Raising max_locks_per_transaction on the Postgres server lets larger operations run beside other writes.");

    /// <summary>A write waited too long for a changeset another operation holds (docs/adr/0022, <i>Waiting</i>).</summary>
    public static ProblemException ChangesetBusy() =>
        Unavailable(UnavailableReason.ChangesetBusy,
            "Another operation holds this changeset (a schema plan, or a large publish or plan into it) for longer than a write waits. Nothing was changed.",
            "Try again when it is done (Retry-After).");

    /// <summary>A write waited too long for something else another operation holds, named by <paramref name="held"/>.</summary>
    public static ProblemException WriteBusy(string held) =>
        Unavailable(UnavailableReason.WriteBusy,
            $"Another operation held {held} for longer than a write waits. Nothing was changed.",
            "Try again when it is done (Retry-After).");

    /// <summary>
    /// Whether this is <see cref="ChangesetBusy"/>, <see cref="EntriesBusy"/> or <see cref="WriteBusy"/>: another operation holds
    /// what was waited for, nothing was changed, and the same call works once the holder is done. The one list of those reasons.
    /// </summary>
    public static bool IsBusy(Exception exception) => exception is ProblemException problem && IsBusy(problem.Problem);

    /// <summary>As <see cref="IsBusy(Exception)"/>, for a problem.</summary>
    public static bool IsBusy(Problem problem) => problem is { Code: ProblemCode.Unavailable, Reason: "changesetBusy" or "entriesBusy" or "writeBusy" };

    private static ProblemException Create(
        ProblemCode code, string reason, string title, string? detail, string? hint,
        IReadOnlyList<ProblemError>? errors = null, System.Text.Json.Nodes.JsonObject? extensions = null, ProblemFix? fix = null) =>
        new(new Problem
        {
            Code = code,
            Reason = CamelCase(reason),
            Title = title,
            Detail = detail,
            Hint = hint,
            Errors = errors ?? [],
            Extensions = extensions,
            Fix = fix,
        });

    public static string CamelCase(string value) =>
        string.IsNullOrEmpty(value) ? value : char.ToLowerInvariant(value[0]) + value[1..];
}
