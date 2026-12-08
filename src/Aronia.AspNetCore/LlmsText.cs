using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Aronia.Operations;
using Aronia.Problems;
using Aronia.Schema;

namespace Aronia.AspNetCore;

/// <summary>
/// <c>/llms.txt</c> and <c>/llms-full.txt</c> (docs/spec/08-agents.md#skills-and-agent-documentation): the APIs, the refs,
/// the error contract, the CLI's main commands and the model, generated from the operation catalog and the running
/// schema; the full text adds each operation's input schema and every problem reason with its hint. Public, like the
/// Query API's schema: they describe the API, not content.
/// </summary>
internal static class LlmsText
{
    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("llms.txt", (HttpContext context) => AuthoringEndpoints.Run(context, () => WriteAsync(context, full: false)))
            .RequireRateLimit(Aronia.RateLimits.RateLimitPolicies.Query);
        endpoints.MapGet("llms-full.txt", (HttpContext context) => AuthoringEndpoints.Run(context, () => WriteAsync(context, full: true)))
            .RequireRateLimit(Aronia.RateLimits.RateLimitPolicies.Query);
    }

    private static async Task WriteAsync(HttpContext context, bool full)
    {
        var services = context.RequestServices;
        var text = Build(services.GetRequiredService<OperationCatalog>(), services.GetRequiredService<SchemaRegistry>().Schema,
            services.GetRequiredService<IOptions<AroniaHostOptions>>().Value.EnvironmentKind.ToString().ToLowerInvariant(), full);
        context.Response.ContentType = "text/plain; charset=utf-8";
        context.Response.Headers.CacheControl = "public, max-age=300";
        await context.Response.WriteAsync(text, context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>The text, deterministic for a catalog and a schema.</summary>
    public static string Build(OperationCatalog catalog, ContentSchema schema, string environment, bool full)
    {
        var text = new StringBuilder();
        text.Append($"# Aronia ({environment})\n\n");
        text.Append("> A headless CMS. Front ends read published content through the Query API; every change goes through an operation of the Authoring API, ");
        text.Append("which the aronia CLI and the MCP servers wrap. Rules are enforced by the host for every client.\n\n");
        text.Append("## APIs\n\n");
        text.Append($"- Query API: `{QueryEndpoints.BasePath}` (OpenAPI at `{QueryEndpoints.BasePath}/openapi.json`, the schema manifest at `{QueryEndpoints.BasePath}/schema`). Public entries need no token; read tokens (`arr_`) and preview tokens (`arp_`) go in `Authorization: Bearer`.\n");
        text.Append($"- Authoring API: `{AuthoringEndpoints.BasePath}` (OpenAPI at `{AuthoringEndpoints.BasePath}/openapi.json`, the catalog at `{AuthoringEndpoints.BasePath}/operations`). Personal access tokens (`aru_`) in `Authorization: Bearer`. ");
        text.Append("Writes take `?dryRun=true` (or `Aronia-Dry-Run: true`); publishing and destructive operations may need the dry run's `Aronia-Confirm-Token`; `Idempotency-Key` makes a retry safe; long-running operations answer 202 with a run to poll.\n\n");
        text.Append("## Refs\n\nEntries are addressed by id (a UUID); `id@version` reads a published version and `id:locale` a locale. Components are addressed by key, never by position. Write targets: the shared draft, a changeset (`changeset`), or `target: \"shared\"`; an agent's untargeted writes go to its per-client changeset.\n\n");
        text.Append("## Errors\n\nProblems are `application/problem+json` with `code`, `reason`, `detail`, `hint`, `fix` (`{ operation, input }`) and `errors` (pointers). Codes: ");
        text.Append("usage (400), unauthenticated (401), refused (403), not_found (404), conflict (409), validation (422), needs_confirmation (428), rate_limited (429), unavailable (503), internal (500). ");
        text.Append("A refusal is final: report its reason and hint; don't reach the same result another way.\n\n");
        text.Append("## CLI\n\n");
        text.Append("- `aronia login --env local` signs in (the local developer identity in development; `--token` elsewhere).\n");
        text.Append("- `aronia find <type> --q <text>`, `aronia get <id>`, `aronia set <id> field=value`, `aronia create <type> field=value`.\n");
        text.Append("- `aronia cs new <title>`, `aronia cs diff <id>`, `aronia cs preview <id>`, `aronia cs publish <id>` (exit code 6 with a `--confirm` fix until confirmed).\n");
        text.Append("- `aronia apply <plan>`, `aronia export -o <dir>`, `aronia seed`, `aronia schema status`, `aronia codegen`, `aronia doctor`.\n");
        text.Append("- `aronia ops` and `aronia op <name> --input <json>` reach every operation; `aronia mcp` serves MCP over stdio.\n\n");
        text.Append("## Model\n\n");
        text.Append($"Sites: {string.Join("; ", schema.Sites.Select(s => $"`{s.Id}` ({string.Join(", ", s.Locales)})"))}.\n\n");
        foreach (var type in schema.Types.Where(t => t.CanBeEntry && !t.Retired).OrderBy(t => t.Key, StringComparer.Ordinal))
        {
            text.Append($"- `{type.Key}`{(type.IsPage ? " (page)" : "")}: {string.Join(", ", type.Fields.Where(f => !f.Retired).Select(f => $"{f.Key} ({JsonNamingPolicy.CamelCase.ConvertName(f.Kind.ToString())})"))}\n");
        }
        text.Append("\n## Operations\n\n");
        foreach (var operation in catalog.Operations.OrderBy(o => o.Name, StringComparer.Ordinal))
        {
            var m = operation.Metadata;
            text.Append($"- `{operation.Name}` ({JsonNamingPolicy.CamelCase.ConvertName(m.Effect.ToString())}");
            if (operation.Http is { } http)
            {
                text.Append($", `{http.Method} {AuthoringEndpoints.BasePath}/{http.Path}`");
            }
            text.Append($"): {m.Summary}\n");
            if (full)
            {
                text.Append($"  - input: `{catalog.InputSchema(operation).GetRawText()}`\n");
                foreach (var example in m.Examples)
                {
                    text.Append($"  - example ({example.Summary}): `{example.Input}`\n");
                }
            }
        }
        if (full)
        {
            text.Append("\n## Problem reasons\n\n");
            foreach (var reason in ReasonCatalog.All.OrderBy(r => r.Code, StringComparer.Ordinal).ThenBy(r => r.Reason, StringComparer.Ordinal))
            {
                text.Append($"- `{reason.Code}/{reason.Reason}`: {reason.Description} Hint: {reason.Hint}\n");
            }
        }
        return text.ToString();
    }
}
