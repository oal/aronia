using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Aronia.Schema;

namespace Aronia.AspNetCore;

/// <summary>The declared kind of an environment, which decides what the policy allows.</summary>
public enum EnvironmentKind
{
    Development,
    Test,
    Staging,
    Production,
}

/// <summary>Configuration under the <c>Aronia</c> section, validated at startup.</summary>
public sealed class AroniaHostOptions
{
    public const string Section = "Aronia";
    internal const string DefaultRoles = "web,worker";

    /// <summary>
    /// <c>development</c>, <c>test</c>, <c>staging</c> or <c>production</c>. Defaults from the hosting environment
    /// (Development → development, anything unknown → production).
    /// </summary>
    public string? Environment { get; set; }

    /// <summary>
    /// The environment's name (<c>prod</c>, <c>staging-eu</c>); the kind when unset. A database is stamped with the name
    /// and kind of the first host that starts against it; a host configured as another environment starts in restored
    /// mode (docs/spec/11-dx-testing.md#environment-sync). Lower-case letters, digits and dashes.
    /// </summary>
    public string? EnvironmentName { get; set; }

    public AroniaAuthoringOptions Authoring { get; set; } = new();

    /// <summary>
    /// The roles this process runs: <c>web</c> (the HTTP surfaces) and <c>worker</c> (the background loops: scheduled
    /// publishing, runs, jobs, webhooks and the indexers). Comma-separated; the default is both, so a small deployment is
    /// one container. <c>site</c>, alone, is a site-only host (docs/spec/02-architecture.md#site-only-hosts-m19): the pages
    /// of the Razor site over a database another host manages, and nothing of the CMS.
    /// </summary>
    public string Roles { get; set; } = DefaultRoles;

    public AroniaWorkerOptions Worker { get; set; } = new();

    /// <summary>Roles and grants (<c>Aronia:Access</c>): who may do what (docs/spec/09-security.md#permissions).</summary>
    public Aronia.Operations.Access.AccessOptions Access { get; set; } = new();

    /// <summary>How plans apply (<c>Aronia:Plans</c>): the dry-run step limit and the chunk size of runs.</summary>
    public Aronia.Plans.PlanOptions Plans { get; set; } = new();

