using System.Diagnostics.CodeAnalysis;
using Aronia.Postgres;
using Aronia.Schema;
using Aronia.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.EntityFrameworkCore;

public static class AroniaDbContextOptionsExtensions
{
    private const string NoNativeAot = "The EF Core bridge builds types and queries at runtime and doesn't run trimmed or as native AOT. Publish this host without PublishAot.";

    /// <summary>
    /// Puts the host's Aronia content beside this DbContext's own tables (it must use Npgsql on the same database):
    /// <see cref="Ref{T}"/> properties of your entities map to <c>uuid</c> columns, and
    /// <see cref="AroniaQueryableExtensions.Published{T}"/> reads published documents in the same statements. Aronia's
    /// tables are never written, migrated or tracked through EF Core.
    /// </summary>
    /// <param name="builder">The options, after <c>UseNpgsql</c>.</param>
    /// <param name="services">The host's services (with <c>AddAronia().UsePostgres(…)</c>): the content model and Aronia's schema come from there.</param>
    /// <example><code>builder.Services.AddDbContext&lt;ShopDb&gt;((sp, o) =&gt; o.UseNpgsql(connectionString).UseAronia(sp));</code></example>
    [RequiresUnreferencedCode(NoNativeAot)]
    [RequiresDynamicCode(NoNativeAot)]
    public static DbContextOptionsBuilder UseAronia(this DbContextOptionsBuilder builder, IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(services);
        var registry = services.GetRequiredService<SchemaRegistry>();
        var storage = services.GetService<PostgresStorageOptions>();
        if (storage is null && services.GetService<IStorage>() is not null)
        {
            throw new InvalidOperationException("Aronia: the EF Core bridge reads Aronia's content in Postgres, and this host's storage is another. Use UsePostgres(connectionString), or leave out UseAronia and read content with Aronia's typed readers.");
        }
        var schema = storage?.Schema ?? "aronia";
        ((IDbContextOptionsBuilderInfrastructure)builder).AddOrUpdateExtension(new AroniaOptionsExtension(registry, schema));
        return builder;
    }

    /// <inheritdoc cref="UseAronia(DbContextOptionsBuilder, IServiceProvider)"/>
    [RequiresUnreferencedCode(NoNativeAot)]
    [RequiresDynamicCode(NoNativeAot)]
    public static DbContextOptionsBuilder<TContext> UseAronia<TContext>(this DbContextOptionsBuilder<TContext> builder, IServiceProvider services)
        where TContext : DbContext =>
        (DbContextOptionsBuilder<TContext>)UseAronia((DbContextOptionsBuilder)builder, services);
}
