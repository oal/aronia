using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Aronia.AspNetCore;
using Aronia.Forms;
using Aronia.Hosting;
using Aronia.Razor;
using Aronia.Webhooks;

namespace Aronia.Forms.Razor;

/// <summary>Adds forms to Razor sites.</summary>
public static class FormsRazorBuilderExtensions
{
    /// <summary>
    /// Adds the Razor views for a form and its inputs, the address a form posts to (<c>/__aronia/form</c>), and the
    /// script that sends without loading the page again. A host that serves the site alone sends each submission to
    /// the CMS with <see cref="RazorFormsOptions.Url"/> and <see cref="RazorFormsOptions.Token"/>
    /// (<c>Aronia:Forms:Forward</c>); a host with the CMS sends in process. Also adds the forms package if it wasn't
    /// added yet.
    /// </summary>
    public static AroniaBuilder AddRazorForms(this AroniaBuilder builder, Action<RazorFormsOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var services = builder.Services;
        services.TryAddSingleton<AroniaHostSettings>();
        builder.AddForms();
        builder.AddComponentViews(typeof(FormView).Assembly);
        services.AddOptions<RazorFormsOptions>()
            .BindResumable(RazorFormsOptions.Section, static (configuration, options) => configuration.Bind(options))
            .ValidateOnStart();
        if (configure is not null)
        {
            services.Configure(configure);
        }
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<RazorFormsOptions>, RazorFormsOptionsValidator>());
        services.TryAddSingleton(sp => sp.GetRequiredService<IOptions<RazorFormsOptions>>().Value);
        services.TryAddSingleton<FormViewsRegistered>();
        services.TryAddScoped<FormPostState>();
        services.TryAddScoped<FormRenderSession>();
        services.TryAddSingleton<FormForwarder>();
        services.TryAddSingleton<FormSiteLimiter>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPageCacheBypass, FormSentBypass>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISiteRoute, FormRoutes>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IUnencryptedConnections, FormForwardConnections>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAroniaStartupTask, RazorFormsStartup>());
        return builder;
    }
}
