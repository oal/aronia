using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Options;

namespace Aronia.AspNetCore;

/// <summary>
/// Turns a configuration-binding failure (an unparsable value such as a <c>TimeSpan</c> or an integer) into an
/// <see cref="OptionsValidationException"/>, so the startup validator collects it with every other options failure
/// and keeps checking the rest of the settings.
/// </summary>
internal sealed class SafeOptionsFactory<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOptions>(
    IEnumerable<IConfigureOptions<TOptions>> setups,
    IEnumerable<IPostConfigureOptions<TOptions>> postConfigures,
    IEnumerable<IValidateOptions<TOptions>> validations) : IOptionsFactory<TOptions>
    where TOptions : class
{
    private readonly OptionsFactory<TOptions> _inner = new(setups, postConfigures, validations);

    public TOptions Create(string name)
    {
        try
        {
            return _inner.Create(name);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("Failed to convert configuration value", StringComparison.Ordinal))
        {
            throw new OptionsValidationException(name, typeof(TOptions), [ex.Message]);
        }
    }
}
