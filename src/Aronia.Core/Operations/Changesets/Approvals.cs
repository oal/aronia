namespace Aronia.Operations.Changesets;

/// <summary>
/// <c>Aronia:Approvals</c> (docs/spec/09-security.md#approvals and #environments-and-policies): when publishing needs a
/// person's approval of the changeset, and what approving needs.
/// </summary>
public sealed class ApprovalOptions
{
    /// <summary>How recent a session's step-up must be to approve (a passkey, or the provider's multi-factor sign-in). Default 10 minutes.</summary>
    public TimeSpan StepUpWindow { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Four-eyes: whoever wrote to a changeset (themselves or through an agent) can't approve it. Default off.</summary>
    public bool FourEyes { get; set; }

    /// <summary>Every changeset publish (and schedule) needs an approval. Default off.</summary>
    public bool Required { get; set; }

    /// <summary>Changesets that change entries of these sites need an approval.</summary>
    public List<string> Sites { get; set; } = [];

    /// <summary>Changesets that change entries of these content types need an approval.</summary>
    public List<string> Types { get; set; } = [];

    /// <summary>
    /// Publishing by these kinds of client needs an approval of the changeset: <c>agent</c> (agent clients: MCP hosts,
    /// coding agents), <c>service</c> (service tokens and clients), <c>person</c> (people's own clients). Null takes the
    /// environment's default: <c>agent</c> in production (agent clients may publish only with a person's approval), none
    /// elsewhere.
    /// </summary>
    public List<string>? Clients { get; set; }

    /// <summary>Changesets an agent wrote to need an approval, whoever publishes them. Default off.</summary>
    public bool AgentChangesets { get; set; }

    /// <summary>The client kinds that need an approval, with the environment's default for <see cref="Clients"/>.</summary>
    public IReadOnlyList<string> ClientsOr(IReadOnlyList<string> environmentDefault) => Clients ?? environmentDefault;
}

/// <summary>What a publish is: who publishes, which types and sites it changes, and whether an agent wrote to it.</summary>
public sealed record ApprovalSubject(Actor Publisher, IReadOnlyCollection<string> Types, IReadOnlyCollection<string?> Sites, bool AgentAuthored);

/// <summary>
/// The environment policy's approval rules (docs/spec/09-security.md#environments-and-policies), asked by the domain core
/// for every change to published state: a changeset's publish and schedule (it then needs a person's valid approval of its
/// content hash), and a change made now without a changeset (refused where an approval would be needed: there is nothing
/// to approve).
/// </summary>
public interface IApprovalPolicy
{
    ApprovalOptions Options { get; }

    /// <summary>Why the publish needs a person's approval (a short phrase for the problem), or null when it doesn't.</summary>
    string? Requires(ApprovalSubject subject);
}

/// <summary>The default approval policy: <see cref="ApprovalOptions"/>, with the environment's default client kinds.</summary>
public sealed class ApprovalPolicy(ApprovalOptions options, IReadOnlyList<string>? environmentClients = null) : IApprovalPolicy
{
    /// <summary>Client kinds whose publishes need an approval in production unless configured: agent clients.</summary>
    public static IReadOnlyList<string> ProductionClients { get; } = [ClientKinds.Agent];

    public ApprovalOptions Options { get; } = options;

    private readonly IReadOnlyList<string> _clients = options.ClientsOr(environmentClients ?? []);

    /// <summary>
    /// Whether this policy can require an approval for some publish at all: false only when no rule is on and no
    /// client kind needs one, so a check that only matters where approving applies can skip reading anything.
    /// </summary>
    public bool MayRequire => Options.Required || Options.Sites.Count > 0 || Options.Types.Count > 0 || Options.AgentChangesets || _clients.Count > 0;

    public string? Requires(ApprovalSubject subject)
    {
        ArgumentNullException.ThrowIfNull(subject);
        var actor = subject.Publisher;
        if (actor.IsAronia)
        {
            return null;
        }
        if (Options.Required)
        {
            return "this environment needs a person's approval for every publish";
        }
        // The site's own code (system:{name}) publishes as a service would.
        var kind = actor.Agent ? ClientKinds.Agent : actor.Kind is ActorKind.Service or ActorKind.System ? ClientKinds.Service : ClientKinds.Person;
        if (_clients.Contains(kind))
        {
            return kind == ClientKinds.Agent ? "agent clients may publish here only with a person's approval of the changeset"
                : $"{(kind == ClientKinds.Service ? "services" : "people's own clients")} publish here only with a person's approval";
        }
        if (Options.AgentChangesets && subject.AgentAuthored)
        {
            return "an agent wrote to it, and such changesets need a person's approval here";
        }
        if (subject.Types.FirstOrDefault(Options.Types.Contains) is { } type)
        {
            return $"changes to '{type}' need a person's approval here";
        }
        if (subject.Sites.OfType<string>().FirstOrDefault(Options.Sites.Contains) is { } site)
        {
            return $"changes to the site '{site}' need a person's approval here";
        }
        return null;
    }
}

/// <summary>The client kinds approval rules name.</summary>
public static class ClientKinds
{
    public const string Agent = "agent";
    public const string Service = "service";
    public const string Person = "person";
}

/// <summary>
/// <c>Aronia:Approvals</c> checked at startup (after the system schema is migrated, before the schema plan): a policy
/// naming a client kind, site or content type that doesn't exist, or a step-up window that isn't positive, would quietly
/// approve nothing or everything, so the host doesn't start with it.
/// </summary>
public sealed class ApprovalOptionsCheck(IApprovalPolicy policy, Aronia.Schema.SchemaRegistry registry) : Webhooks.IAroniaStartupTask
{
    public Task RunAsync(CancellationToken cancellationToken)
    {
        var failures = Validate(policy.Options, registry.Schema);
        return failures.Count == 0
            ? Task.CompletedTask
            : throw new InvalidOperationException("Aronia:Approvals is invalid: " + string.Join(" ", failures));
    }

    /// <summary>What is wrong with the options for this content schema; empty when nothing is.</summary>
    public static IReadOnlyList<string> Validate(ApprovalOptions options, Aronia.Schema.ContentSchema schema)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(schema);
        var failures = new List<string>();
        if (options.StepUpWindow <= TimeSpan.Zero || options.StepUpWindow > TimeSpan.FromDays(1))
        {
            failures.Add($"StepUpWindow must be positive and at most a day (it is {options.StepUpWindow}).");
        }
        string[] kinds = [ClientKinds.Agent, ClientKinds.Service, ClientKinds.Person];
        foreach (var kind in (options.Clients ?? []).Where(k => !kinds.Contains(k)))
        {
            failures.Add($"Clients names '{kind}', which isn't a client kind ({string.Join(", ", kinds)}).");
        }
        foreach (var site in options.Sites.Where(s => schema.Sites.All(d => d.Id != s)))
        {
            failures.Add($"Sites names '{site}', which isn't a site here ({string.Join(", ", schema.Sites.Select(d => d.Id))}).");
        }
        foreach (var type in options.Types.Where(t => schema.FindType(t) is null))
        {
            failures.Add($"Types names '{type}', which isn't a content type here.");
        }
        return failures;
    }
}
