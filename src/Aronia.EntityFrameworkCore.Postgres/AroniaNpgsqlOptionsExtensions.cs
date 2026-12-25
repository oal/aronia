using System.Diagnostics.CodeAnalysis;
using Aronia.Postgres;
using Aronia.Schema;
using Aronia.Storage;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure;

namespace Aronia.EntityFrameworkCore;

public static class AroniaNpgsqlDbContextOptionsBuilderExtensions
{
    private const string NoNativeAot = "The EF Core bridge builds types and queries at runtime and doesn't run trimmed or as native AOT. Publish this host without PublishAot.";

    /// <summary>
    /// Puts the host's Aronia content beside this DbContext's own tables (it must use the same database as the host):
    /// <see cref="Ref{T}"/> properties of your entities map to <c>uuid</c> columns, and
    /// <see cref="AroniaQueryableExtensions.Published{T}"/> reads published documents in the same statements. Aronia's
    /// tables are never written, migrated or tracked through EF Core.
    /// </summary>
    /// <param name="builder">The options of <c>UseNpgsql</c>.</param>
    /// <param name="services">The host's services (with <c>AddAronia().UsePostgres(…)</c>): the content model and Aronia's schema come from there.</param>
    /// <example><code>builder.Services.AddDbContext&lt;ShopDb&gt;((sp, o) =&gt; o.UseNpgsql(connectionString, x =&gt; x.UseAronia(sp)));</code></example>
    [RequiresUnreferencedCode(NoNativeAot)]
    [RequiresDynamicCode(NoNativeAot)]
    public static NpgsqlDbContextOptionsBuilder UseAronia(this NpgsqlDbContextOptionsBuilder builder, IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(services);
        var registry = services.GetRequiredService<SchemaRegistry>();
        var storage = services.GetService<PostgresStorageOptions>();
        if (storage is null && services.GetService<IStorage>() is not null)
        {
            throw new InvalidOperationException("Aronia: this EF Core bridge reads Aronia's content in Postgres, and this host's storage is another. With UseSqlite, add Aronia.EntityFrameworkCore.Sqlite and write UseSqlite(appConnectionString, x => x.UseAronia(sp)); or leave out UseAronia and read content with Aronia's typed readers.");
        }
        BridgeProvider.Add(((IRelationalDbContextOptionsBuilderInfrastructure)builder).OptionsBuilder, registry, new PostgresBridge(storage?.Schema ?? "aronia"));
        return builder;
    }
}
