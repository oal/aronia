using System.Text.Json.Serialization;
using Aronia.Json;

namespace Aronia.Operations;

/// <summary>What an operation does, for policy, confirmation and tool annotations.</summary>
[JsonConverter(typeof(CamelCaseEnumConverter<Effect>))]
public enum Effect
{
    Read,
    Write,
    Publish,
    Destructive,
    External,
}

/// <summary>
/// Declares an operation: a named management action, defined once and projected onto every surface. Put it on a
/// record that implements <see cref="IOperation{TResult}"/>; the source generator binds it to its handler.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class OperationAttribute(string name) : Attribute
{
    public string Name { get; } = name;

    /// <summary>What the operation does. Every operation names it (<c>ARN0105</c>): a read is neither dry-run nor confirmed.</summary>
    public Effect Effect { get; set; }

    /// <summary>
    /// The scope a token needs, such as <c>content:write</c>. Every operation names one, or <see cref="Scopes.None"/>
    /// (<c>ARN0105</c>).
    /// </summary>
    public string Scope { get; set; } = "";

    public string Summary { get; set; } = "";

    public bool Idempotent { get; set; }

    /// <summary>
    /// Permissions the operation needs beyond the one its scope implies (<see cref="Access.Permissions"/>), such as
    /// <c>content.publish</c> for an operation that always publishes. Input-dependent ones come from
    /// <see cref="IRequiresPermissions"/>. The build warns (<c>ARN0106</c>) of an operation that writes and has none from
    /// any of them: everyone who can sign in may run it.
    /// </summary>
    public string[]? Permissions { get; set; }

    /// <summary>The operation can remove data (a schema apply with prunes, say): MCP marks it <c>destructiveHint</c>.</summary>
    public bool Destructive { get; set; }

    /// <summary>The operation can return a run (202) instead of its result, for work applied in chunks.</summary>
    public bool LongRunning { get; set; }

    /// <summary>
    /// The most bytes of JSON its input may have (<see cref="InputSizes"/>), which every surface holds it to: a larger one is
    /// refused (<c>usage</c>/<c>tooComplex</c>) without being read. Declare the smallest that takes what the operation is for.
    /// </summary>
    public int MaxInputBytes { get; set; } = InputSizes.Default;

    /// <summary>The configuration key a host can change <see cref="MaxInputBytes"/> with, where some sites need more (<c>Aronia:Plans:MaxRequestBytes</c>).</summary>
    public string? MaxInputBytesSetting { get; set; }

    /// <summary>
    /// Only people and the site's own code may run it: an agent or the admin assistant is refused (<c>agentNotAllowed</c>),
    /// and neither MCP server nor the assistant offers it as a tool.
    /// </summary>
    public bool NoAgents { get; set; }
}

/// <summary>
/// An example input for an operation, as JSON, shown in <c>GET /operations</c>, OpenAPI and MCP tool descriptions.
/// Every operation has at least one (a docs test checks).
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class OperationExampleAttribute(string summary, string input) : Attribute
{
    public string Summary { get; } = summary;

    /// <summary>The input as JSON (route and query values included, as properties).</summary>
    public string Input { get; } = input;
}

/// <summary>
/// The problem reasons an operation can return beyond the ones every operation can (<see cref="Problems.ReasonCatalog.Common"/>):
/// members of the typed reason enums (<c>ConflictReason.RevisionMismatch</c>, ...).
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class OperationReasonsAttribute(params object[] reasons) : Attribute
{
    public object[] Reasons { get; } = reasons;
}

/// <summary>
/// An input whose permissions depend on its values: a plan that publishes needs <c>content.publish</c>.
/// The executor checks them with the static ones, before the handler runs.
/// </summary>
public interface IRequiresPermissions
{
    IEnumerable<string> RequiredPermissions { get; }
}

/// <summary>
/// An operation with effect <see cref="Effect.External"/> whose handler only writes in its transaction, such as one
/// that queues work for a job to send later: a failure in the handler hasn't reached outside Aronia and gets no warning
/// that it may have acted. Operations that send in a preparer or handler don't implement it.
/// </summary>
internal interface IExternalHandlerWritesOnly;

/// <summary>
/// An operation input that changes what a user may do (their grants, whether they may act at all). The executor takes that
/// user's access lock exclusively before anything is read (docs/adr/0022-event-consumers-read-in-transaction-order.md, lock
/// order): the user's writes in flight finish first, and a later one reads their rights as they are then. Never take the lock
/// in the handler instead: the actor's own is held by then, and the two are taken in one order.
/// </summary>
internal interface IChangesAccess
{
    /// <summary>The id of the user whose access changes, as stored; null when this call changes nobody's.</summary>
    string? AccessOf { get; }
}

