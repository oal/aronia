using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Options;

namespace Aronia.AspNetCore;

/// <summary>
/// Creates options and collects their failures: an unparsable configuration value (turned into an
/// <see cref="OptionsValidationException"/> by <see cref="ResumableConfigurationOptions{TOptions}"/>) is reported with
/// every other configuration-binding and options-validation failure, and the options' validators still run on the
/// remaining, fully-bound values.
/// </summary>
internal sealed class SafeOptionsFactory<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOptions>(
    IEnumerable<IConfigureOptions<TOptions>> setups,
    IEnumerable<IPostConfigureOptions<TOptions>> postConfigures,
    IEnumerable<IValidateOptions<TOptions>> validations) : IOptionsFactory<TOptions>
    where TOptions : class
{
    private readonly IConfigureOptions<TOptions>[] _setups = [.. setups];
    private readonly IPostConfigureOptions<TOptions>[] _postConfigures = [.. postConfigures];
    private readonly IValidateOptions<TOptions>[] _validations = [.. validations];

    public TOptions Create(string name)
    {
        var options = Activator.CreateInstance<TOptions>()!;
        var failures = new List<string>();
        foreach (var setup in _setups)
        {
            try
            {
                if (setup is IConfiguresOptionsWithFailures<TOptions> withFailures)
                {
                    withFailures.Configure(name, options, failures);
                }
                else if (setup is IConfigureNamedOptions<TOptions> named)
                {
                    named.Configure(name, options);
                }
                else if (name == Options.DefaultName)
                {
                    setup.Configure(options);
                }
            }
            catch (InvalidOperationException ex) when (ConfigurationBinding.IsConversion(ex))
            {
                failures.Add(ex.Message);
            }
        }
        foreach (var post in _postConfigures)
        {
            post.PostConfigure(name, options);
        }
        var validationFailed = false;
        foreach (var validate in _validations)
        {
            var result = validate.Validate(name, options);
            if (result is { Failed: true })
            {
                validationFailed = true;
                if (result.Failures is { } more)
                {
                    failures.AddRange(more);
                }
            }
        }
        if (validationFailed || failures.Count > 0)
        {
            throw new OptionsValidationException(name, typeof(TOptions), failures);
        }
        return options;
    }
}
