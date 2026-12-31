using System.Text.Json.Nodes;

namespace Aronia.AspNetCore;

/// <summary>
/// The Query API's OpenAPI 3.1 document, generated from the same endpoint declarations the routes are mapped from
/// (<see cref="QueryApi.Endpoints"/>). Content fields depend on the project's model, so entries are described by their
/// wire shape (<c>id</c>, <c>type</c>, <c>locale</c>, <c>sys</c>, <c>fields</c>); the typed shapes come from codegen.
/// Committed as <c>docs/openapi/query.v1.json</c> and diffed in CI.
/// </summary>
public static class QueryOpenApi
{
    public static JsonObject Build()
    {
        var paths = new JsonObject();
        foreach (var endpoint in QueryApi.Endpoints.OrderBy(e => e.Path, StringComparer.Ordinal))
        {
            var parameters = new JsonArray();
            foreach (var p in endpoint.Parameters)
            {
                var schema = new JsonObject { ["type"] = p.Type };
                if (p.Format is not null)
                {
                    schema["format"] = p.Format;
                }
                var parameter = new JsonObject
                {
                    ["name"] = p.Name,
                    ["in"] = p.In,
                    ["required"] = p.Required || p.In == "path",
                    ["description"] = p.Description,
                    ["schema"] = schema,
                };
                if (p.Type == "object")
                {
                    parameter["style"] = "deepObject";
                    parameter["explode"] = true;
                }
                parameters.Add((JsonNode)parameter);
            }
            var item = paths["/" + endpoint.Path] as JsonObject ?? [];
            paths["/" + endpoint.Path] = item;
            var operation = new JsonObject
            {
                ["operationId"] = endpoint.OperationId,
                ["summary"] = endpoint.Summary,
                ["parameters"] = parameters,
                ["responses"] = new JsonObject
                {
                    ["200"] = new JsonObject
                    {
                        ["description"] = endpoint.ResultDescription ?? "OK. Carries ETag, Cache-Control, the cache tags (Cache-Tag, configurable) and Aronia-Schema.",
                        ["content"] = new JsonObject { [endpoint.ResultContentType] = new JsonObject { ["schema"] = Ref(endpoint.Result) } },
                    },
                    ["304"] = new JsonObject { ["description"] = "Not modified (If-None-Match matched the ETag)." },
                    ["default"] = new JsonObject
                    {
                        ["description"] = "A problem (application/problem+json); a 404 still carries the cache tags that purge it.",
                        ["content"] = new JsonObject { ["application/problem+json"] = new JsonObject { ["schema"] = Ref("Problem") } },
                    },
                },
            };
            if (endpoint.ResultContentType == GraphQLEndpoint.ResponseMediaType)
            {
                // A GraphQL document that ran nothing answers in GraphQL's own shape, not as a problem.
                operation["responses"]!["400"] = new JsonObject
                {
                    ["description"] = "A document that didn't parse, validate, stay within the limits or coerce its variables: errors only.",
                    ["content"] = new JsonObject { [endpoint.ResultContentType] = new JsonObject { ["schema"] = Ref(endpoint.Result) } },
                };
            }
            if (endpoint.Body is { } body)
            {
                operation["requestBody"] = new JsonObject { ["required"] = true, ["content"] = Json(Ref(body)) };
            }
            item[endpoint.Method.ToLowerInvariant()] = operation;
        }
        return new JsonObject
        {
            ["openapi"] = "3.1.1",
            ["info"] = new JsonObject
            {
                ["title"] = "Aronia Query API",
                ["version"] = "v1",
                ["description"] = "Published content, shaped for SSR and CDNs (docs/spec/06-api.md#query-api). Public sites need no token; a read token (arr_) unlocks visibility groups and private sites; a preview token (arp_) reads its stack of drafts over published content (private, no-store).",
            },
            ["servers"] = new JsonArray(new JsonObject { ["url"] = QueryEndpoints.BasePath }),
            ["security"] = new JsonArray(new JsonObject(), new JsonObject { ["read"] = new JsonArray() }, new JsonObject { ["preview"] = new JsonArray() }),
            ["paths"] = paths,
            ["components"] = new JsonObject
            {
                ["securitySchemes"] = new JsonObject
                {
                    ["read"] = new JsonObject { ["type"] = "http", ["scheme"] = "bearer", ["description"] = "A read token (arr_) for the site." },
                    ["preview"] = new JsonObject { ["type"] = "http", ["scheme"] = "bearer", ["description"] = "A preview token (arp_, preview.createToken) for the site: its stack over published content." },
                },
                ["schemas"] = Schemas(),
            },
        };
    }

    private static JsonObject Json(JsonObject schema) => new() { ["application/json"] = new JsonObject { ["schema"] = schema } };

    private static JsonObject Ref(string name) => new() { ["$ref"] = "#/components/schemas/" + name };