/// <summary>
/// The REST-shaped HTTP projection of an operation. The path is relative to the Authoring API base path; route
/// parameters bind to input properties of the same (camelCase) name.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class HttpEndpointAttribute(string method, string path) : Attribute
{
    public string Method { get; } = method;

    public string Path { get; } = path;

    public int SuccessStatus { get; set; } = 200;
}

/// <summary>
/// Exposes an operation as an MCP tool (docs/spec/08-agents.md#tools): both MCP servers (<c>aronia mcp</c> and the
/// remote one at <c>/mcp</c>) list it with this name, title and description, its input schema and annotations from the
/// operation's metadata (<see cref="McpToolRules"/>). The core's curated tools (<c>find_entries</c>, <c>update_entry</c>,
/// <c>publish_changeset</c>, …) are declared this way on their operations, and so are modules' own tools; the servers
/// read them from the catalog (<c>GET /operations</c>), so there is one definition.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class McpToolAttribute(string name) : Attribute
{
    /// <summary>The tool's name, snake_case (<c>send_newsletter</c>).</summary>
    public string Name { get; } = name;

    /// <summary>What the tool does and when to use it, for the model. Defaults to the operation's summary.</summary>
    public string? Description { get; set; }

    /// <summary>A short human-readable title (<c>Find entries</c>). Defaults to the name with spaces.</summary>
    public string? Title { get; set; }

    /// <summary>
    /// The admin assistant offers the tool too (docs/spec/08-agents.md#its-tools): the same name, description, schema and
    /// annotations as the MCP servers'. The set is the same for every person on the host; the executor refuses what a
    /// person may not do. Modules' tools may set it as well.
    /// </summary>
    public bool Assistant { get; set; }
}

/// <summary>Marks the partial static class the generator fills with an assembly's operation descriptors.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class OperationCatalogAttribute : Attribute
{
    /// <summary>The module the operations come with (<c>statistics</c>): a host has them only when it adds it, and OpenAPI says so.</summary>
    public string? Module { get; set; }
}

/// <summary>The OAuth scopes (docs/spec/09-security.md#effective-rights): coarse, picked on the consent page and carried by tokens.</summary>
public static class Scopes
{
    /// <summary>
    /// What an operation names as its scope when it needs none: whoever is signed in to the Authoring API may run it, whatever
    /// their token's scopes, unless it names <see cref="OperationAttribute.Permissions"/>. No token has it: the catalog's
    /// metadata has an empty scope for it.
    /// </summary>
    public const string None = "none";

    public const string ContentRead = "content:read";
    public const string ContentWrite = "content:write";
    public const string ContentPublish = "content:publish";
    public const string ContentDelete = "content:delete";
    public const string SchemaApply = "schema:apply";
    public const string Admin = "admin";

    /// <summary>
    /// Sends counts to the statistics module's endpoint, and nothing else (docs/spec/09-security.md#statistics): it covers no
    /// permission, a token with it alone is refused every operation, and neither <c>*</c> nor <see cref="Admin"/> stands
    /// for it there. Only a service token that names it has it.
    /// </summary>
    public const string StatisticsCollect = "statistics:collect";

    /// <summary>
    /// Sends a form submission to the forms package's endpoint, and nothing else: a service token has it only by name, it
    /// is left out of <see cref="Default"/>, and a token with it alone (or with <see cref="StatisticsCollect"/> alone) is
    /// refused every operation.
    /// </summary>
    public const string FormsSubmit = "forms:submit";

    /// <summary>
    /// Covers <c>forms.readSubmissions</c>: reading a form's submissions and recipients, and despite its name also changing
    /// them (marking submissions as handled or spam, deleting them, replacing the recipients). A service or personal token has it by name, and it is left out of <see cref="Default"/>.
    /// </summary>
    public const string FormsRead = "forms:read";

    /// <summary>Every scope a token can be given by name.</summary>
    public static IReadOnlyList<string> All { get; } = [ContentRead, ContentWrite, ContentPublish, ContentDelete, SchemaApply, Admin, StatisticsCollect, FormsSubmit, FormsRead];

    /// <summary>What a token gets when nobody names its scopes: all of them but the send-only and forms scopes.</summary>
    public static IReadOnlyList<string> Default { get; } = [.. All.Where(s => s is not (StatisticsCollect or FormsSubmit or FormsRead))];
}
