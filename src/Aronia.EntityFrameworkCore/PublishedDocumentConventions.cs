using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;

namespace Aronia.EntityFrameworkCore;

/// <summary>
/// Adds a keyless <see cref="PublishedDocument{T}"/> entity type for every entry type of the model. They map to no
/// table or view (migrations never see them): <see cref="AroniaQueryableExtensions.Published{T}"/> gives each query its
/// SQL.
/// </summary>
internal sealed class PublishedDocumentConventions(IDbContextOptions options) : IConventionSetPlugin
{
    public ConventionSet ModifyConventions(ConventionSet conventionSet)
    {
        if (options.FindExtension<AroniaOptionsExtension>() is { } bridge)
        {
            conventionSet.ModelInitializedConventions.Add(new Convention(bridge));
        }
        return conventionSet;
    }

    private sealed class Convention(AroniaOptionsExtension bridge) : IModelInitializedConvention
    {
        public void ProcessModelInitialized(IConventionModelBuilder modelBuilder, IConventionContext<IConventionModelBuilder> context)
        {
            foreach (var type in bridge.Types.All.Where(t => typeof(IEntry).IsAssignableFrom(t.ClrType)))
            {
                // As if annotated: EF Core removes convention-added entity types that nothing references.
                var entity = modelBuilder.Entity(typeof(PublishedDocument<>).MakeGenericType(type.ClrType), fromDataAnnotation: true);
                entity?.HasNoKey(fromDataAnnotation: true);
                entity?.ToTable(null, fromDataAnnotation: true);
                entity?.ToView(null, fromDataAnnotation: true);
            }
        }
    }
}
