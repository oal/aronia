using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;

namespace Aronia.Tests;

/// <summary>
/// Finds calls of the generic <c>JsonArray.Add&lt;T&gt;</c> in compiled assemblies. It isn't safe for native AOT, and a
/// collection expression with an item that isn't typed <c>JsonNode</c> (<c>JsonArray a = [new JsonObject()]</c>) calls it
/// without the build's trim and AOT analyzers noticing: only a native AOT publish fails
/// (docs/spec/02-architecture.md#native-aot). Compiled into the two test projects that together have every assembly
/// that sets <c>IsAotCompatible</c> beside them.
/// </summary>
internal static class JsonArrayAdds
{
    /// <summary>The assembly names of the projects under <c>src/</c> that set <c>IsAotCompatible</c>.</summary>
    public static IReadOnlyList<string> AotCompatibleAssemblies(string root) =>
    [
        .. Directory.EnumerateFiles(Path.Combine(root, "src"), "*.csproj", SearchOption.AllDirectories)
            .Select(path => (Path: path, Text: File.ReadAllText(path)))
            .Where(p => p.Text.Contains("<IsAotCompatible>true</IsAotCompatible>", StringComparison.Ordinal))
            .Select(p => Regex.Match(p.Text, "<AssemblyName>(.+?)</AssemblyName>") is { Success: true } name ? name.Groups[1].Value : Path.GetFileNameWithoutExtension(p.Path))
            .Order(StringComparer.Ordinal),
    ];

    /// <summary>Fails with the methods of the assemblies that call it, and what to write instead.</summary>
    public static void AssertNone(IEnumerable<string> assemblies)
    {
        var found = assemblies.SelectMany(In).ToList();
        Assert.True(found.Count == 0, "These methods call JsonArray.Add<T>, which a native AOT publish refuses. Usually it is a collection expression " +
            "with an item that isn't typed JsonNode: write new JsonArray(…), or cast the item to JsonNode.\n" + string.Join('\n', found));
    }

    /// <summary>The methods of an assembly beside the tests that call it, as <c>assembly: type.method</c>.</summary>
    public static IReadOnlyList<string> In(string assembly)
    {
        var path = Path.Combine(AppContext.BaseDirectory, assembly + ".dll");
        Assert.True(File.Exists(path), $"{assembly}.dll isn't beside the tests: reference its project from this one, so its use of JsonArray is checked.");
        using var file = new PEReader(File.OpenRead(path));
        var metadata = file.GetMetadataReader();
        var calls = Enumerable.Range(1, metadata.GetTableRowCount(TableIndex.MethodSpec))
            .Select(MetadataTokens.MethodSpecificationHandle)
            .Where(spec => IsJsonArrayAdd(metadata, metadata.GetMethodSpecification(spec).Method))
            .Select(spec => Call(MetadataTokens.GetToken(spec)))
            .ToList();
        if (calls.Count == 0)
        {
            return [];
        }
        return
        [
            .. metadata.MethodDefinitions
                .Select(metadata.GetMethodDefinition)
                .Where(m => m.RelativeVirtualAddress != 0
                    && file.GetMethodBody(m.RelativeVirtualAddress).GetILBytes() is { } il
                    && calls.Any(call => il.AsSpan().IndexOf(call) >= 0))
                .Select(m => $"{assembly}: {TypeName(metadata, m.GetDeclaringType())}.{metadata.GetString(m.Name)}"),
        ];
    }

    private static bool IsJsonArrayAdd(MetadataReader metadata, EntityHandle method)
    {
        if (method.Kind != HandleKind.MemberReference)
        {
            return false;
        }
        var member = metadata.GetMemberReference((MemberReferenceHandle)method);
        if (member.Parent.Kind != HandleKind.TypeReference || !metadata.StringComparer.Equals(member.Name, "Add"))
        {
            return false;
        }
        var type = metadata.GetTypeReference((TypeReferenceHandle)member.Parent);
        return metadata.StringComparer.Equals(type.Name, "JsonArray") && metadata.StringComparer.Equals(type.Namespace, "System.Text.Json.Nodes");
    }

    /// <summary>The instruction's bytes: <c>callvirt</c> and the method's token.</summary>
    private static byte[] Call(int token)
    {
        var call = new byte[5];
        call[0] = (byte)ILOpCode.Callvirt;
        BinaryPrimitives.WriteInt32LittleEndian(call.AsSpan(1), token);
        return call;
    }

    /// <summary>With the types around it: an async method's code is in a type of its own, named after it.</summary>
    private static string TypeName(MetadataReader metadata, TypeDefinitionHandle handle)
    {
        var type = metadata.GetTypeDefinition(handle);
        var name = metadata.GetString(type.Name);
        return type.GetDeclaringType() is { IsNil: false } outer ? $"{TypeName(metadata, outer)}.{name}" : name;
    }
}
