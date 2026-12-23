using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Aronia.AspNetCore;
using Aronia.Storage;

namespace Aronia.Assistant;

/// <summary>
/// The admin assistant's settings (<c>Aronia:Assistant</c>, docs/spec/08-agents.md#setting-it-up): the named models, the
/// site's instructions, the limits and the budget. Keys come from configuration only (user secrets, environment
/// variables, a vault provider) and are never logged, stored or sent to the browser.
/// </summary>
public sealed class AssistantOptions
{
    public const string Section = "Aronia:Assistant";

    /// <summary>The name of the model a conversation gets when none is named: the one called <c>default</c>, else the first.</summary>
    public const string DefaultModelName = "default";

    /// <summary>
    /// The models, by name (<c>default</c>, <c>thorough</c>): the person picks one when starting a conversation. The one
    /// named <c>default</c> is the default (configuration sorts keys, so "the first" would be the first by name).
    /// </summary>
    public Dictionary<string, AssistantModelOptions> Models { get; } = new(StringComparer.Ordinal);

    /// <summary>The site's instructions (a style guide, tone, terms, what never to touch), as text.</summary>
    public string? Instructions { get; set; }

    /// <summary>A Markdown file with the site's instructions, relative to the host's content root.</summary>
    public string? InstructionsFile { get; set; }

    /// <summary>Tool calls in one turn (default 25): past it the turn ends (<c>steps</c>) with what was done kept.</summary>
    public int MaxStepsPerTurn { get; set; } = 25;

    /// <summary>A tool result's size in tokens (about four characters each; default 8 000): a longer one is cut with a note.</summary>
    public int MaxToolResultTokens { get; set; } = 8000;

    /// <summary>A conversation's size in tokens (estimated; default 200 000): a longer one is refused with <c>conversationTooLong</c>.</summary>
    public int MaxConversationTokens { get; set; } = 200_000;

    /// <summary>The largest turn request the endpoint reads (default 4 MiB).</summary>
    public int MaxRequestBytes { get; set; } = 4 * 1024 * 1024;

    /// <summary>Weighted tokens per person and day (UTC); none when unset (docs/spec/08-agents.md#limits-and-cost).</summary>
    public long? DailyBudget { get; set; }

    /// <summary><c>5m</c> (the default) or <c>1h</c>: how long the <c>anthropic</c> protocol's cache entries live.</summary>
    public string CacheTtl { get; set; } = "5m";

    /// <summary>Send <c>[PersonalData]</c> values to the model too (off by default: entry reads withhold them).</summary>
    public bool SendPersonalData { get; set; }

    /// <summary>How long a model request may wait for the provider's answer to start (default five minutes).</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long a model's stream may send nothing (not even a keep-alive) before the turn ends as <c>failed</c> (default 90
    /// seconds; the built-in clients).
    /// </summary>
    public TimeSpan StreamIdleTimeout { get; set; } = TimeSpan.FromSeconds(90);

    /// <summary>
    /// How long one answer of a model may take in all, from when it starts (default an hour; the built-in clients): long, since
    /// a model on the host's own hardware can write a few tokens a second.
    /// </summary>
    public TimeSpan StreamTimeout { get; set; } = TimeSpan.FromHours(1);

