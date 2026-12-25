using System.Diagnostics.CodeAnalysis;
using Aronia.Schema;
using Aronia.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Aronia.EntityFrameworkCore;

public static class AroniaSqliteDbContextOptionsBuilderExtensions
{
    private const string NoNativeAot = "The EF Core bridge builds types and queries at runtime and doesn't run trimmed or as native AOT. Publish this host without PublishAot.";

    /// <summary>
    /// Puts the host's Aronia content beside this DbContext's own tables, which are in a SQLite file of the app's own, never
    /// Aronia's. Aronia's file is attached to each of the context's connections as <c>aronia</c>, <b>read-only</b>:
    /// <see cref="Ref{T}"/> properties of your entities map to lowercase uuid <c>TEXT</c> columns, and
    /// <see cref="AroniaQueryableExtensions.Published{T}"/> reads published documents in the same statements. Aronia's
    /// tables are never written, migrated or tracked through EF Core.
    /// </summary>
    /// <remarks>
    /// The connection is opened with a <c>file:</c> name, which SQLite needs to attach read-only, so give a connection string
    /// or a closed <c>SqliteConnection</c>: an open one you made yourself can read only your own tables unless it was opened
    /// with <c>Data Source=file:…</c>. Before Aronia's file exists (the host makes it at its first start) the context works,
    /// for migrations too, and only <see cref="AroniaQueryableExtensions.Published{T}"/> fails.
    /// </remarks>
    /// <param name="builder">The options of <c>UseSqlite</c>.</param>
    /// <param name="services">The host's services (with <c>AddAronia().UseSqlite(…)</c>): the content model and Aronia's file come from there.</param>
    /// <example><code>builder.Services.AddDbContext&lt;ShopDb&gt;((sp, o) =&gt; o.UseSqlite("Data Source=data/shop.db", x =&gt; x.UseAronia(sp)));</code></example>
    [RequiresUnreferencedCode(NoNativeAot)]
    [RequiresDynamicCode(NoNativeAot)]
    public static SqliteDbContextOptionsBuilder UseAronia(this SqliteDbContextOptionsBuilder builder, IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(services);
        var registry = services.GetRequiredService<SchemaRegistry>();
        // Only UseSqlite sets a path: the options themselves can be asked for on any host.
        if (services.GetService<IOptions<SqliteStorageOptions>>()?.Value.Path is not { Length: > 0 } path)
        {
            throw new InvalidOperationException("Aronia: this EF Core bridge attaches Aronia's SQLite file, and this host's storage isn't SQLite (no UseSqlite). With UsePostgres, add Aronia.EntityFrameworkCore.Postgres and write UseNpgsql(connectionString, x => x.UseAronia(sp)).");
        }
        var file = Path.GetFullPath(path);
        var options = ((IRelationalDbContextOptionsBuilderInfrastructure)builder).OptionsBuilder;
        options.AddInterceptors(new AttachedContent(file));
        BridgeProvider.Add(options, registry, new SqliteBridge(file));
        return builder;
    }
}
