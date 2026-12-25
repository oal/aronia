using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Aronia.EntityFrameworkCore;

/// <summary>
/// Maps <see cref="Ref{T}"/> to lowercase uuid <c>TEXT</c>, as Aronia stores ids (EF Core's own Guid text is uppercase),
/// so a reference on your own entities compares, joins and indexes with <c>entry_id</c>.
/// </summary>
internal sealed class SqliteRefMappingPlugin : IRelationalTypeMappingSourcePlugin
{
    private static readonly ConcurrentDictionary<Type, RelationalTypeMapping> Cache = new();

    public RelationalTypeMapping? FindMapping(in RelationalTypeMappingInfo mappingInfo)
    {
        if (mappingInfo.ClrType is not { IsGenericType: true } clr || clr.GetGenericTypeDefinition() != typeof(Ref<>)
            || mappingInfo.StoreTypeName is { } store && !string.Equals(store, "TEXT", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return For(clr);
    }

    /// <summary>The mapping for a <see cref="Ref{T}"/> type (one per type).</summary>
    public static RelationalTypeMapping For(Type refType) => Cache.GetOrAdd(refType, Create);

    private static RelationalTypeMapping Create(Type refType)
    {
        var converter = (ValueConverter)Activator.CreateInstance(typeof(RefConverter<>).MakeGenericType(refType.GetGenericArguments()))!;
        return (RelationalTypeMapping)new StringTypeMapping("TEXT", System.Data.DbType.String).WithComposedConverter(converter);
    }

    private sealed class RefConverter<T>() : ValueConverter<Ref<T>, string>(r => r.Id.ToString(), id => new Ref<T>(Guid.Parse(id))) where T : IEntry;
}