    private static JsonObject Object(params (string Name, JsonNode Schema)[] properties) => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject(properties.Select(p => KeyValuePair.Create(p.Name, (JsonNode?)p.Schema))),
        ["required"] = new JsonArray([.. properties.Select(p => (JsonNode)p.Name)]),
    };

    private static JsonObject Type(string type, bool nullable = false) =>
        nullable ? new JsonObject { ["type"] = new JsonArray(type, "null") } : new JsonObject { ["type"] = type };

    private static JsonObject Array(JsonObject items) => new() { ["type"] = "array", ["items"] = items };

    private static JsonObject Described(JsonObject schema, string description)
    {
        schema["description"] = description;
        return schema;
    }

    private static JsonObject Meta()
    {
        var meta = Object(("cacheTags", Array(Type("string"))));
        // Only present when there is something to say (overlayLimited, searchFallback, searchApproximate).
        meta["properties"]!["warnings"] = Array(Object(("code", Type("string")), ("message", Type("string"))));
        return meta;
    }

    private static JsonObject SearchTotal(JsonObject schema)
    {
        schema["properties"]!["total"] = Described(Type("integer"),
            "With count=exact: how many hits a reader can page through (the full-text ranked cap when totalKind is moreThan).");
        schema["properties"]!["totalKind"] = Described(new JsonObject { ["enum"] = new JsonArray("exact", "moreThan", "ranked") },
            "With count=exact: exact (total is every match), moreThan (there are more matches than total, which is the ranked cap) or ranked (semantic and hybrid search: total is how many documents were ranked, not how many match).");
        return schema;
    }

    private static JsonObject Schemas()
    {
        var sys = new JsonObject
        {
            ["type"] = "object",
            ["description"] = "System data: site, version, status, title, url, alternates, createdAt, updatedAt, publishedAt, firstPublishedAt, parent, requestedLocale; on a site with a host per locale also locale, the locale url is in (the origin to put it on: a page served from a fallback's content has the reading locale's URL, and its own among its alternates).",
            ["additionalProperties"] = true,
        };
        var entry = Object(("id", Type("string")), ("type", Type("string")), ("locale", Type("string")), ("sys", sys),
            ("fields", new JsonObject { ["type"] = "object", ["description"] = "Content fields, per the model (see GET /schema and codegen).", ["additionalProperties"] = true }));
        var hit = entry.DeepClone().AsObject();
        hit["properties"]!["meta"] = new JsonObject
        {
            ["type"] = "object",
            ["description"] = "With snippet=true: an excerpt of the item's searchable text (null when it has none), its matches as UTF-16 offsets into text.",
            ["properties"] = new JsonObject
            {
                ["snippet"] = new JsonObject
                {
                    ["type"] = new JsonArray("object", "null"),
                    ["properties"] = new JsonObject
                    {
                        ["text"] = Type("string"),
                        ["matches"] = Array(Object(("start", Type("integer")), ("end", Type("integer")))),
                        ["section"] = Described(Object(("field", Type("string")), ("index", Type("integer")), ("heading", Type("string")), ("level", Type("integer")), ("id", Type("string"))),
                            "The heading above the first match, when it is in a rich text field below a heading: the field, the heading's position among the field's top-level headings (0 first), its text, its level and its own anchor (attrs.id) when it names one."),
                    },
                    ["required"] = new JsonArray("text", "matches"),
                },
            },
        };
        var item = entry.DeepClone().AsObject();
        item["properties"]!["depth"] = Described(Type("integer"), "How many levels below the walk's root the page is (the root is 0).");
        item["properties"]!["hasChildren"] = Described(Type("boolean"), "Whether the page has a child live in the locale that the reader sees (exact, whatever the depth asked for).");
        item["required"]!.AsArray().Add((JsonNode)"depth");
        item["required"]!.AsArray().Add((JsonNode)"hasChildren");
        var site = Object(("id", Type("string")), ("locales", Array(Type("string"))), ("defaultLocale", Type("string")),
            ("urlStrategy", new JsonObject { ["enum"] = new JsonArray("localePrefix", "localePrefixExceptDefault", "hostPerLocale", "singleLocale") }),
            ("origin", Described(Type("string", true), "Where the site is public in this environment (scheme, host and optional port, no trailing slash): Aronia:Sites:{site}:Origin, or with a host per locale the default locale's origin. Null when none is configured.")),
            ("origins", Described(new JsonObject { ["type"] = "object", ["additionalProperties"] = Type("string") }, "The origin per locale: with a host per locale each locale's own (Aronia:Sites:{site}:Locales:{locale}:Origin; a locale without one is left out), otherwise the site's origin for every locale; empty when there is none. Build a locale's absolute URLs from origins[locale].")),
            ("indexable", Described(Type("boolean"), "Whether search engines may index the site: Aronia:Sites:{site}:Indexable, by default true only in a production environment.")));
        var redirect = Object(("kind", new JsonObject { ["const"] = "redirect" }), ("location", Type("string")), ("status", Type("integer")));
        redirect["properties"]!["locale"] = Described(Type("string"), "When location is a path of the site: the locale it is a URL of (with a host per locale, put it on that locale's origin).");
        var gone = Object(("kind", new JsonObject { ["const"] = "gone" }), ("locale", Described(Type("string"), "The locale of the path.")));
        var route = Object(("site", Type("string")), ("locale", Type("string")), ("path", Type("string")));
        route["properties"]!["canonical"] = Described(Type("string"), "A fallback route served in the canonical mode: the path of the page the content is from, in canonicalLocale.");
        route["properties"]!["canonicalLocale"] = Described(Type("string"), "The locale canonical is a URL of (with a host per locale, put it on that locale's origin).");
        var resolvedEntry = Object(("kind", new JsonObject { ["const"] = "entry" }), ("entry", Ref("EntryItem")),
            ("route", route),
            ("breadcrumbs", Array(Ref("Stub"))));
        var withMeta = (JsonObject schema) =>
        {
            schema["properties"]!["meta"] = Meta();
            schema["required"]!.AsArray().Add((JsonNode)"meta");
            return schema;
        };
        var withTreeVersion = (JsonObject schema) =>
        {
            var meta = schema["properties"]!["meta"]!.AsObject();
            meta["properties"]!["treeVersion"] = Described(Type("string"),
                "Changes whenever the locale's tree may have changed (a page published, moved or reordered, made live or not live). Paging through, a change between pages means pages may have been skipped or repeated: start again.");
            meta["required"]!.AsArray().Add((JsonNode)"treeVersion");
            return schema;
        };
        return new JsonObject
        {
            ["Entry"] = withMeta(entry.DeepClone().AsObject()),
            // An entry inside a response (a list's item, a resolved entry): the response's meta is beside it, not in it.
            ["EntryItem"] = entry.DeepClone(),
            ["Stub"] = Object(("id", Type("string")), ("type", Type("string")), ("sys", Object(("title", Type("string", true)), ("url", Type("string", true)),
                ("locale", Described(Type("string", true), "The locale url is a URL of (with a host per locale, put it on that locale's origin); null without a URL."))))),
            ["TreeItem"] = item,
            ["Resolved"] = new JsonObject { ["oneOf"] = new JsonArray(withMeta(resolvedEntry), withMeta(redirect), withMeta(gone)), ["discriminator"] = new JsonObject { ["propertyName"] = "kind" } },
            ["Site"] = withMeta(site.DeepClone().AsObject()),
            ["SiteList"] = withMeta(Object(("items", Array(site)))),
            ["EntryList"] = withMeta(Object(("items", Array(Ref("EntryItem"))), ("next", Type("string", true)))),
            ["ValueCounts"] = withMeta(Object(("items", Array(Object(
                ("value", new JsonObject { ["oneOf"] = new JsonArray(Ref("Stub"), Type("string"), Type("number"), Type("boolean")) }), ("count", Type("integer"))))), ("more", Type("boolean")))),
            ["SearchHit"] = hit,
            ["SearchList"] = withMeta(SearchTotal(Object(("items", Array(Ref("SearchHit"))), ("next", Type("string", true))))),
            ["Tree"] = withTreeVersion(withMeta(Object(("items", Array(Ref("TreeItem"))), ("next", Type("string", true))))),
            ["RouteList"] = withMeta(Object(("items", Array(Object(("path", Type("string")), ("locale", Type("string")), ("id", Type("string")), ("type", Type("string")),
                ("lastModified", Type("string")), ("alternates", new JsonObject { ["type"] = "object", ["additionalProperties"] = Type("string") })))),
                ("next", Type("string", true)))),
            ["Feed"] = withMeta(Object(("items", Array(Object(("kind", new JsonObject { ["enum"] = new JsonArray("upsert", "remove") }), ("id", Type("string")), ("type", Type("string")),
                ("locale", Type("string")), ("at", Type("string"))))), ("next", Type("string")), ("more", Type("boolean")))),
            ["Batch"] = new JsonObject
            {
                ["type"] = "object",
                ["description"] = "Each sub-query's name holds what its endpoint returns (with its own meta) or its problem; meta.cacheTags is the union of their tags.",
                ["properties"] = new JsonObject { ["meta"] = Meta() },
                ["required"] = new JsonArray("meta"),
                ["additionalProperties"] = new JsonObject { ["type"] = "object" },
            },
            ["BatchRequest"] = new JsonObject
            {
                ["type"] = "object",
                ["description"] = "Up to 10 named sub-queries: { name: { kind: { parameters } } }, kind one of resolve, resolveUrl, entries, counts, entry, tree, singleton, routes, search, with the endpoint's parameters (where as JSON, sort as a string or a list).",
                ["maxProperties"] = 10,
                ["minProperties"] = 1,
                ["additionalProperties"] = new JsonObject
                {
                    ["type"] = "object", ["minProperties"] = 1, ["maxProperties"] = 1,
                    ["additionalProperties"] = new JsonObject { ["type"] = "object" },
                },
            },
            ["GraphQLRequest"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["documentId"] = Type("string", true),
                    ["query"] = Type("string", true),
                    ["operationName"] = Type("string", true),
                    ["variables"] = new JsonObject { ["type"] = new JsonArray("object", "null"), ["additionalProperties"] = true },
                    ["extensions"] = new JsonObject { ["type"] = new JsonArray("object", "null"), ["additionalProperties"] = true },
                },
                ["description"] = "A trusted document's id (documentId: sha256:<hex>, the SHA-256 of its text; or extensions.persistedQuery.sha256Hash), or an ad-hoc document (query).",
            },
            ["GraphQLResponse"] = new JsonObject
            {
                ["type"] = "object",
                ["description"] = "GraphQL's response: data (absent when nothing ran), errors (each with message, locations, path and extensions: code, reason, hint), extensions.cacheTags.",
                ["properties"] = new JsonObject
                {
                    ["data"] = new JsonObject { ["type"] = new JsonArray("object", "null"), ["additionalProperties"] = true },
                    ["errors"] = Array(new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["message"] = Type("string"),
                            ["locations"] = Array(Object(("line", Type("integer")), ("column", Type("integer")))),
                            ["path"] = Array(new JsonObject { ["type"] = new JsonArray("string", "integer") }),
                            ["extensions"] = new JsonObject { ["type"] = "object", ["additionalProperties"] = true },
                        },
                        ["required"] = new JsonArray("message"),
                    }),
                    ["extensions"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject { ["cacheTags"] = Array(Type("string")) },
                        ["additionalProperties"] = true,
                    },
                },
            },
            ["GraphQLSchema"] = new JsonObject { ["type"] = "string", ["description"] = "The schema as SDL (aronia.graphql)." },
            ["File"] = new JsonObject { ["type"] = "string", ["format"] = "binary" },
            ["EventStream"] = new JsonObject { ["type"] = "string", ["description"] = "text/event-stream: event ready | change (data { position }) | expired." },
            ["MediaPolicy"] = new JsonObject
            {
                ["type"] = "object",
                ["description"] = "Unsigned: widths (the srcset buckets), formats, dpr, presets (name, width, height, fit, formats), enlarge false. signed: the parameters, formats, fits, quality range and dpr a signature allows, and the algorithm.",
                ["required"] = new JsonArray("widths", "formats", "dpr", "enlarge", "defaultQuality", "maxDimension", "presets", "signed"),
                ["properties"] = new JsonObject
                {
                    ["widths"] = Array(Type("integer")),
                    ["formats"] = Array(Type("string")),
                    ["dpr"] = Array(Type("integer")),
                    ["enlarge"] = Type("boolean"),
                    ["defaultQuality"] = Type("integer"),
                    ["maxDimension"] = Type("integer"),
                    ["presets"] = Array(Object(("name", Type("string")), ("width", Type("integer", true)), ("height", Type("integer", true)), ("fit", Type("string")), ("formats", Array(Type("string"))))),
                    ["signed"] = new JsonObject { ["type"] = "object", ["additionalProperties"] = true },
                },
            },
            ["PreviewSession"] = Object(("kind", new JsonObject { ["const"] = "preview" }), ("site", Type("string")), ("changesets", Array(Type("string"))), ("shared", Type("boolean")),
                ("published", Type("boolean")),
                ("versions", new JsonObject
                {
                    ["oneOf"] = new JsonArray(Object(("changeset", Type("string")), ("side", new JsonObject { ["enum"] = new JsonArray("before", "after") })), new JsonObject { ["type"] = "null" }),
                    ["description"] = "A published changeset's version overlay the token reads (M24-B), or null.",
                }),
                ("cursor", new JsonObject { ["type"] = "string", ["description"] = "Which events of the token's stack there were at this check, for the stream's `since`." }),
                ("expiresAt", Type("string", true)), ("adminOrigin", Type("string", true))),
            ["Manifest"] = new JsonObject { ["type"] = "object", ["description"] = "The schema manifest (aronia.schema.json): types, fields, sites, presets, hash.", ["additionalProperties"] = true },
            ["Health"] = Object(("status", new JsonObject { ["enum"] = new JsonArray("ready", "schemaPending") }), ("schema", Type("string")), ("readSchema", Type("string"))),
            ["Problem"] = OpenApiDocument.ProblemSchema(),
        };
    }
}