    /// <summary>
    /// Per served site (<c>Aronia:Sites:{site}</c>): where it is public in this environment, its origin and aliases, and
    /// whether it may be indexed (docs/adr/0029-site-host-names-in-configuration.md).
    /// </summary>
    public Dictionary<string, AroniaSiteOptions> Sites { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Whether this process runs the worker loops.</summary>
    public bool RunsWorker => RoleList.Contains("worker");

    /// <summary>Whether this process serves the site alone (the <c>site</c> role).</summary>
    public bool SiteOnly => RoleList is [Aronia.Operations.HostInfo.SiteRole];

    internal IReadOnlyList<string> RoleList => [.. Roles.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(r => r.ToLowerInvariant())];

    /// <summary>The resolved environment kind (set after binding).</summary>
    public EnvironmentKind EnvironmentKind { get; set; } = EnvironmentKind.Production;
}

public sealed class AroniaAuthoringOptions
{
    /// <summary>
    /// A bearer token that signs in as the local developer identity. Accepted only in a development environment
    /// and only from loopback. Real tokens (personal access tokens, OAuth) replace it in later versions.
    /// </summary>
    public string? DevelopmentToken { get; set; }
}

public sealed class AroniaWorkerOptions
{
    /// <summary>How often the scheduled-publishing loop looks for due changesets (default 5 seconds).</summary>
    public TimeSpan ScheduledPublishingInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How often the run loop looks for pending runs (default 2 seconds).</summary>
    public TimeSpan RunInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>How often the search indexer reads the event log for published changes (default 2 seconds).</summary>
    public TimeSpan SearchIndexInterval { get; set; } = TimeSpan.FromSeconds(2);
}

internal sealed class AroniaHostOptionsValidator(Microsoft.Extensions.Configuration.IConfiguration? configuration = null) : IValidateOptions<AroniaHostOptions>
{
    public ValidateOptionsResult Validate(string? name, AroniaHostOptions options)
    {
        var failures = new List<string>();
        if (options.Environment is { } env && !Enum.TryParse<EnvironmentKind>(env, ignoreCase: true, out _))
        {
            failures.Add($"Aronia:Environment is '{env}'; use development, test, staging or production.");
        }
        if (options.Authoring.DevelopmentToken is { } token)
        {
            if (options.EnvironmentKind != EnvironmentKind.Development)
            {
                failures.Add("Aronia:Authoring:DevelopmentToken is set, but the environment isn't development. Remove it; the local developer identity is refused in every other environment kind.");
            }
            if (token.Length < 16)
            {
                failures.Add("Aronia:Authoring:DevelopmentToken must be at least 16 characters.");
            }
        }
        if (options.EnvironmentName is { } environmentName && !System.Text.RegularExpressions.Regex.IsMatch(environmentName, @"^[a-z0-9][a-z0-9-]{0,62}\z"))
        {
            failures.Add($"Aronia:EnvironmentName is '{environmentName}'; use lower-case letters, digits and dashes (prod, staging-eu).");
        }
        foreach (var role in options.RoleList.Where(r => r is not ("web" or "worker" or Aronia.Operations.HostInfo.SiteRole)))
        {
            failures.Add($"Aronia:Roles has '{role}'; the roles are web and worker, or site alone.");
        }
        if (options.RoleList.Count > 1 && options.RoleList.Contains(Aronia.Operations.HostInfo.SiteRole))
        {
            failures.Add("Aronia:Roles has 'site' beside other roles; a site-only host runs nothing else. Use 'web,worker' for a host that serves the site and the CMS.");
        }
        if (options.Worker.ScheduledPublishingInterval <= TimeSpan.Zero || options.Worker.RunInterval <= TimeSpan.Zero || options.Worker.SearchIndexInterval <= TimeSpan.Zero)
        {
            failures.Add("Aronia:Worker:ScheduledPublishingInterval, Aronia:Worker:RunInterval and Aronia:Worker:SearchIndexInterval must be positive.");
        }
        failures.AddRange(options.Access.GrantProblems());
        if (options.Plans.DryRunStepLimit < 1 || options.Plans.ChunkSize < 1 || options.Plans.MaxUnfinishedRuns < 1)
        {
            failures.Add("Aronia:Plans:DryRunStepLimit, Aronia:Plans:ChunkSize and Aronia:Plans:MaxUnfinishedRuns must be at least 1.");
        }
        if (options.Plans.CheckStepLimit < 1)
        {
            failures.Add("Aronia:Plans:CheckStepLimit must be at least 1.");
        }
        if (configuration is not null)
        {
            foreach (var setting in Aronia.Operations.CoreOperations.Descriptors.Select(o => o.Metadata.MaxInputBytesSetting).OfType<string>().Distinct())
            {
                if (configuration[setting] is { Length: > 0 } value && InputSize(value) is null)
                {
                    failures.Add($"{setting} is '{value}'; give a number of bytes, at least {SmallestInput} and at most {int.MaxValue - 65536}.");
                }
            }
            failures.AddRange(GrantConfigurationProblems(configuration.GetSection(AroniaHostOptions.Section + ":Access:Grants")));
            failures.AddRange(SiteOrigins.ConfigurationProblems(configuration.GetSection(AroniaHostOptions.Section + ":Sites")));
            // One preview address for every site became one per site (docs/adr/0029-site-host-names-in-configuration.md).
            foreach (var removed in new[] { "Aronia:Admin:PreviewUrl", "Aronia:Mcp:PreviewUrl" })
            {
                if (configuration[removed] is { Length: > 0 })
                {
                    var sites = options.Sites.Keys.DefaultIfEmpty("{site}");
                    failures.Add($"{removed} was removed: each site has its own preview address. Set {string.Join(" and ", sites.Select(s => $"Aronia:Sites:{s}:PreviewUrl"))} " +
                        "(an origin, to which the standard route /__aronia/preview?path=/#token={token} is added, or a URL with {token}), or leave it out to preview at the site's origin.");
                }
            }
        }
        failures.AddRange(SiteOrigins.Problems(options.Sites));
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    /// <summary>The keys a grant's section takes with one value, and those with a list (<see cref="Aronia.Operations.Access.AccessGrant"/>).</summary>
    private static readonly string[] GrantKeys = ["User", "Roles", "Site", "Subtree", "Types", "Locales", "OwnOnly"], GrantLists = ["Roles", "Types", "Locales"];

    /// <summary>What a setting may bring an operation's input down to: less wouldn't take a small plan.</summary>
    private const int SmallestInput = 64 * 1024;

    /// <summary>The size an operation's input may have by a setting; null where it isn't set.</summary>
    internal static int? InputSize(Microsoft.Extensions.Configuration.IConfiguration configuration, string setting) =>
        configuration[setting] is { Length: > 0 } value ? InputSize(value) : null;

    private static int? InputSize(string value) =>
        int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var bytes) && bytes is >= SmallestInput and <= int.MaxValue - 65536 ? bytes : null;

