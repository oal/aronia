using System.Data;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Aronia.EntityFrameworkCore;

/// <summary>
/// Maps <see cref="Ref{T}"/> to <c>uuid</c>, so a reference to an entry is a plain column on your own entities (a
/// scalar property, never a navigation) and compares, joins and indexes as a uuid.
/// </summary>
internal sealed class RefTypeMappingPlugin : IRelationalTypeMappingSourcePlugin
{
    public RelationalTypeMapping? FindMapping(in RelationalTypeMappingInfo mappingInfo)
    {
        if (mappingInfo.ClrType is not { IsGenericType: true } clr || clr.GetGenericTypeDefinition() != typeof(Ref<>)
            || mappingInfo.StoreTypeName is { } store && !string.Equals(store, "uuid", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return For(clr);
    }

    public static RelationalTypeMapping For(Type refType)
    {
        var converter = (ValueConverter)Activator.CreateInstance(typeof(RefConverter<>).MakeGenericType(refType.GetGenericArguments()))!;
        return (RelationalTypeMapping)new GuidTypeMapping("uuid", DbType.Guid).WithComposedConverter(converter);
    }

    private sealed class RefConverter<T>() : ValueConverter<Ref<T>, Guid>(r => r.Id, id => new Ref<T>(id)) where T : IEntry;
}
