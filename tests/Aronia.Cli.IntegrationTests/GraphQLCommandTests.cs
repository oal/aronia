using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.Cli.IntegrationTests;

/// <summary>
/// GraphQL in the CLI (M9-B2): codegen's introspection is what the host's own introspection answers (in development), the
/// documents it extracts register with <c>aronia graphql register</c> and run by id, and <c>aronia graphql ls</c> lists them.
/// </summary>
public sealed class GraphQLCommandTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Introspection = """
        query IntrospectionQuery {
          __schema {
            queryType { name }
            types {
              kind name
              fields(includeDeprecated: true) { name args { name type { ...TypeRef } defaultValue } type { ...TypeRef } isDeprecated deprecationReason }
              inputFields { name type { ...TypeRef } defaultValue }
              interfaces { name }
              enumValues(includeDeprecated: true) { name isDeprecated deprecationReason }
              possibleTypes { name }
            }
          }
        }
        fragment TypeRef on __Type { kind name ofType { kind name ofType { kind name ofType { kind name ofType { kind name } } } } }
        """;

    /// <summary>A type reference as nested kind/name pairs, without the nulls the two sides may leave out.</summary>
    private static string Ref(JsonNode? type) => type is null ? "" : $"{type["kind"]}:{type["name"]}<{Ref(type["ofType"])}>";

    private static string Describe(JsonNode type)
    {
        var fields = (type["fields"]?.AsArray() ?? []).Select(f =>
            $"{f!["name"]}({string.Join(",", (f["args"]?.AsArray() ?? []).Select(a => $"{a!["name"]}:{Ref(a["type"])}={a["defaultValue"]}"))}):{Ref(f["type"])}{((bool?)f["isDeprecated"] == true ? $"@{f["deprecationReason"]}" : "")}");
        var inputs = (type["inputFields"]?.AsArray() ?? []).Select(f => $"{f!["name"]}:{Ref(f["type"])}={f["defaultValue"]}");
        var interfaces = (type["interfaces"]?.AsArray() ?? []).Select(i => (string?)i!["name"]);
        var values = (type["enumValues"]?.AsArray() ?? []).Select(v => $"{v!["name"]}{((bool?)v["isDeprecated"] == true ? "@" : "")}");
        var possible = (type["possibleTypes"]?.AsArray() ?? []).Select(p => (string?)p!["name"]).Order(StringComparer.Ordinal);
        return $"{type["kind"]} {type["name"]} [{string.Join(";", fields)}] [{string.Join(";", inputs)}] [{string.Join(",", interfaces)}] [{string.Join(",", values)}] [{string.Join(",", possible)}]";
    }

    /// <summary>The introspection constant in a generated module, as JSON.</summary>
    private static JsonNode ModuleIntrospection(string module)
    {
        var start = module.IndexOf("export const introspection = ", StringComparison.Ordinal) + "export const introspection = ".Length;
        var end = module.LastIndexOf(" as const;", StringComparison.Ordinal);
        return JsonNode.Parse(module[start..end])!;
    }

    [Fact]
    public async Task Codegen_writes_the_introspection_the_host_answers_and_trusted_documents_that_register_and_run()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        var manifest = Repo.PathOf("samples", "Example.Model", "aronia.schema.json").Replace("\\", "/", StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(cli.Home, "aronia.json"), $$"""
            {
              "environments": { "local": { "url": "http://localhost" } },
              "codegen": { "output": "web/src/aronia.gen.ts", "graphql": { "documents": ["web/src/**/*.{ts,tsx}"] } }
            }
            """);
        Directory.CreateDirectory(Path.Combine(cli.Home, "web", "src"));
        File.WriteAllText(Path.Combine(cli.Home, "web", "src", "queries.ts"), """
            import { graphql } from "./graphql";
            export const AuthorName = graphql(`fragment AuthorName on Author { name }`);
            export const Authors = graphql(`
              query Authors($first: Int, $site: String) { authors(first: $first, site: $site) { nodes { ...AuthorName } } }
            `, [AuthorName]);
            """);

        var generated = (await cli.RunAsync("codegen", "--manifest", manifest)).Ok();
        var graphql = generated.Data!["graphql"]!;
        Assert.Equal("Authors", (string?)graphql["operations"]![0]!["operation"]);
        var id = (string)graphql["operations"]![0]!["id"]!;
        var module = File.ReadAllText(Path.Combine(cli.Home, "web", "src", "aronia.introspection.gen.ts"));
        Assert.Contains("export const documents", File.ReadAllText(Path.Combine(cli.Home, "web", "src", "aronia.documents.gen.ts")), StringComparison.Ordinal);
        (await cli.RunAsync("codegen", "--manifest", manifest, "--check")).Ok();

        // The introspection codegen wrote is what the host's (development) introspection answers, type for type.
        using var response = await host.Query.PostAsync("graphql", new StringContent(new JsonObject { ["query"] = Introspection }.ToJsonString(), System.Text.Encoding.UTF8, "application/json"), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var answered = JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!;
        Assert.True(answered["errors"] is null, answered.ToJsonString());
        var hostTypes = answered["data"]!["__schema"]!["types"]!.AsArray().Select(t => t!).Where(t => !((string)t["name"]!).StartsWith("__", StringComparison.Ordinal))
            .ToDictionary(t => (string)t["name"]!, Describe);
        var cliTypes = ModuleIntrospection(module)["__schema"]!["types"]!.AsArray().Select(t => t!).ToDictionary(t => (string)t["name"]!, Describe);
        Assert.Equal(hostTypes.Keys.Order(StringComparer.Ordinal), cliTypes.Keys.Order(StringComparer.Ordinal));
        foreach (var (name, described) in hostTypes)
        {
            Assert.Equal(described, cliTypes[name]);
        }

        // Registered, the document runs by id; registering again changes nothing; ls lists it, valid.
        await cli.LoginAsync();
        var dry = (await cli.RunAsync("graphql", "register", "--dry-run")).Ok();
        Assert.Equal(1, (int)dry.Data!["created"]!);
        var registered = (await cli.RunAsync("graphql", "register")).Ok();
        Assert.Equal(1, (int)registered.Data!["created"]!);
        Assert.Equal(0, (int)(await cli.RunAsync("graphql", "register")).Ok().Data!["created"]!);
        var listed = (await cli.RunAsync("graphql", "ls")).Ok();
        Assert.Equal(id, (string?)listed.Data!["items"]![0]!["id"]);
        Assert.True((bool)listed.Data["items"]![0]!["valid"]!);
        using var run = await host.Query.GetAsync($"graphql?id={id}&variables={Uri.EscapeDataString("{\"first\":1,\"site\":\"main\"}")}", Ct);
        Assert.Equal(HttpStatusCode.OK, run.StatusCode);
        var ran = JsonNode.Parse(await run.Content.ReadAsStringAsync(Ct))!;
        Assert.True(ran["errors"] is null, ran.ToJsonString());

        // A manifest whose id isn't its text's hash is refused before anything is sent.
        var tampered = Path.Combine(cli.Home, "tampered.json");
        File.WriteAllText(tampered, $$"""{ "{{id}}": "query Authors { authors { nodes { name } } }" }""");
        Assert.Equal("badManifest", (string?)(await cli.RunAsync("graphql", "register", tampered)).Problem["reason"]);
    }
}
