using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Aronia.AspNetCore;
using Aronia.Hosting;
using Aronia.Operations.Users;
using Aronia.Webhooks;

namespace Aronia.Forms;

/// <summary>Adds forms to a host.</summary>
public static class FormsBuilderExtensions
{
    /// <summary>
    /// Adds the forms package: the publish checks of a form, the input checker, the submissions store and cleanup job,
    /// the endpoint a site sends submissions to, and the spam check extension point. A site's model names the package
    /// with <c>[ContentModel(Include = typeof(IFormInput))]</c>. Pass <paramref name="configure"/> to add messages for
    /// languages beyond English and Norwegian or change retention, for example
    /// <c>cms.AddForms(forms =&gt; forms.AddMessages("sv", new FormMessages { ... }))</c>. Settings also bind from
    /// <c>Aronia:Forms</c>.
    /// </summary>
    public static AroniaBuilder AddForms(this AroniaBuilder builder, Action<FormsOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var services = builder.Services;
        services.AddOptions<FormsOptions>()
            .BindResumable(FormsOptions.Section, static (configuration, options) => configuration.Bind(options))
            .ValidateOnStart();
        if (configure is not null)
        {
            services.Configure(configure);
        }
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<FormsOptions>, FormsOptionsValidator>());
        services.TryAddSingleton(sp => sp.GetRequiredService<IOptions<FormsOptions>>().Value);
        services.TryAddSingleton(sp => new FormMessagesRegistry(sp.GetRequiredService<FormsOptions>()));
        services.TryAddSingleton<FormAccess>();
        builder.AddValidator<FormEntry, FormEntryValidator>();
        services.TryAddScoped<FormInputChecker>();
        services.TryAddScoped<FormSubmissions>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAroniaStartupTask, FormMessagesStartup>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAroniaStartupTask, FormsStartup>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IUserRecords, FormsUserRecords>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAroniaEndpoints, FormSubmissionEndpoints>());
        builder.AddJob<FormsPruneJob>();
        builder.AddEventTypes(FormsEvents.Registered);
        return builder.AddOperations(FormsOperations.Descriptors, FormsOperations.AddHandlers, FormsJsonContext.Default);
    }
}