    /// <summary>
    /// The problems of <c>Aronia:Access:Grants</c> that only the raw configuration shows: a key no grant takes, a list
    /// given as one value, one value given as a list, and an empty limit. Binding leaves each of them out, so a misspelt
    /// limit would give the role without it.
    /// </summary>
    private static IEnumerable<string> GrantConfigurationProblems(Microsoft.Extensions.Configuration.IConfiguration grants)
    {
        foreach (var grant in grants.GetChildren())
        {
            var settings = grant.GetChildren().ToList();
            if (settings.All(s => int.TryParse(s.Key, out _)))
            {
                // Grants:{user}:0 = role, the form before v1: GrantProblems names the form a grant has now.
                continue;
            }
            foreach (var setting in settings)
            {
                var path = $"{AroniaHostOptions.Section}:Access:Grants:{grant.Key}:{setting.Key}";
                if (!GrantKeys.Contains(setting.Key, StringComparer.OrdinalIgnoreCase))
                {
                    yield return $"{path} isn't a setting of a grant. A grant takes {string.Join(", ", GrantKeys)}.";
                }
                else if (GrantLists.Contains(setting.Key, StringComparer.OrdinalIgnoreCase))
                {
                    if (setting.Value is { Length: > 0 })
                    {
                        yield return $"{path} is a list: set {path}:0 (as an environment variable, {path.Replace(":", "__", StringComparison.Ordinal)}__0).";
                    }
                }
                else if (setting.GetChildren().Any())
                {
                    yield return $"{path} is one value, not a list or a section.";
                }
                else if (setting.Value is { } value && string.IsNullOrWhiteSpace(value) && !setting.Key.Equals("User", StringComparison.OrdinalIgnoreCase))
                {
                    yield return $"{path} is empty, which would give the role without that limit. Set it, or leave it out.";
                }
            }
        }
    }
}

/// <summary>
/// The host's bound settings without invoking their validators, for a validator of another options type that needs
/// them (the hosting options may be invalid in the same startup report). Built lazily from the same configure and
/// post-configure steps as <see cref="IOptions{AroniaHostOptions}"/>, so configuration or code added after
/// <c>AddAronia</c> is seen here too.
/// </summary>
internal sealed class AroniaHostSettings(IServiceProvider services)
{
    private readonly Lazy<AroniaHostOptions> _value = new(() => Build(services), LazyThreadSafetyMode.ExecutionAndPublication);

    public AroniaHostOptions Value => _value.Value;

    private static AroniaHostOptions Build(IServiceProvider services)
    {
        var options = new AroniaHostOptions();
        var configuration = services.GetService<IConfiguration>();
        foreach (var configure in services.GetServices<IConfigureOptions<AroniaHostOptions>>())
        {
            var previousEnvironment = options.Environment;
            var previousRoles = options.Roles;
            try
            {
                if (configure is IConfigureNamedOptions<AroniaHostOptions> named)
                {
                    named.Configure(Options.DefaultName, options);
                }
                else
                {
                    configure.Configure(options);
                }
            }
            catch (InvalidOperationException ex) when (ConfigurationBinding.IsConversion(ex))
            {
                // A non-resumable setup may have bound some values before the conversion failure: keep what earlier
                // setups set, and fill the environment and roles from configuration only if still at their defaults.
                // The full options validation reports the binding failure; the validators that read this view still
                // need the environment and roles to report their own failures in the same list.
                options.Environment = previousEnvironment;
                options.Roles = previousRoles;
                ApplyConfigurationFallback(configuration, options);
            }
        }
        foreach (var post in services.GetServices<IPostConfigureOptions<AroniaHostOptions>>())
        {
            post.PostConfigure(Options.DefaultName, options);
        }
        if (services.GetService<IHostEnvironment>() is { } environment)
        {
            // A later post-configure may have changed Environment after AddAronia's own post-configure resolved the kind.
            options.EnvironmentKind = AroniaHostingExtensions.ResolveKind(options.Environment, environment);
        }
        return options;
    }

    private static void ApplyConfigurationFallback(IConfiguration? configuration, AroniaHostOptions options)
    {
        if (configuration is null)
        {
            return;
        }
        if (options.Environment is null && configuration["Aronia:Environment"] is { Length: > 0 } environment)
        {
            options.Environment = environment;
        }
        if (options.Roles == AroniaHostOptions.DefaultRoles && configuration["Aronia:Roles"] is { Length: > 0 } roles)
        {
            options.Roles = roles;
        }
        foreach (var role in configuration.GetSection("Aronia:Access:Roles").GetChildren())
        {
            options.Access.Roles.TryAdd(role.Key, []);
        }
    }
}

/// <summary>
/// The parts of <c>Aronia:Sites</c> that need the served sites from the content model: an unknown site, the URL
/// strategy's keys, and a locale without an origin outside development and test. The rest is in
/// <see cref="AroniaHostOptionsValidator"/>.
/// </summary>
internal sealed class SiteOriginsOptionsValidator(SchemaRegistry registry) : IValidateOptions<AroniaHostOptions>
{
    public ValidateOptionsResult Validate(string? name, AroniaHostOptions options)
    {
        var failures = new List<string>();
        foreach (var (siteId, site) in options.Sites)
        {
            if (registry.FindServedSite(siteId) is not { } served)
            {
                failures.Add($"Aronia:Sites names '{siteId}', which this host doesn't serve. The served sites are: {string.Join(", ", registry.ServedSites.Select(s => s.Id))}.");
                continue;
            }
            failures.AddRange(SiteOrigins.StrategyProblems(served, site, options.EnvironmentKind));
        }
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
