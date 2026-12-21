using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Options;

namespace Aronia.AspNetCore;

/// <summary>
/// Turns a configuration-binding failure (an unparsable value such as a <c>TimeSpan</c> or an integer) into an
/// <see cref="OptionsValidationException"/>, so the startup validator collects it with every other options failure.
/// After a binding failure the remaining configure steps and the options' validators still run, so other mistakes in
/// the same options type are reported too.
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
    private readonly OptionsFactory<TOptions> _inner = new(setups, postConfigures, validations);

    public TOptions Create(string name)
    {
        try
        {
            return _inner.Create(name);
        }
        catch (InvalidOperationException ex) when (IsConversion(ex))
        {
            var failures = new List<string> { ex.Message };
            var options = Activator.CreateInstance<TOptions>()!;
            foreach (var setup in _setups)
            {
                try
                {
                    if (setup is IConfigureNamedOptions<TOptions> named)
                    {
                        named.Configure(name, options);
                    }
                    else if (name == Options.DefaultName)
                    {
                        setup.Configure(options);
                    }
                }
                catch (InvalidOperationException inner) when (IsConversion(inner))
                {
                    // Already in the list (the same binding setup that failed above); keep going.
                }
            }
            foreach (var post in _postConfigures)
            {
                post.PostConfigure(name, options);
            }
            foreach (var validate in _validations)
            {
                if (validate.Validate(name, options) is { Failed: true, Failures: { } more })
                {
                    failures.AddRange(more);
                }
            }
            throw new OptionsValidationException(name, typeof(TOptions), failures);
        }
    }

    private static bool IsConversion(InvalidOperationException ex) =>
        ex.Message.Contains("Failed to convert configuration value", StringComparison.Ordinal);
}
