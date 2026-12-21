using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Aronia.AspNetCore;

/// <summary>Options configured from a section whose binding failures are collected for the startup report.</summary>
internal interface IConfiguresOptionsWithFailures<TOptions>
    where TOptions : class
{
    void Configure(string? name, TOptions options, List<string> failures);
}

/// <summary>
/// Binds a configuration section to an options instance so an unparsable value doesn't stop the remaining properties
/// and sections of the same options type from binding. Every failing leaf is reported, and validators see all the
/// other values bound.
/// </summary>
internal sealed class ResumableConfigurationOptions<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOptions>(
    string? name,
    IConfigurationSection section,
    Action<IConfiguration, TOptions> bind) : IConfigureNamedOptions<TOptions>, IConfiguresOptionsWithFailures<TOptions>
    where TOptions : class
{
    public void Configure(TOptions options) => Configure(Options.DefaultName, options);

    public void Configure(string? name, TOptions options) => Configure(name, options, []);

    public void Configure(string? requestedName, TOptions options, List<string> failures)
    {
        if (requestedName != name)
        {
            return;
        }
        ResumableConfigurationBinder.Bind(section, options, failures, bind, static () => Activator.CreateInstance<TOptions>()!);
    }
}

/// <summary>Extension point for Aronia's options that come from configuration (<c>Aronia:*</c>).</summary>
internal static class ResumableConfigurationExtensions
{
    /// <summary>
    /// Like <c>OptionsBuilder&lt;TOptions&gt;.Bind</c>, but a conversion failure on one configuration key is collected
    /// instead of aborting the rest of the section, and the options setup participates in the startup report.
    /// <paramref name="bind"/> is the binding call at the registration site, so the source-generated binder is used.
    /// </summary>
    public static OptionsBuilder<TOptions> BindResumable<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOptions>(
        this OptionsBuilder<TOptions> optionsBuilder,
        string sectionName,
        Action<IConfiguration, TOptions> bind) where TOptions : class
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);
        ArgumentNullException.ThrowIfNull(sectionName);
        ArgumentNullException.ThrowIfNull(bind);
        optionsBuilder.Services.AddSingleton<IConfigureOptions<TOptions>>(sp =>
        {
            var configuration = sp.GetRequiredService<IConfiguration>();
            return new ResumableConfigurationOptions<TOptions>(optionsBuilder.Name, configuration.GetSection(sectionName), bind);
        });
        optionsBuilder.Services.AddSingleton<IOptionsChangeTokenSource<TOptions>>(sp =>
        {
            var configuration = sp.GetRequiredService<IConfiguration>();
            return new ConfigurationChangeTokenSource<TOptions>(optionsBuilder.Name, configuration.GetSection(sectionName));
        });
        return optionsBuilder;
    }
}

internal static class ResumableConfigurationBinder
{
    public static void Bind<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOptions>(
        IConfigurationSection section,
        TOptions options,
        List<string> failures,
        Action<IConfiguration, TOptions> bind,
        Func<TOptions> create) where TOptions : class
    {
        if (TryBind(section, bind, create, out _))
        {
            bind(section, options);
            return;
        }
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var child in section.GetChildren())
        {
            Discover(section, child.Key, bind, create, failures, excluded);
        }
        var filtered = new FilteredConfigurationSection(section, "", path => path.Length == 0 || !excluded.Contains(path));
        try
        {
            bind(filtered, options);
        }
        catch (InvalidOperationException ex) when (ConfigurationBinding.IsConversion(ex))
        {
            failures.Add(ex.Message);
        }
    }

    private static void Discover<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOptions>(
        IConfigurationSection root,
        string nodePath,
        Action<IConfiguration, TOptions> bind,
        Func<TOptions> create,
        List<string> failures,
        HashSet<string> excluded) where TOptions : class
    {
        var probe = new FilteredConfigurationSection(root, "", path => IncludesBranch(path, nodePath));
        if (TryBind(probe, bind, create, out var failure))
        {
            return;
        }
        var children = SectionAt(root, nodePath).GetChildren().ToList();
        if (children.Count == 0)
        {
            failures.Add(failure!);
            excluded.Add(nodePath);
            return;
        }
        var before = failures.Count;
        foreach (var child in children)
        {
            Discover(root, nodePath + ":" + child.Key, bind, create, failures, excluded);
        }
        if (failures.Count == before)
        {
            // The node itself failed conversion, not one of its children.
            failures.Add(failure!);
            excluded.Add(nodePath);
        }
    }

    private static bool TryBind<TOptions>(
        IConfiguration configuration,
        Action<IConfiguration, TOptions> bind,
        Func<TOptions> create,
        out string? failure) where TOptions : class
    {
        try
        {
            bind(configuration, create());
            failure = null;
            return true;
        }
        catch (InvalidOperationException ex) when (ConfigurationBinding.IsConversion(ex))
        {
            failure = ex.Message;
            return false;
        }
    }

    private static bool IncludesBranch(string path, string branch)
    {
        if (path.Length == 0 || path.Equals(branch, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return path.StartsWith(branch + ":", StringComparison.OrdinalIgnoreCase)
            || branch.StartsWith(path + ":", StringComparison.OrdinalIgnoreCase);
    }

    private static IConfigurationSection SectionAt(IConfigurationSection root, string relativePath)
    {
        var section = root;
        foreach (var key in relativePath.Split(':'))
        {
            section = section.GetSection(key);
        }
        return section;
    }

    private sealed class FilteredConfigurationSection(IConfigurationSection inner, string relativePath, Func<string, bool> include) : IConfigurationSection
    {
        public string? this[string key]
        {
            get => GetSection(key).Value;
            set => throw new NotSupportedException();
        }

        public string Key => inner.Key;

        public string Path => inner.Path;

        public string? Value
        {
            get => include(relativePath) ? inner.Value : null;
            set => throw new NotSupportedException();
        }

        public IConfigurationSection GetSection(string key)
        {
            var child = inner.GetSection(key);
            var childPath = relativePath.Length == 0 ? child.Key : relativePath + ":" + child.Key;
            return new FilteredConfigurationSection(child, childPath, include);
        }

        public IEnumerable<IConfigurationSection> GetChildren()
        {
            if (!include(relativePath))
            {
                yield break;
            }
            foreach (var child in inner.GetChildren())
            {
                var childPath = relativePath.Length == 0 ? child.Key : relativePath + ":" + child.Key;
                if (include(childPath))
                {
                    yield return new FilteredConfigurationSection(child, childPath, include);
                }
            }
        }

        public IChangeToken GetReloadToken() => inner.GetReloadToken();
    }
}

internal static class ConfigurationBinding
{
    /// <summary>
    /// Whether a configuration-binding exception is a value conversion failure. The generated binder and the runtime
    /// binder both wrap the underlying parse/overflow failure; the message is the fallback for binders that don't.
    /// </summary>
    public static bool IsConversion(InvalidOperationException ex) =>
        ex.InnerException is FormatException or OverflowException or ArgumentException
        || ex.Message.Contains("Failed to convert configuration value", StringComparison.Ordinal);
}
