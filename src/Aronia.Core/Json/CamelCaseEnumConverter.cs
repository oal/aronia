using System.Text.Json;
using System.Text.Json.Serialization;

namespace Aronia.Json;

/// <summary>Serializes an enum as its camelCase member name, the wire convention.</summary>
public sealed class CamelCaseEnumConverter<TEnum>() : JsonStringEnumConverter<TEnum>(JsonNamingPolicy.CamelCase, allowIntegerValues: false)
    where TEnum : struct, Enum;
