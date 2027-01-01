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
    /// <c>cms.AddForms(forms =&gt; forms.AddMessages("sv", new FormMessages { ... }))</c>. Calling it more than once
    /// keeps the messages from every call. Settings also bind from <c>Aronia:Forms</c>.
    /// It also registers the admin extension that adds the Forms section at <c>/admin/forms</c>, which needs
    /// <c>AddAdmin()</c>; without it the registration does nothing.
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
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<FormsOptions>, FormsEmailOptionsValidator>());
        services.TryAddSingleton(sp => sp.GetRequiredService<IOptions<FormsOptions>>().Value);
        services.TryAddSingleton(sp => new FormMessagesRegistry(sp.GetRequiredService<FormsOptions>()));
        var first = !services.Any(d => d.ServiceType == typeof(FormAccess));
        services.TryAddSingleton<FormAccess>();
        builder.AddValidator<FormEntry, FormEntryValidator>();
        services.TryAddScoped(sp => new FormInputChecker(sp.GetRequiredService<FormMessagesRegistry>()));
        services.TryAddScoped<FormSubmissions>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAroniaStartupTask, FormMessagesStartup>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAroniaStartupTask, FormsStartup>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAroniaStartupTask, FormEmailStartup>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAroniaStartupTask, RazorFormsWarning>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IUserRecords, FormsUserRecords>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAroniaEndpoints, FormSubmissionEndpoints>());
        if (!services.Any(d => d.ServiceType == typeof(FormsPruneJob)))
        {
            builder.AddJob<FormsPruneJob>();
        }
        if (!services.Any(d => d.ServiceType == typeof(FormSubmissionEmailJob)))
        {
            builder.AddJob<FormSubmissionEmailJob, FormSubmissionEmailInput>();
        }
        if (first)
        {
            builder.AddEventTypes(FormsEvents.Registered);
            builder.AddOperations(FormsOperations.Descriptors, FormsOperations.AddHandlers, FormsJsonContext.Default);
            builder.AddAdminExtension("forms", extension => extension
                .Files(typeof(FormsBuilderExtensions).Assembly, "Aronia.Forms.bundle")
                .Section(section => section
                    .Title("en", "Forms")
                    .Title("nb", "Skjema")
                    .Title("da", "Formularer")
                    .Title("sv", "Formulär")
                    .Title("de", "Formulare")
                    .Title("fr", "Formulaires")
                    .Icon("inbox")
                    .ShownFor("forms.list")));
        }
        return builder;
    }
}
