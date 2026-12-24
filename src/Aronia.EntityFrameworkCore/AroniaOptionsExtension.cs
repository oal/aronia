using Aronia.Postgres;
using Aronia.Schema;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql.EntityFrameworkCore.PostgreSQL.Query;

namespace Aronia.EntityFrameworkCore;

/// <summary>The bridge's options on a DbContext: the host's content model and the schema Aronia's tables live in.</summary>
internal sealed class AroniaOptionsExtension(SchemaRegistry registry, string schema) : IDbContextOptionsExtension
{
    public SchemaRegistry Registry { get; } = registry;

    /// <summary>The Postgres schema of Aronia's tables (<see cref="PostgresStorageOptions.Schema"/>).</summary>
    public string Schema { get; } = schema;

    public ContentTypes Types { get; } = new(registry);

    public DbContextOptionsExtensionInfo Info => new ExtensionInfo(this);

    public void ApplyServices(IServiceCollection services)
    {
        // The decimal guard wraps Npgsql's postprocessor, whichever extension applied its services first (Npgsql's are
        // TryAdd, so a registration already there is Npgsql's own and goes).
        services.RemoveAll<IQueryTranslationPostprocessorFactory>();
        new EntityFrameworkRelationalServicesBuilder(services)
            .TryAdd<IQueryTranslationPostprocessorFactory, DecimalGuardFactory>()
            .TryAdd<IRelationalTypeMappingSourcePlugin, RefTypeMappingPlugin>()
            .TryAdd<IMethodCallTranslatorPlugin, FieldTranslatorPlugin>()
            .TryAdd<IConventionSetPlugin, PublishedDocumentConventions>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IInterceptor, FieldRewriter>());
    }

    public void Validate(IDbContextOptions options)
    {
        // The field expressions are Npgsql's (jsonb traversal): another provider would fail late and obscurely.
        if (options.Extensions.OfType<RelationalOptionsExtension>().FirstOrDefault() is not { } provider
            || provider.GetType().Assembly != typeof(NpgsqlSqlExpressionFactory).Assembly)
        {
            throw new InvalidOperationException("UseAronia() needs Npgsql: call UseNpgsql on the same DbContext options.");
        }
    }

    private sealed class ExtensionInfo(AroniaOptionsExtension extension) : DbContextOptionsExtensionInfo(extension)
    {
        private new AroniaOptionsExtension Extension => (AroniaOptionsExtension)base.Extension;

        public override bool IsDatabaseProvider => false;

        public override string LogFragment => "using Aronia ";

        // The model (one entity type per content type) depends on the content model, so contexts over different ones
        // get different service providers and models.
        public override int GetServiceProviderHashCode() => HashCode.Combine(Extension.Registry, Extension.Schema);

        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) =>
            other is ExtensionInfo info && ReferenceEquals(info.Extension.Registry, Extension.Registry) && info.Extension.Schema == Extension.Schema;

        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo) => debugInfo["Aronia:Schema"] = Extension.Schema;
    }
}

/// <summary>The model's entry types by CLR type, with their generated readers and current schemas.</summary>
internal sealed class ContentTypes(SchemaRegistry registry)
{
    private readonly Dictionary<Type, IContentTypeInfo> _byClr = registry.Model.Types.ToDictionary(t => t.ClrType);

    public IEnumerable<IContentTypeInfo> All => _byClr.Values;

    /// <summary>The generated reader and the schema reads use (the applied manifest, or the pending view of it).</summary>
    public (IContentTypeInfo Info, ContentTypeSchema Schema) Find(Type clr) => Find(clr, registry.View);

    /// <summary>As <see cref="Find(Type)"/>, for a view already taken for one piece of work.</summary>
    public (IContentTypeInfo Info, ContentTypeSchema Schema) Find(Type clr, SchemaView view)
    {
        if (!_byClr.TryGetValue(clr, out var info))
        {
            throw new InvalidOperationException($"{clr.Name} isn't a content type of the model this DbContext was configured with.");
        }
        var schema = view.ReadSchema.FindType(info.Key)
            ?? throw new InvalidOperationException($"The content type '{info.Key}' isn't in the applied schema.");
        return (info, schema);
    }

    /// <summary>The generated reader and the code's own schema for it: the shape the reader reads, pending plan or not.</summary>
    public (IContentTypeInfo Info, ContentTypeSchema Schema) Current(Type clr) => Current(clr, registry.View);

    /// <summary>As <see cref="Current(Type)"/>, for a view already taken for one piece of work.</summary>
    public (IContentTypeInfo Info, ContentTypeSchema Schema) Current(Type clr, SchemaView view)
    {
        var (info, _) = Find(clr, view);
        return (info, view.Schema.FindType(info.Key)!);
    }

    /// <summary>
    /// The applied model's type for a code type, through the key history: a newer applied model may have renamed the
    /// type, and a pending plan may still store its earlier key.
    /// </summary>
    public ContentTypeSchema Stored(ContentTypeSchema code, SchemaView view)
    {
        var stored = view.StoredSchema;
        if (view.IsOlder)
        {
            // A type whose old key has gone to another type: the applied model's type under that key isn't this one.
            var history = stored.History;
            var revision = history.RevisionOf(view.Schema.Hash);
            // Removing a type leaves no reading of its key, so ask where the older model's other types went. A key it
            // doesn't have is no sign: the history keeps every rename, also those the code no longer declares.
            if (view.Schema.Types.Any(t => t.Key != code.Key && KeyHistory.LeadsTo(history.Data.Types, t.Key, code.Key)))
            {
                throw new InvalidOperationException(
                    $"The content type '{code.Key}' isn't in the applied content model: its key was removed and then given to another type, and this host runs an older model than the database's. Deploy the newer model to this host.");
            }
            var reading = history.Data.TypesTaken?.GetValueOrDefault(code.Key)?.FirstOrDefault(r => revision < r.Until);
            if (reading is not null && (reading.Another || (reading.Fields.Count > 0 && !(reading.Fields.Count == 1 && reading.Fields[0] == code.Key))))
            {
                var owner = reading.Another || reading.Fields.Count > 0 ? $"now belongs to {string.Join(", ", reading.Fields.Select(k => $"'{k}'"))}" : "was removed";
                throw new InvalidOperationException(
                    $"The content type '{code.Key}' isn't in the applied content model: its key {owner}, and this host runs an older model than the database's. Deploy the newer model to this host.");
            }
        }
        if (stored.FindType(code.Key) is { } same)
        {
            return same;
        }
        if (stored.FindTypeOrAlias(code.Key) is { } alias)
        {
            return alias;
        }
        throw new InvalidOperationException(view.IsOlder
            ? $"The content type '{code.Key}' isn't in the applied content model: this host runs an older model than the database's. Deploy the newer model to this host."
            : $"The content type '{code.Key}' isn't in the applied schema.");
    }
}
