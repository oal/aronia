using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Aronia.Hosting;
using Aronia.Webhooks;

namespace Aronia.Forms;

/// <summary>Adds forms to a host.</summary>
public static class FormsBuilderExtensions
{
    /// <summary>
    /// Adds the forms package: the publish checks of a form and the input checker. A site's model names the package
    /// with <c>[ContentModel(Include = typeof(IFormInput))]</c>. Pass <paramref name="configure"/> to add messages for
    /// languages beyond English and Norwegian, for example <c>cms.AddForms(forms =&gt; forms.AddMessages("sv", new FormMessages { ... }))</c>.
    /// </summary>
    public static AroniaBuilder AddForms(this AroniaBuilder builder, Action<FormsOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var options = new FormsOptions();
        configure?.Invoke(options);
        builder.AddValidator<FormEntry, FormEntryValidator>();
        builder.Services.TryAddSingleton(options);
        builder.Services.TryAddSingleton<FormMessagesRegistry>();
        builder.Services.TryAddScoped<FormInputChecker>();
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IAroniaStartupTask, FormMessagesStartup>());
        return builder;
    }
}
