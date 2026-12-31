using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.RegularExpressions;
using Aronia.Operations;
using Aronia.Problems;

namespace Aronia.AspNetCore;

/// <summary>
/// The Authoring API's OpenAPI 3.1 document, generated from the operation catalog: one path item per HTTP projection,
/// the input and result JSON Schemas the catalog exports (the same ones <c>GET /operations</c> serves), the metadata as
/// <c>x-aronia-*</c> extensions, and the problem shape with every typed reason documented. It is committed
/// (<c>docs/openapi/authoring.v1.json</c>) and diffed in CI, so a change to an operation shows up in review.
/// </summary>
public static partial class OpenApiDocument
{
    public static JsonSerializerOptions WriteOptions { get; } = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static JsonObject Build(OperationCatalog catalog)
    {
        var schemas = new JsonObject();
        var paths = new SortedDictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var operation in catalog.Operations.Where(o => o.Http is not null))
        {
            var http = operation.Http!;
            var name = Pascal(operation.Name);
            var input = Relocate(JsonNode.Parse(catalog.InputSchema(operation).GetRawText())!, $"{name}Input");
            var result = Relocate(JsonNode.Parse(catalog.ResultSchema(operation).GetRawText())!, $"{name}Result");
            schemas[$"{name}Input"] = input;
            schemas[$"{name}Result"] = result;

            var path = "/" + http.Path;
            if (!paths.TryGetValue(path, out var item))
            {
                paths[path] = item = [];
            }
            item[http.Method.ToLowerInvariant()] = Operation(operation, input, name, schemas);
        }
        schemas["Problem"] = ProblemSchema();
        schemas["Run"] = Relocate(JsonNode.Parse(catalog.Json.GetTypeInfo(typeof(Aronia.Operations.Runs.RunView)).GetJsonSchemaAsNode().ToJsonString())!, "Run");

