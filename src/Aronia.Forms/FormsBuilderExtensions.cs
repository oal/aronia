using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Aronia.Hosting;

namespace Aronia.Forms;

/// <summary>Adds forms to a host.</summary>
public static class FormsBuilderExtensions
{
    /// <summary>
    /// Adds the forms package: the publish checks of a form, and the input checker a site's own input can extend.
    /// A site's model names the package with <c>[ContentModel(Include = typeof(IFormInput))]</c>.
    /// </summary>
    public static AroniaBuilder AddForms(this AroniaBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.AddValidator<FormEntry, FormEntryValidator>();
        builder.Services.TryAddScoped<FormInputChecker>();
        return builder;
    }

    /// <summary>
    /// Adds a check for a site's own form input, run by <see cref="FormInputChecker"/> after the input's own check.
    /// </summary>
    public static AroniaBuilder AddFormInputCheck<[System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors)] TCheck>(
        this AroniaBuilder builder) where TCheck : class, IFormInputCheck
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IFormInputCheck, TCheck>());
        return builder;
    }
}
