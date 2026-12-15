using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Hosting;
using Aronia.Operations;

namespace Aronia.Assistant;

/// <summary>
/// Whether the assistant is on and its models' clients: the host's own <c>IChatClient</c> registered under a model's name
/// (keyed), else a built-in client for the model's protocol. Off without a model, on a site-only host, and while the
/// database is restored from another environment (as every outbound call is).
/// </summary>
public sealed class AssistantState : IAdminAssistantInfo, IDisposable
{
    internal static readonly AssistantOff SiteOnly = new("siteOnly",
        "this is a site-only host (Aronia:Roles=site); the assistant is a CMS surface.", "Use the assistant on the CMS's host.");

    internal static readonly AssistantOff NoModel = new("noModel",
        "no model is configured (Aronia:Assistant:Models).", "Configure a model under Aronia:Assistant:Models.");

    internal static readonly AssistantOff Restored = new("restored",
        "the database was restored from another environment, so outbound calls are off until it is adopted.",
        "If this host is where the database now belongs, adopt it (aronia env adopt).");

    private readonly IServiceProvider _services;
    private readonly HostInfo? _host;
    private readonly EnvironmentState? _environment;
    private readonly ConcurrentDictionary<string, IChatClient> _clients = new(StringComparer.Ordinal);
    private readonly List<IChatClient> _owned = [];

    public AssistantState(AssistantOptions options, IServiceProvider services)
    {
        Options = options;
        _services = services;
        _host = services.GetService<HostInfo>();
        _environment = services.GetService<EnvironmentState>();
    }

    public AssistantOptions Options { get; }

    internal void Validate()
    {
        var problems = Options.Problems(name => _services.GetKeyedService<IChatClient>(name) is not null).ToList();
        if (problems.Count > 0)
        {
            throw new InvalidOperationException("The admin assistant's settings aren't valid: " + string.Join(" ", problems));
        }
    }

    /// <summary>Why the assistant is off now, or null when it is on.</summary>
    public async ValueTask<AssistantOff?> OffBecauseAsync(CancellationToken cancellationToken)
    {
        if (OffBecause() is { } why)
        {
            return why;
        }
        // Restored mode is decided when the host starts (an adoption on another replica turns it off again, which this
        // reads), so a turn that started with the assistant on can't meet it later.
        return _environment is not null && !await _environment.AllowsOutboundAsync(cancellationToken).ConfigureAwait(false) ? Restored : null;
    }

    /// <summary>Why the assistant is off, as far as is known without reading the database (the restored check is <see cref="OffBecauseAsync"/>'s).</summary>
    public AssistantOff? OffBecause() =>
        _host?.SiteOnly == true ? SiteOnly
        : Options.Models.Count == 0 ? NoModel
        : _environment is { OutboundAllowed: false } ? Restored
        : null;

    public AdminAssistantConfig? ForAdmin() => OffBecause() is null ? new AdminAssistantConfig(Options.ModelNames, Options.DailyBudget is not null) : null;

    /// <summary>The client for a configured model.</summary>
    public IChatClient Client(string name) => _clients.GetOrAdd(name, key =>
    {
        if (_services.GetKeyedService<IChatClient>(key) is { } own)
        {
            return own;
        }
        var client = HttpChatClient.Create(Options.Models[key], Options, _host?.Environment == "development");
        lock (_owned)
        {
            _owned.Add(client);
        }
        return client;
    });

    /// <summary>The provider's model id a request names (the host's own client may ignore it).</summary>
    public string? ModelId(string name) => Options.Models.TryGetValue(name, out var model) ? model.Model : null;

    public void Dispose()
    {
        lock (_owned)
        {
            foreach (var client in _owned)
            {
                client.Dispose();
            }
            _owned.Clear();
        }
    }
}

/// <summary>Why the assistant is off: <paramref name="Cause"/> (<c>noModel</c>, <c>restored</c>, <c>siteOnly</c>), in words, and what to do.</summary>
public sealed record AssistantOff(string Cause, string Why, string Fix);

/// <summary>
/// The confirmations waiting for the person's Apply or Don't, and what came of them (docs/spec/08-agents.md#a-turn): kept
/// in this process, never sent to the model or the browser. Each is found by where it was asked (the session, the
/// conversation's changeset, what the conversation said before the answer that made the call) and its tool call, so two
/// conversations whose provider numbers its calls alike never meet. The dry run's token lives ten minutes; what an answer
/// did is kept an hour longer, so an answer sent again (its response was lost) is told what happened and nothing is
/// applied twice. Deploy the host as one replica (as for remote MCP): another replica doesn't have them.
/// </summary>
public sealed class PendingConfirmations(TimeProvider clock)
{
    /// <summary>How long past its token's life a confirmation is remembered.</summary>
    internal static readonly TimeSpan Remembered = TimeSpan.FromHours(1);

    /// <summary>Where a confirmation was asked.</summary>
    internal readonly record struct Place(Guid Session, Guid? Changeset, string Conversation)
    {
        /// <summary>The place of a conversation's open calls: everything before the assistant message that made them.</summary>
        public static Place Of(Guid session, Guid? changeset, JsonArray messages)
        {
            var made = messages.Count - 1;
            while (made > 0 && Assistant.Conversation.Text(messages[made]?["role"]) != Assistant.Conversation.Assistant)
            {
                made--;
            }
            return new Place(session, changeset, Assistant.Conversation.Fingerprint(messages.Take(made)));
        }
    }

    /// <summary>What an answer's calls came to, by tool call, with the changeset the conversation had after them.</summary>
    internal sealed class Done
    {
        public ConcurrentDictionary<string, ToolOutcome> Outcomes { get; } = new(StringComparer.Ordinal);

        public (Guid Id, string Title)? Made { get; set; }
    }

    /// <summary>
    /// A dry run's token, with the call it answers and the calls the same answer made after it (<paramref name="Call"/>,
    /// <paramref name="Rest"/>): after the person's answer the loop runs only those, so a history that changed them is refused.
    /// </summary>
    internal sealed record Entry(string Operation, JsonObject Input, string Token, DateTimeOffset Expires, JsonObject Call, IReadOnlyList<JsonObject> Rest, Done Done)
    {
        /// <summary>Whether the conversation's open calls are the ones the host left waiting.</summary>
        public bool Matches(IReadOnlyList<JsonObject> open) =>
            open.Count == Rest.Count + 1 && Conversation.Same(open[0], Call) && Rest.Select((c, i) => Conversation.Same(open[i + 1], c)).All(same => same);
    }

    private readonly ConcurrentDictionary<(Place Place, string ToolCall), Entry> _entries = new();

    internal void Keep(Place place, string toolCall, Entry entry)
    {
        var now = clock.GetUtcNow();
        foreach (var (key, kept) in _entries)
        {
            if (Forgotten(kept, now))
            {
                _entries.TryRemove(key, out _);
            }
        }
        _entries[(place, toolCall)] = entry;
    }

    /// <summary>The confirmation asked there for a call, answered or not, its token live or not; null when the host doesn't know it.</summary>
    internal Entry? Find(Place place, string toolCall) =>
        _entries.TryGetValue((place, toolCall), out var entry) && !Forgotten(entry, clock.GetUtcNow()) ? entry : null;

    /// <summary>Whether a confirmation's token can still be used.</summary>
    internal bool Live(Entry entry) => entry.Expires > clock.GetUtcNow();

    private static bool Forgotten(Entry entry, DateTimeOffset now) => now - Remembered >= entry.Expires;
}