        var pathsNode = new JsonObject();
        foreach (var (path, item) in paths)
        {
            pathsNode[path] = item;
        }
        return new JsonObject
        {
            ["openapi"] = "3.1.1",
            ["info"] = new JsonObject
            {
                ["title"] = "Aronia Authoring API",
                ["version"] = "v1",
                ["description"] = "Every management action, projected from the operation catalog (docs/spec/06-api.md). Writes accept dryRun, Idempotency-Key and, where a dry run asks for it, Aronia-Confirm-Token. A body has at most 1 MiB, or the operation's x-aronia-max-input-bytes."
                    + (catalog.Operations.Any(o => o.Metadata.Module is not null) ? " An operation with x-aronia-module comes with that module: a host without it answers 404 not_found." : ""),
                ["x-aronia-catalog-hash"] = catalog.Hash,
            },
            ["servers"] = new JsonArray(new JsonObject { ["url"] = AuthoringEndpoints.BasePath }),
            ["security"] = new JsonArray(new JsonObject { ["bearer"] = new JsonArray() }),
            ["paths"] = pathsNode,
            ["components"] = new JsonObject
            {
                ["securitySchemes"] = new JsonObject
                {
                    ["bearer"] = new JsonObject
                    {
                        ["type"] = "http", ["scheme"] = "bearer",
                        ["description"] = "A personal access token (aru_), a service token (ars_), or in development the local developer identity.",
                    },
                },
                ["schemas"] = schemas,
            },
        };
    }

    private static JsonObject Operation(OperationDescriptor operation, JsonNode input, string name, JsonObject schemas)
    {
        var m = operation.Metadata;
        var http = operation.Http!;
        var write = m.Effect != Effect.Read;
        var routeNames = RouteParameter().Matches(http.Path).Select(x => x.Groups[1].Value).ToList();
        var properties = input["properties"] as JsonObject ?? [];
        var required = (input["required"] as JsonArray)?.Select(r => (string?)r).ToHashSet() ?? [];
        var parameters = new JsonArray();
        foreach (var route in routeNames)
        {
            parameters.Add((JsonNode)new JsonObject
            {
                ["name"] = route, ["in"] = "path", ["required"] = true,
                ["schema"] = properties[route]?.DeepClone() ?? new JsonObject { ["type"] = "string" },
            });
        }
        var hasBody = !(http.Method is "GET" or "DELETE" or "HEAD");
        if (!hasBody)
        {
            foreach (var (property, schema) in properties.Where(p => !routeNames.Contains(p.Key)))
            {
                parameters.Add((JsonNode)new JsonObject
                {
                    ["name"] = property, ["in"] = "query", ["required"] = required.Contains(property),
                    ["schema"] = schema?.DeepClone(), ["explode"] = false,
                });
            }
        }
        // What AuthoringEndpoints fills from If-Match. A read's version (entries.getVersion) is an entry's version in the path, not a changeset's.
        if (properties.ContainsKey("baseRevision"))
        {
            parameters.Add((JsonNode)Header("If-Match", "The draft revision the change is based on, as read where it is written: with the same changeset, or without one for the shared draft; fills baseRevision."));
        }
        else if (write && properties.ContainsKey("version"))
        {
            parameters.Add((JsonNode)Header("If-Match", "The changeset version the change is based on; fills version."));
        }
        if (write)
        {
            parameters.Add((JsonNode)new JsonObject
            {
                ["name"] = "dryRun", ["in"] = "query", ["required"] = false, ["schema"] = new JsonObject { ["type"] = "boolean" },
                ["description"] = "Run for real in a transaction that is rolled back (or send Aronia-Dry-Run: true).",
            });
            parameters.Add((JsonNode)Header("Idempotency-Key", "A retry with the same key and input returns the stored result for 24 hours; another input with the key is a conflict."));
            parameters.Add((JsonNode)Header("Aronia-Confirm-Token", "The confirm token from a dry run of the same call, where the policy asks for one."));
        }

        var responses = new JsonObject
        {
            [http.SuccessStatus.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new JsonObject
            {
                ["description"] = "The result" + (write ? " (a dry run returns the same, with Aronia-Dry-Run: true and, for publishing and destructive operations, Aronia-Confirm-Token)" : ""),
                ["content"] = operation.AnswersWithStream
                    // The live event stream itself when the request accepts text/event-stream (live.stream); the JSON shape otherwise.
                    ? new JsonObject
                    {
                        ["text/event-stream"] = new JsonObject { ["schema"] = new JsonObject { ["type"] = "string" } },
                        ["application/json"] = Json(new JsonObject { ["$ref"] = $"#/components/schemas/{name}Result" }),
                    }
                    // The file itself (uploads.file), in its own media type; the JSON shape is what other surfaces get.
                    : operation.AnswersWithFile
                        ? new JsonObject { ["*/*"] = new JsonObject { ["schema"] = new JsonObject { ["type"] = "string", ["format"] = "binary" } } }
                        : Json(new JsonObject { ["$ref"] = $"#/components/schemas/{name}Result" }),
            },
            ["default"] = new JsonObject
            {
                ["description"] = "A problem (RFC 9457) with a typed reason",
                ["content"] = new JsonObject { ["application/problem+json"] = new JsonObject { ["schema"] = new JsonObject { ["$ref"] = "#/components/schemas/Problem" } } },
            },
        };
        if (m.LongRunning)
        {
            responses["202"] = new JsonObject
            {
                ["description"] = "Accepted: the work runs as a run (Location: runs/{id}); poll runs.get",
                ["content"] = Json(new JsonObject { ["$ref"] = $"#/components/schemas/{name}Result" }),
            };
        }

        var result = new JsonObject
        {
            ["operationId"] = operation.Name,
            ["summary"] = m.Summary,
            ["tags"] = new JsonArray(operation.Name.Split('.')[0]),
            ["parameters"] = parameters,
        };
        if (hasBody)
        {
            // The body is the input without the path's parameters, which the URL carries ({Name}Body where there are
            // any; the full input, {Name}Input, is what the catalog and the typed client describe).
            var upload = typeof(Aronia.Media.IUploadInput).IsAssignableFrom(operation.InputType);
            var bodyName = $"{name}Input";
            if (routeNames.Count > 0 && !upload)
            {
                var body = (JsonObject)input.DeepClone();
                body.Remove("$defs"); // its references point into {Name}Input's
                if (body["properties"] is JsonObject bodyProperties)
                {
                    foreach (var route in routeNames)
                    {
                        bodyProperties.Remove(route);
                    }
                }
                if (body["required"] is JsonArray bodyRequired)
                {
                    var rest = bodyRequired.Select(r => (string?)r).Where(r => r is not null && !routeNames.Contains(r)).ToList();
                    body.Remove("required");
                    if (rest.Count > 0)
                    {
                        body["required"] = new JsonArray([.. rest.Select(r => (JsonNode)r!)]);
                    }
                }
                bodyName = $"{name}Body";
                schemas[bodyName] = body;
            }
            var bodyRequires = schemas[bodyName]!["required"] is JsonArray { Count: > 0 };
            var examples = new JsonObject();
            for (var i = 0; i < m.Examples.Count; i++)
            {
                var value = JsonNode.Parse(m.Examples[i].Input);
                if (value is JsonObject example)
                {
                    foreach (var route in routeNames)
                    {
                        example.Remove(route);
                    }
                }
                examples[$"example{i + 1}"] = new JsonObject { ["summary"] = m.Examples[i].Summary, ["value"] = value };
            }
            result["requestBody"] = upload
                ? new JsonObject
                {
                    // An upload streams its file as multipart/form-data (one binary part named 'file').
                    ["required"] = true,
                    ["content"] = new JsonObject
                    {
                        ["multipart/form-data"] = new JsonObject
                        {
                            ["schema"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["required"] = new JsonArray("file"),
                                ["properties"] = new JsonObject
                                {
                                    ["file"] = new JsonObject { ["type"] = "string", ["format"] = "binary", ["description"] = "The file's bytes; its media type is sniffed from them." },
                                },
                            },
                            ["encoding"] = new JsonObject { ["file"] = new JsonObject { ["contentType"] = "application/octet-stream" } },
                        },
                    },
                }
                : new JsonObject
                {
                    ["required"] = bodyRequires,
                    ["content"] = new JsonObject
                    {
                        ["application/json"] = new JsonObject { ["schema"] = new JsonObject { ["$ref"] = $"#/components/schemas/{bodyName}" }, ["examples"] = examples },
                    },
                };
        }
        result["responses"] = responses;
        result["x-aronia-effect"] = JsonNamingPolicy.CamelCase.ConvertName(m.Effect.ToString());
        result["x-aronia-scope"] = m.Scope;
        result["x-aronia-permissions"] = new JsonArray([.. m.RequiredPermissions.Select(p => (JsonNode)p)]);
        result["x-aronia-idempotent"] = m.Idempotent;
        result["x-aronia-dry-run"] = m.DryRunnable;
        result["x-aronia-destructive"] = m.Destructive;
        result["x-aronia-long-running"] = m.LongRunning;
        result["x-aronia-no-agents"] = m.NoAgents;
        if (hasBody && m.MaxInputBytes != InputSizes.Default)
        {
            // Unless a host sets another; what every other operation takes is said in the document's description.
            result["x-aronia-max-input-bytes"] = m.MaxInputBytes;
        }
        if (m.Module is not null)
        {
            result["x-aronia-module"] = m.Module;
        }
        result["x-aronia-reasons"] = new JsonArray([.. m.Reasons.Select(r => (JsonNode)r.ToString())]);
        if (!hasBody && m.Examples.Count > 0)
        {
            result["x-aronia-examples"] = new JsonArray([.. m.Examples.Select(e => (JsonNode)new JsonObject { ["summary"] = e.Summary, ["value"] = JsonNode.Parse(e.Input) })]);
        }
        return result;
    }

    private static JsonObject Header(string name, string description) => new()
    {
        ["name"] = name, ["in"] = "header", ["required"] = false, ["schema"] = new JsonObject { ["type"] = "string" }, ["description"] = description,
    };

    private static JsonObject Json(JsonObject schema) => new() { ["application/json"] = new JsonObject { ["schema"] = schema } };

    internal static JsonObject ProblemSchema()
    {
        var codes = new JsonArray([.. Enum.GetValues<ProblemCode>().Select(c => (JsonNode)c.WireName())]);
        var reasons = new JsonArray([.. ReasonCatalog.All.Select(r => (JsonNode)new JsonObject
        {
            ["code"] = r.Code, ["reason"] = r.Reason, ["description"] = r.Description, ["hint"] = r.Hint,
        })]);
        return new JsonObject
        {
            ["type"] = "object",
            ["description"] = "RFC 9457 problem details, extended: reason comes from a typed enum per code (x-aronia-reasons documents each).",
            ["required"] = new JsonArray("type", "title", "status", "code"),
            ["properties"] = new JsonObject
            {
                ["type"] = new JsonObject { ["type"] = "string", ["format"] = "uri" },
                ["title"] = new JsonObject { ["type"] = "string" },
                ["status"] = new JsonObject { ["type"] = "integer" },
                ["code"] = new JsonObject { ["type"] = "string", ["enum"] = codes },
                ["reason"] = new JsonObject
                {
                    ["type"] = new JsonArray("string", "null"),
                    ["enum"] = new JsonArray([.. ReasonCatalog.All.Select(r => r.Reason).Distinct().Order(StringComparer.Ordinal).Select(r => (JsonNode)r), null]),
                },
                ["detail"] = new JsonObject { ["type"] = new JsonArray("string", "null") },
                ["hint"] = new JsonObject { ["type"] = new JsonArray("string", "null") },
                ["fix"] = new JsonObject
                {
                    ["type"] = new JsonArray("object", "null"),
                    ["properties"] = new JsonObject { ["operation"] = new JsonObject { ["type"] = "string" }, ["input"] = new JsonObject { ["type"] = "object" } },
                },
                ["errors"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["pointer"] = new JsonObject { ["type"] = "string" },
                            ["code"] = new JsonObject { ["type"] = "string" },
                            ["message"] = new JsonObject { ["type"] = "string" },
                            ["detail"] = new JsonObject { ["type"] = new JsonArray("string", "null"), ["description"] = "A publish check error's longer explanation, in English (checkFailed errors only)." },
                            ["hint"] = new JsonObject { ["type"] = new JsonArray("string", "null"), ["description"] = "A publish check error's hint, in English (checkFailed errors only)." },
                            ["title"] = new JsonObject
                            {
                                ["type"] = new JsonArray("object", "null"),
                                ["description"] = "A publish check's title, in English and Norwegian (checkFailed errors only).",
                                ["properties"] = new JsonObject
                                {
                                    ["en"] = new JsonObject { ["type"] = "string" },
                                    ["nb"] = new JsonObject { ["type"] = "string" },
                                },
                                ["required"] = new JsonArray("en", "nb"),
                            },
                            ["entry"] = new JsonObject { ["type"] = "string", ["format"] = "uuid", ["description"] = "Publishing's field problems: the entry the field belongs to." },
                            ["locale"] = new JsonObject { ["type"] = "string", ["description"] = "Publishing's field problems: the variant's locale (none for a field of the invariant part). With a target: the locale the target isn't live in." },
                            ["target"] = new JsonObject { ["type"] = "string", ["format"] = "uuid", ["description"] = "requiredRefNotLive and parentNotLive: the entry that must be live first, or be published with this one (entries.publish's with). targetLanguageMissing: the entry that must get the language." },
                        },
                    },
                },
                ["traceId"] = new JsonObject { ["type"] = "string" },
            },
            ["x-aronia-reasons"] = reasons,
        };
    }

    /// <summary>Points a schema's own <c>$ref</c>s (relative to its root, for recursive types) at its place in components.</summary>
    private static JsonNode Relocate(JsonNode schema, string name)
    {
        void Walk(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject obj:
                    if (obj["$ref"] is JsonValue reference && reference.GetValue<string>() is { } target && target.StartsWith('#'))
                    {
                        obj["$ref"] = $"#/components/schemas/{name}" + target.TrimStart('#');
                    }
                    foreach (var (_, child) in obj.ToList())
                    {
                        Walk(child);
                    }
                    break;
                case JsonArray array:
                    foreach (var child in array)
                    {
                        Walk(child);
                    }
                    break;
            }
        }
        Walk(schema);
        return schema;
    }

    private static string Pascal(string operation) =>
        string.Concat(operation.Split('.').Select(part => char.ToUpperInvariant(part[0]) + part[1..]));

    [GeneratedRegex(@"\{([A-Za-z0-9_]+)\}")]
    private static partial Regex RouteParameter();
}
