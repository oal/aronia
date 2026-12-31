using System.Text.Json.Nodes;

namespace Aronia.PropertyTests;

/// <summary>
/// The matched list's shared shape as stored: keys, order and invariant values, leaving out per-language texts.
/// Read from API responses only, so a check with it does not use a model's own calculation.
/// </summary>
internal static class MatchedListInvariant
{
    public static string Shape(JsonNode? entry)
    {
        if (entry?["fields"]?["inputs"] is not JsonArray inputs)
        {
            return "";
        }
        return string.Join("|", inputs.Select(Item));
    }

    private static string Item(JsonNode? node)
    {
        if (node is not JsonObject item)
        {
            return "?";
        }
        var key = (string?)item["key"] ?? "";
        var type = (string?)item["type"] ?? "";
        if (item["fields"] is not JsonObject fields)
        {
            return $"{key}:{type}";
        }
        return type switch
        {
            "formInput" => $"{key}:{type}:name={(string?)fields["name"] ?? ""}:options=[{List(fields["options"], Option)}]"
                + $":choices=[{List(fields["choices"], Choice)}]:detail={Choice(fields["detail"])}"
                + $":fixed=[{List(fields["fixed"], Choice)}]:fixedOptions=[{List(fields["fixedOptions"], Option)}]"
                + $":extra={Extra(fields["extra"])}:fixedTag={Ref(fields["fixedTag"])}:shared={Ref(fields["shared"])}",
            "formNote" => $"{key}:{type}:code={(string?)fields["code"] ?? ""}",
            _ => $"{key}:{type}:code={(string?)fields["code"] ?? ""}:value={(string?)fields["value"] ?? ""}",
        };
    }

    private static string List(JsonNode? node, Func<JsonNode?, string> item) =>
        node is JsonArray array ? string.Join(",", array.Select(item)) : "";

    private static string Option(JsonNode? node)
    {
        if (node is not JsonObject option)
        {
            return "?";
        }
        if (option["fields"] is not JsonObject fields)
        {
            return (string?)option["key"] ?? "";
        }
        return $"{(string?)option["key"] ?? ""}:value={(string?)fields["value"] ?? ""}:options=[{List(fields["options"], Option)}]"
            + $":child={Option(fields["child"])}:extra={Extra(fields["extra"])}";
    }

    private static string Choice(JsonNode? node)
    {
        if (node is not JsonObject choice)
        {
            return node is null ? "" : node.ToJsonString();
        }
        return $"{(string?)choice["key"] ?? ""}:value={(string?)choice["fields"]?["value"] ?? (string?)choice["value"] ?? ""}";
    }

    private static string Extra(JsonNode? node) =>
        node is JsonObject extra ? $"{(string?)extra["key"] ?? ""}:{(string?)extra["fields"]?["code"] ?? ""}" : "";

    private static string Ref(JsonNode? node) =>
        node is JsonObject component ? $"{(string?)component["key"] ?? ""}:{(string?)component["ref"] ?? (string?)component["sys"]?["ref"] ?? ""}" : "";
}