    /// <summary>How long the browser's stream may be silent before a keep-alive comment goes out (as the preview stream's).</summary>
    internal TimeSpan KeepAlive { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>How long a running turn counts without being renewed: what a host that died leaves behind (docs/spec/08-agents.md#one-turn-at-a-time).</summary>
    internal TimeSpan TurnLease { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a new turn waits for a running one to end before it is refused: a stopped turn needs a moment.</summary>
    internal TimeSpan TurnWait { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>The default model's name: <c>default</c> when there is one, else the first by name.</summary>
    public string? DefaultModel =>
        Models.ContainsKey(DefaultModelName) ? DefaultModelName : Models.Keys.Order(StringComparer.Ordinal).FirstOrDefault();

    /// <summary>The model names as the admin lists them: the default first, then the others by name.</summary>
    public IReadOnlyList<string> ModelNames =>
        [.. Models.Keys.OrderBy(name => name == DefaultModel ? 0 : 1).ThenBy(name => name, StringComparer.Ordinal)];

    /// <summary>The weights that apply for a model: its own, else the defaults (a cache write counts 2 with a one-hour cache).</summary>
    public AssistantWeights WeightsFor(string model) =>
        Models.TryGetValue(model, out var options) && options.Weights is { } own ? own : new AssistantWeights { CacheWrite = CacheTtl == "1h" ? 2 : 1.25 };

    /// <summary>
    /// What's wrong with the settings, or nothing. <paramref name="custom"/> says whether the host registered its own
    /// <c>IChatClient</c> under a model's name, which then needs no protocol.
    /// </summary>
    internal IEnumerable<string> Problems(Func<string, bool> custom)
    {
        foreach (var (name, model) in Models)
        {
            var prefix = $"{Section}:Models:{name}";
            if (name.Length is 0 or > 40 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            {
                yield return $"{prefix}: a model's name is 1 to 40 letters, digits, dashes or underscores.";
            }
            if (!custom(name))
            {
                if (model.Protocol is not (AssistantProtocols.Anthropic or AssistantProtocols.OpenAI))
                {
                    yield return $"{prefix}:Protocol is anthropic or openai, not '{model.Protocol}' (or register an IChatClient under the name '{name}').";
                }
                if (string.IsNullOrWhiteSpace(model.Model))
                {
                    yield return $"{prefix}:Model is required: the provider's model id.";
                }
                if (model.Protocol == AssistantProtocols.Anthropic && string.IsNullOrWhiteSpace(model.ApiKey))
                {
                    yield return $"{prefix}:ApiKey is required for the anthropic protocol.";
                }
                if (model.Endpoint is { Length: > 0 } endpoint && !(Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http"))
                {
                    yield return $"{prefix}:Endpoint isn't an absolute http(s) URL.";
                }
            }
            if (model.MaxOutputTokens is < 256 or > 128_000)
            {
                yield return $"{prefix}:MaxOutputTokens is 256 to 128 000.";
            }
            if (model.Weights is { } weights && (weights.Input < 0 || weights.CacheWrite < 0 || weights.CacheRead < 0 || weights.Output < 0))
            {
                yield return $"{prefix}:Weights can't be negative.";
            }
        }
        if (MaxStepsPerTurn < 1 || MaxToolResultTokens < 100 || MaxConversationTokens < 1000 || MaxRequestBytes < 64 * 1024)
        {
            yield return $"{Section} has an invalid MaxStepsPerTurn (at least 1), MaxToolResultTokens (at least 100), MaxConversationTokens (at least 1000) or MaxRequestBytes (at least 64 KiB).";
        }
        if (StreamIdleTimeout < TimeSpan.FromSeconds(1) || RequestTimeout < TimeSpan.FromSeconds(1))
        {
            yield return $"{Section}:StreamIdleTimeout and RequestTimeout are at least a second.";
        }
        if (StreamTimeout < TimeSpan.FromSeconds(1) || StreamTimeout > TimeSpan.FromDays(1))
        {
            yield return $"{Section}:StreamTimeout is a second to a day.";
        }
        if (DailyBudget is < 0)
        {
            yield return $"{Section}:DailyBudget can't be negative.";
        }
        if (CacheTtl is not ("5m" or "1h"))
        {
            yield return $"{Section}:CacheTtl is 5m or 1h, not '{CacheTtl}'.";
        }
        if (Instructions is { Length: > 0 } && InstructionsFile is { Length: > 0 })
        {
            yield return $"{Section}: set Instructions or InstructionsFile, not both.";
        }
    }
}

/// <summary>Checks <c>Aronia:Assistant</c> at startup (docs/spec/02-architecture.md, 08's assistant).</summary>
internal sealed class AssistantOptionsValidator(IServiceProvider services, AroniaHostSettings host) : IValidateOptions<AssistantOptions>
{
    public ValidateOptionsResult Validate(string? name, AssistantOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        // A site-only host serves pages and runs no CMS surface: the CMS host's assistant settings aren't for it.
        if (host.Value.SiteOnly)
        {
            return ValidateOptionsResult.Success;
        }
        var failures = options.Problems(model => services.GetKeyedService<IChatClient>(model) is not null).ToList();
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

/// <summary>The protocols built in.</summary>
public static class AssistantProtocols
{
    /// <summary>Anthropic's Messages API.</summary>
    public const string Anthropic = "anthropic";

    /// <summary>Chat Completions (OpenAI, Azure OpenAI's v1 API, OpenRouter, Ollama, vLLM).</summary>
    public const string OpenAI = "openai";
}

/// <summary>One named model (<c>Aronia:Assistant:Models:{name}</c>).</summary>
public sealed class AssistantModelOptions
{
    /// <summary><c>anthropic</c> or <c>openai</c>; ignored when the host registers its own <c>IChatClient</c> under the model's name.</summary>
    public string? Protocol { get; set; }

    /// <summary>The protocol's base URL (<c>https://api.anthropic.com/v1</c> and <c>https://api.openai.com/v1</c> when unset).</summary>
    public string? Endpoint { get; set; }

    /// <summary>The provider's model id (<c>claude-sonnet-5-5</c>).</summary>
    public string? Model { get; set; }

    /// <summary>The provider's key: sent in a request header only, never logged.</summary>
    public string? ApiKey { get; set; }

    /// <summary>The model's effort (<c>low</c>, <c>medium</c>, <c>high</c>, …), passed on as the protocol names it.</summary>
    public string? Effort { get; set; }

    /// <summary>Output tokens per model call (default 8 000).</summary>
    public int MaxOutputTokens { get; set; } = 8000;

    /// <summary>The model's own budget weights; the defaults otherwise.</summary>
    public AssistantWeights? Weights { get; set; }

    /// <summary>Let the endpoint be on a private network or loopback (a model server on the host's own network); always so in development.</summary>
    public bool AllowPrivateNetwork { get; set; }
}

/// <summary>What a token counts against the daily budget, by kind.</summary>
public sealed class AssistantWeights
{
    public double Input { get; set; } = 1;

    public double CacheWrite { get; set; } = 1.25;

    public double CacheRead { get; set; } = 0.1;

    public double Output { get; set; } = 5;

    /// <summary>The weighted total of a usage.</summary>
    public long Weigh(AssistantTokens tokens) =>
        (long)Math.Ceiling(tokens.Input * Input + tokens.CacheWrite * CacheWrite + tokens.CacheRead * CacheRead + tokens.Output * Output);
}
