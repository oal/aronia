using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Identity;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Tokens;
using Aronia.Problems;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.Statistics;

namespace Aronia.IntegrationTests;

/// <summary>
/// The authorization matrix (docs/spec/09-security.md#authorization): every operation in the catalog, built from the
/// catalog so a new operation is covered without touching this file, called over HTTP with its first example as input
/// by every kind of credential, on a host outside development. The expected outcome is computed here from the spec's
/// rules (scope, the scope's permission, declared and input-implied permissions, grants ∩ scopes), independently of the
/// executor's policy, and compared with what the host answered.
/// </summary>
public sealed partial class AuthorizationMatrixTests
{
    private const string Admin = "admin@example.com";
    private const string Editor = "editor@example.com";
    private const string Viewer = "viewer@example.com";
    private const string DocsAdmin = "docs-admin@example.com";
    private const string Tagger = "tagger@example.com";
    private const string Split = "split@example.com";
    private const string FormsReader = "forms-reader@example.com";

    /// <summary>The built-in roles as 09 lists them (not read from the core, so the test checks the core against the spec).</summary>
    private static readonly Dictionary<string, string[]> Roles = new(StringComparer.Ordinal)
    {
        ["admin"] = ["*"],
        ["editor"] = ["content.read", "content.write", "content.publish", "content.delete", "content.visibility", "changesets.approve", "assets.upload", "assistant.use", "statistics.read"],
        ["viewer"] = ["content.read", "statistics.read"],
        ["formsReader"] = ["content.read", "forms.readSubmissions"],
    };

    private static readonly HashSet<string> BuiltIn = new(StringComparer.Ordinal)
    {
        "content.read", "content.write", "content.publish", "content.delete", "content.visibility", "changesets.approve", "assets.upload", "schema.apply",
        "users.manage", "roles.manage", "settings.manage", "webhooks.manage", "jobs.run", "handlers.manage", "tokens.manage", "audit.read",
        "graphql.register", "sync.readPersonalData", "content.backdate", "assistant.use", "statistics.read", "forms.readSubmissions",
    };

    /// <summary>
    /// The content permissions a limited grant gives (09, grant limits): everything else is the platform's, which a grant
    /// with limits never carries.
    /// </summary>
    private static readonly HashSet<string> Platform = new(StringComparer.Ordinal)
    {
        "schema.apply", "users.manage", "roles.manage", "settings.manage", "webhooks.manage", "jobs.run", "handlers.manage", "tokens.manage",
        "audit.read", "graphql.register", "sync.readPersonalData",
    };

    /// <summary>Permissions <c>*</c> doesn't stand for (09: <c>sync.readPersonalData</c>, <c>content.backdate</c>, <c>forms.readSubmissions</c>).</summary>
    private static readonly HashSet<string> ExplicitOnly = new(StringComparer.Ordinal) { "sync.readPersonalData", "content.backdate", "forms.readSubmissions" };

    /// <summary>The scopes that only send: a token with nothing else is refused every operation (09).</summary>
    private static readonly HashSet<string> SendOnly = new(StringComparer.Ordinal) { "statistics:collect", "forms:submit" };

    /// <summary>The statistics that aren't about an entry: a grant limited to some of a site's types can't read them.</summary>
    private static readonly HashSet<string> WholeSite = new(StringComparer.Ordinal)
    {
        "statistics.site", "statistics.searches", "statistics.missing", "statistics.referrers", "statistics.bots", "statistics.dismiss",
    };

    private enum Kind { Anonymous, ReadToken, PreviewToken, LocalDeveloper, User }

    /// <param name="Limited">The role is granted with limits (09, grant limits): only its content permissions count, and a
    /// call the policy lets through may still be refused for the entries it touches.</param>
    private sealed record Credential(string Label, Kind Kind, string? Token, string Role = "", string[]? Scopes = null, bool Limited = false);

    private abstract record Outcome;

    private sealed record Allowed : Outcome;

    private sealed record Problem(HttpStatusCode Status, string Code, string Reason) : Outcome;

    private static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms
            .AddSite<MainSite>().AddSite<DocsSite>()
            .AddOperations(TestModuleOperations.Descriptors, TestModuleOperations.AddHandlers, TestModuleJsonContext.Default)
            .AddStatistics()
            .AddIdentity(),
            configuration: new Dictionary<string, string?>
            {
                // Outside development: the development token is off and the local developer's credentials sign in to nothing.
                ["Aronia:Environment"] = "staging",
                // The pages the sync.push calls send come from the fixtures' development host.
                ["Aronia:Sync:PushFrom:0"] = "development",
                ["Aronia:Authoring:DevelopmentToken"] = null,
                ["Aronia:Identity:Issuer"] = "https://cms.example.com",
                // The matrix sends a thousand anonymous requests from one address; limits have tests of their own.
                ["Aronia:RateLimits:Enabled"] = "false",
                [$"Aronia:Access:Grants:{Admin}:Roles:0"] = "admin",
                [$"Aronia:Access:Grants:{Editor}:Roles:0"] = "editor",
                [$"Aronia:Access:Grants:{Viewer}:Roles:0"] = "viewer",
                ["Aronia:Access:Roles:seoEditor:0"] = "content.read",
                ["Aronia:Access:Roles:seoEditor:1"] = "content.write",
                ["Aronia:Access:Roles:seoEditor:2"] = "SeoPermission",
                ["Aronia:Access:Roles:formsReader:0"] = "content.read",
                ["Aronia:Access:Roles:formsReader:1"] = "forms.readSubmissions",
                ["Aronia:Access:Grants:seo@example.com:Roles:0"] = "seoEditor",
                [$"Aronia:Access:Grants:{FormsReader}:Roles:0"] = "formsReader",
                // Grant limits (M21): an admin limited to the docs site, an editor limited to tags.
                [$"Aronia:Access:Grants:{DocsAdmin}:Roles:0"] = "admin",
                [$"Aronia:Access:Grants:{DocsAdmin}:Site"] = "docs",
                [$"Aronia:Access:Grants:{Tagger}:Roles:0"] = "editor",
                [$"Aronia:Access:Grants:{Tagger}:Types:0"] = "tag",
                // Reads every site, changes content in main alone.
                ["Aronia:Access:Grants:splitViewer:User"] = Split,
                ["Aronia:Access:Grants:splitViewer:Roles:0"] = "viewer",
                ["Aronia:Access:Grants:splitEditor:User"] = Split,
                ["Aronia:Access:Grants:splitEditor:Roles:0"] = "editor",
                ["Aronia:Access:Grants:splitEditor:Site"] = "main",
            });

    private static HttpClient Client(AroniaTestHost host, string? token) => host.CreateAuthoringClient(token);

    private static async Task<IReadOnlyList<Credential>> CredentialsAsync(AroniaTestHost host)
    {
        var ct = TestContext.Current.CancellationToken;
        string[] content = ["content:read", "content:write", "content:publish", "content:delete", "schema:apply"];
        var admin = await host.Services.IssueUserTokenAsync(Admin, "Admin", ["admin"], ct);
        var adminRead = await host.Services.IssueUserTokenAsync(Admin, "Admin, reading", ["content:read"], ct);
        var editor = await host.Services.IssueUserTokenAsync(Editor, "Editor", content, ct);
        // A role lacking almost everything, with a token whose scope covers everything: the permission check decides.
        var viewer = await host.Services.IssueUserTokenAsync(Viewer, "Viewer", ["admin"], ct);
        var docsAdmin = await host.Services.IssueUserTokenAsync(DocsAdmin, "Docs admin", ["admin"], ct);
        var tagger = await host.Services.IssueUserTokenAsync(Tagger, "Tagger", content, ct);
        var formsReader = await host.Services.IssueUserTokenAsync(FormsReader, "Forms reader", ["content:read", "forms:read"], ct);
        var formsScopeAdmin = await host.Services.IssueUserTokenAsync(Admin, "Admin with forms:read", ["content:read", "forms:read"], ct);
        // A send-only actor can't mint tokens itself (it runs no operation), so an administrator mints them for it.
        var adminFor = Actor.ForUser(Admin, host.Services.GetRequiredService<AccessOptions>(), ["admin"]);
        var formsSubmit = (await host.Executor.ExecuteAsync(new CreateToken { Name = "Forms submit", Scopes = ["forms:submit"] }, new ExecutionOptions(adminFor), ct)).Secret!;
        var bothSenders = (await host.Executor.ExecuteAsync(new CreateToken { Name = "Forms and statistics", Scopes = ["forms:submit", "statistics:collect"] }, new ExecutionOptions(adminFor), ct)).Secret!;

        using var adminClient = Client(host, admin);
        var read = (string)(await adminClient.PostJson("tokens", new JsonObject { ["kind"] = "read", ["name"] = "Front end", ["site"] = "main" }))
            .Expect(HttpStatusCode.Created).Json["secret"]!;
        var preview = (string)(await adminClient.PostJson("preview-tokens", new JsonObject { ["site"] = "main", ["shared"] = true }))
            .Expect(HttpStatusCode.Created).Json["secret"]!;
        // Made by the local developer straight through the executor (setup works); its token signs in to nothing here.
        var local = (await host.ExecuteAsync(new CreateToken { Name = "aronia login", Scopes = ["content:read", "admin"] })).Secret;

        return
        [
            new("anonymous", Kind.Anonymous, null),
            new("read token", Kind.ReadToken, read),
            new("preview token", Kind.PreviewToken, preview),
            new("local developer outside development", Kind.LocalDeveloper, local),
            new("content:read token (admin user)", Kind.User, adminRead, "admin", ["content:read"]),
            new("editor (content scopes)", Kind.User, editor, "editor", content),
            new("viewer (admin scope)", Kind.User, viewer, "viewer", ["admin"]),
            new("admin", Kind.User, admin, "admin", ["admin"]),
            new("admin limited to the docs site", Kind.User, docsAdmin, "admin", ["admin"], Limited: true),
            new("editor limited to tags", Kind.User, tagger, "editor", content, Limited: true),
            new("forms reader (role names forms.readSubmissions)", Kind.User, formsReader, "formsReader", ["content:read", "forms:read"]),
            new("administrator with forms:read but not the permission", Kind.User, formsScopeAdmin, "admin", ["content:read", "forms:read"]),
            new("forms:submit token", Kind.User, formsSubmit, "admin", ["forms:submit"]),
            new("forms:submit and statistics:collect token", Kind.User, bothSenders, "admin", ["forms:submit", "statistics:collect"]),
        ];
    }

    /// <summary>09's scope check: the token carries the operation's scope, or <c>admin</c>.</summary>
    private static bool HasScope(string[] scopes, string scope) => scope.Length == 0 || scopes.Contains(scope) || scopes.Contains("admin");

    /// <summary>09's scope-to-permission mapping.</summary>
    private static bool ScopeCovers(string[] scopes, string permission) =>
        scopes.Contains("admin") || permission switch
        {
            "content.read" or "sync.readPersonalData" or "statistics.read" => scopes.Contains("content:read"),
            "content.write" or "assets.upload" or "content.visibility" or "content.backdate" or "assistant.use" => scopes.Contains("content:write"),
            "forms.readSubmissions" => scopes.Contains("forms:read"),
            "content.publish" => scopes.Contains("content:publish"),
            "content.delete" => scopes.Contains("content:delete"),
            "schema.apply" => scopes.Contains("schema:apply"),
            _ when BuiltIn.Contains(permission) => false,
            _ => scopes.Contains("content:write"), // a field permission narrows content.write
        };

    private static bool Granted(string role, string permission)
    {
        var permissions = Roles[role];
        return permissions.Contains(permission) || (permissions.Contains("*") && !ExplicitOnly.Contains(permission));
    }

    private static string? ScopePermission(string scope) => scope switch
    {
        "content:read" => "content.read",
        "content:write" => "content.write",
        "content:publish" => "content.publish",
        "content:delete" => "content.delete",
        "schema:apply" => "schema.apply",
        "forms:read" => "forms.readSubmissions",
        _ => null,
    };

    private static Outcome Expected(Credential credential, OperationDescriptor operation, object input)
    {
        switch (credential.Kind)
        {
            case Kind.Anonymous:
                return new Problem(HttpStatusCode.Unauthorized, "unauthenticated", "missingToken");
            case Kind.ReadToken or Kind.PreviewToken or Kind.LocalDeveloper:
                return new Problem(HttpStatusCode.Unauthorized, "unauthenticated", "invalidToken");
        }
        var m = operation.Metadata;
        if (credential.Scopes is { Length: > 0 } && credential.Scopes.All(SendOnly.Contains))
        {
            return new Problem(HttpStatusCode.Forbidden, "refused", "missingScope");
        }
        if (!HasScope(credential.Scopes!, m.Scope))
        {
            return new Problem(HttpStatusCode.Forbidden, "refused", "missingScope");
        }
        IEnumerable<string> needed = [.. ScopePermission(m.Scope) is { } p ? [p] : Array.Empty<string>(), .. m.Permissions,
            .. input is IRequiresPermissions r ? r.RequiredPermissions : [],
            // 09: a token can't mint tokens unless it has tokens.manage (every credential here is a token).
            .. operation.Name == "tokens.create" ? ["tokens.manage"] : Array.Empty<string>()];
        return needed.All(p => Granted(credential.Role, p) && ScopeCovers(credential.Scopes!, p) && !(credential.Limited && Platform.Contains(p)))
            ? new Allowed()
            : new Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
    }

    /// <summary>Refusals a handler may give once the policy let the call through: rules, not the policy (09).</summary>
    private static readonly HashSet<string> RuleRefusals = new(StringComparer.Ordinal)
    {
        "environmentPolicy", "approvalRequired", "personRequired", "stepUpRequired", "authorCannotApprove", "serviceClient",
        "publishingDisabled", "destructiveNotAllowed", "localIdentityNotAllowed", "ownUser", "draftLeased", "userRequired",
    };

    [Fact]
    public async Task Every_operation_answers_every_kind_of_credential_as_its_scope_and_permissions_say()
    {
        await using var host = await StartAsync();
        var catalog = host.Services.GetRequiredService<OperationCatalog>();
        var executor = host.Executor;
        var credentials = await CredentialsAsync(host);
        var failures = new List<string>();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var operation in catalog.Operations.OrderBy(o => o.Name, StringComparer.Ordinal))
        {
            var http = operation.Http!;
            var example = JsonNode.Parse(operation.Metadata.Examples[0].Input)!.AsObject();
            var input = executor.BindInput(operation, (JsonObject)example.DeepClone());
            var (path, body, query) = Request(http, example);
            foreach (var credential in credentials)
            {
                var expected = Expected(credential, operation, input);
                using var client = Client(host, credential.Token);
                // Writes run as dry runs; a refusal is checked on the real call too (it must be refused before anything runs).
                var calls = operation.Metadata.DryRunnable
                    ? expected is Allowed ? [true] : new[] { true, false }
                    : [false];
                foreach (var dryRun in calls)
                {
                    var url = path + Join(query, dryRun ? "dryRun=true" : null);
                    var reply = http.Method == "GET"
                        ? await client.GetJson(url)
                        : await client.SendJsonAsync(new HttpMethod(http.Method), url, body.DeepClone());
                    var label = $"{operation.Name} as {credential.Label}{(dryRun ? " (dry run)" : "")}";
                    var problem = CheckShape(reply, label, failures);
                    var actual = problem is null ? (Outcome)new Allowed() : problem;
                    counts[$"{(expected is Allowed ? "allowed" : "refused")}"] = counts.GetValueOrDefault(expected is Allowed ? "allowed" : "refused") + 1;
                    // Numbers about a whole site need the permission on all of it (docs/spec/09-security.md#statistics).
                    if (credential.Label == "editor limited to tags" && WholeSite.Contains(operation.Name) && expected is Allowed)
                    {
                        expected = new Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
                    }
                    // The change feed is every site's content, so a site limit on reading refuses it whole (docs/spec/09-security.md#grant-limits-m21).
                    if (credential.Label == "admin limited to the docs site" && operation.Name == "sync.changes" && expected is Allowed)
                    {
                        expected = new Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
                    }
                    // A limited grant may refuse a call the policy lets through for the entries it touches: the refusal names them, or
                    // for a create in a site no grant reaches, the site.
                    if (credential.Limited && expected is Allowed && actual is Problem { Reason: "missingPermission" } &&
                        reply.Body?["errors"]?.AsArray().All(e => ((string?)e?["pointer"])?.StartsWith("/entries/", StringComparison.Ordinal) == true ||
                            (operation.Name == "entries.create" && (string?)e?["pointer"] == "/site")) == true &&
                        reply.Body?["errors"]?.AsArray().Count > 0)
                    {
                        counts["limited"] = counts.GetValueOrDefault("limited") + 1;
                        continue;
                    }
                    switch (expected)
                    {
                        case Problem refusal when actual != refusal:
                            failures.Add($"{label}: expected {(int)refusal.Status} {refusal.Code}/{refusal.Reason}, got {(int)reply.Status} {Describe(reply)}");
                            break;
                        case Allowed when actual is Problem p && (p.Status is HttpStatusCode.Unauthorized ||
                                                                  p.Reason is "missingScope" or "missingPermission" ||
                                                                  (p.Code == "refused" && !RuleRefusals.Contains(p.Reason)) ||
                                                                  (p.Code == "internal")):
                            failures.Add($"{label}: the policy allows it, but it answered {(int)reply.Status} {Describe(reply)}");
                            break;
                    }
                }
            }
        }
        Assert.True(failures.Count == 0, $"{failures.Count} mismatches ({counts.GetValueOrDefault("allowed")} allowed and {counts.GetValueOrDefault("refused")} refused calls):\n" + string.Join("\n", failures));
    }

    /// <summary>
    /// Content operations a limited grant doesn't refuse for the entries they touch: a changeset's own title, and asking for
    /// its review, change no entry, and one made or renamed may come to hold entries of any grant (09, grant limits).
    /// </summary>
    private static readonly HashSet<string> Unplaced = new(StringComparer.Ordinal)
    {
        "changesets.create", "changesets.update", "changesets.requestReview",
        // Gives up a lease of the caller's own, which only someone who may write there took.
        "drafts.releaseLease",
        // Their fixtures are refused for something else first (no conflict to resolve, no person); a resolution is a draft
        // write like any other, and GrantLimitTests approves.
        "drafts.resolveConflicts", "changesets.approve",
    };

    [Fact]
    public async Task Every_operation_that_changes_an_entry_is_refused_where_a_limited_grant_leaves_it_out()
    {
        // The matrix above calls each operation with its example, whose entries don't exist; here they do, and the grant
        // (an editor of tags) covers none of them.
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().AddIdentity(),
            configuration: new Dictionary<string, string?>
            {
                [$"Aronia:Access:Grants:{Tagger}:Roles:0"] = "editor",
                [$"Aronia:Access:Grants:{Tagger}:Types:0"] = "tag",
            });
        using var tagger = Client(host, await host.Services.IssueUserTokenAsync(Tagger, "Tagger", ["admin"], TestContext.Current.CancellationToken));
        var catalog = host.Services.GetRequiredService<OperationCatalog>().Operations.ToDictionary(o => o.Name, StringComparer.Ordinal);
        await using var fixtures = await WriteFixtures.CreateAsync(host);
        var failures = new List<string>();
        foreach (var (name, setup) in fixtures.Cases.Where(c => c.Operation.Split('.')[0] is "entries" or "drafts" or "changesets" or "components" && !Unplaced.Contains(c.Operation)))
        {
            var (path, body) = await setup();
            foreach (var query in new[] { "?dryRun=true", "" })
            {
                var reply = await tagger.SendJsonAsync(new HttpMethod(catalog[name].Http!.Method), path + query, body?.DeepClone() ?? new JsonObject());
                if (reply.Status != HttpStatusCode.Forbidden || (string?)reply.Body?["reason"] != "missingPermission")
                {
                    failures.Add($"{name}{query}: {(int)reply.Status} {Describe(reply)}");
                }
            }
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Fact]
    public async Task Every_operation_needs_a_permission_so_a_user_without_a_grant_can_run_none()
    {
        await using var host = await StartAsync();
        var catalog = host.Services.GetRequiredService<OperationCatalog>();
        // An operation with the admin scope and no declared permission needs nothing but the scope, which any user may put
        // on their own token (or a session token carries): a user with no role at all could run it. events.types is the
        // public documentation of the event types, so the admin scope alone is on purpose.
        var unguarded = catalog.Operations.Where(o => o.Metadata.RequiredPermissions.Count == 0 && o.Name != "events.types").Select(o => o.Name).Order().ToList();
        Assert.True(unguarded.Count == 0, "Operations that need no permission: " + string.Join(", ", unguarded));
    }

    [Fact]
    public async Task A_field_permission_holds_for_dry_runs_and_real_calls_and_for_every_role_but_the_ones_naming_it()
    {
        await using var host = await StartAsync();
        var ct = TestContext.Current.CancellationToken;
        string[] write = ["content:read", "content:write"];
        var admin = await host.Services.IssueUserTokenAsync(Admin, "Admin", ["admin"], ct);
        var editor = await host.Services.IssueUserTokenAsync(Editor, "Editor", ["admin"], ct);
        var seo = await host.Services.IssueUserTokenAsync("seo@example.com", "SEO", write, ct);
        using var adminClient = Client(host, admin);
        var author = (string)(await adminClient.PostJson("entries", Entries.Author("Kari"))).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        var article = (string)(await adminClient.PostJson("entries", Entries.Article("home", "Home", author))).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        var seoPatch = new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["seo.title"] = "Search title" } };

        using var editorClient = Client(host, editor);
        // The editor role has content.write but not SeoPermission: refused, as a dry run and for real, through every write
        // that can carry the field.
        (await editorClient.PatchJson($"entries/{article}?dryRun=true", seoPatch)).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await editorClient.PatchJson($"entries/{article}", seoPatch)).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        var view = (await editorClient.GetJson($"entries/{article}?locale=en")).Expect(HttpStatusCode.OK).Json;
        var fields = (JsonObject)view["fields"]!.DeepClone();
        foreach (var invariant in new[] { "publishedOn", "author", "tags", "related", "slug" })
        {
            fields.Remove(invariant);
        }
        fields["seo"] = new JsonObject { ["title"] = "Sneaked in" };
        (await editorClient.PutJson($"entries/{article}/parts/en?dryRun=true", new JsonObject { ["fields"] = fields.DeepClone(), ["baseRevision"] = (long)view["sys"]!["revision"]! }))
            .Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        var created = Entries.Article("other", "Other", author, extra: new JsonObject { ["seo"] = new JsonObject { ["title"] = "At birth" } });
        (await editorClient.PostJson("entries?dryRun=true", created)).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await editorClient.PostJson("entries", created)).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        // Other fields are fine.
        (await editorClient.PatchJson($"entries/{article}?dryRun=true", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = "Edited" } }))
            .Expect(HttpStatusCode.OK);

        // A role naming the permission, and the admin role (every field permission with content:write or admin).
        using var seoClient = Client(host, seo);
        (await seoClient.PatchJson($"entries/{article}?dryRun=true", seoPatch)).Expect(HttpStatusCode.OK);
        (await adminClient.PatchJson($"entries/{article}?dryRun=true", seoPatch)).Expect(HttpStatusCode.OK);
        var stored = (await adminClient.GetJson($"entries/{article}?locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.NotEqual("Sneaked in", (string?)stored["fields"]!["seo"]?["title"]);
        Assert.NotEqual("Search title", (string?)stored["fields"]!["seo"]?["title"]);
    }

    private static (string Path, JsonObject Body, string Query) Request(HttpEndpointMetadata http, JsonObject example)
    {
        var body = (JsonObject)example.DeepClone();
        var path = RouteParameter().Replace(http.Path, m => body[m.Groups[1].Value]?.ToString() ?? Guid.NewGuid().ToString());
        foreach (var name in RouteParameter().Matches(http.Path).Select(m => m.Groups[1].Value))
        {
            body.Remove(name);
        }
        var query = http.Method == "GET"
            ? string.Join("&", body.Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : p.Value?.ToJsonString() ?? "")}"))
            : "";
        return (path, http.Method == "GET" ? [] : body, query);
    }

    private static string Join(string query, string? extra) =>
        (query, extra) switch
        {
            ("", null) => "",
            ("", _) => "?" + extra,
            (_, null) => "?" + query,
            _ => $"?{query}&{extra}",
        };

    /// <summary>Every answer is a result or a typed problem: never a 5xx, always problem+json with a documented reason.</summary>
    private static Problem? CheckShape(Reply reply, string label, List<string> failures)
    {
        var status = (int)reply.Status;
        // A typed 503 (an email sender or a provider that isn't configured) is an answer; any other 5xx is a failure.
        if (status >= 500 && !(status == 503 && reply.Body is JsonObject u && (string?)u["code"] == "unavailable" &&
                               ReasonCatalog.Find("unavailable", (string?)u["reason"] ?? "") is not null))
        {
            failures.Add($"{label}: answered {status} {reply.Body?.ToJsonString()}");
            return new Problem(reply.Status, "internal", "");
        }
        if (status < 400)
        {
            return null;
        }
        if (reply.Response.Content.Headers.ContentType?.MediaType != "application/problem+json" || reply.Body is not JsonObject json)
        {
            failures.Add($"{label}: answered {status} without problem+json");
            return new Problem(reply.Status, "", "");
        }
        var code = (string?)json["code"] ?? "";
        var reason = (string?)json["reason"] ?? "";
        if (ReasonCatalog.Find(code, reason) is null)
        {
            failures.Add($"{label}: answered with the undocumented reason {code}/{reason}");
        }
        if ((string?)json["type"] != $"urn:aronia:problem:{code}")
        {
            failures.Add($"{label}: the problem's type is {(string?)json["type"]}");
        }
        foreach (var secret in new[] { "aru_", "ars_", "arr_", "arp_" })
        {
            if (reply.Body.ToJsonString().Contains(secret, StringComparison.Ordinal))
            {
                failures.Add($"{label}: the problem echoes a token ({secret}…)");
            }
        }
        return new Problem(reply.Status, code, reason);
    }

    private static string Describe(Reply reply) =>
        reply.Body is JsonObject json && json["code"] is not null ? $"{json["code"]}/{json["reason"]}: {json["detail"]}" : reply.Body?.ToJsonString() ?? "";

    [GeneratedRegex(@"\{([A-Za-z0-9_]+)\}")]
    private static partial Regex RouteParameter();

    [Fact]
    public async Task Renaming_is_offered_and_allowed_only_for_a_changeset_the_limited_grant_may_change()
    {
        await using var host = await StartAsync();
        var ct = TestContext.Current.CancellationToken;
        using var admin = Client(host, await host.Services.IssueUserTokenAsync(Admin, "Admin", ["admin"], ct));
        var mainPage = (string)(await admin.PostJson("entries", Entries.LandingPage("home", "Home", site: "main"))).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        var docsPage = (string)(await admin.PostJson("entries", Entries.LandingPage("help", "Help", site: "docs"))).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        var mainChangeset = (string)(await admin.PostJson("changesets", new JsonObject { ["title"] = "Main" })).Expect(HttpStatusCode.Created).Json["id"]!;
        var docsChangeset = (string)(await admin.PostJson("changesets", new JsonObject { ["title"] = "Docs" })).Expect(HttpStatusCode.Created).Json["id"]!;
        (await admin.PatchJson($"entries/{mainPage}", new JsonObject { ["changeset"] = mainChangeset, ["set"] = new JsonObject { ["heading"] = "Main" } })).Expect(HttpStatusCode.OK);
        (await admin.PatchJson($"entries/{docsPage}", new JsonObject { ["changeset"] = docsChangeset, ["set"] = new JsonObject { ["heading"] = "Docs" } })).Expect(HttpStatusCode.OK);

        using var split = Client(host, await host.Services.IssueUserTokenAsync(Split, "Split", ["admin"], ct));
        Assert.True((bool)(await split.GetJson($"changesets/{mainChangeset}")).Expect(HttpStatusCode.OK).Json["mayRename"]!);
        Assert.Equal("Renamed", (string?)(await split.PatchJson($"changesets/{mainChangeset}", new JsonObject { ["title"] = "Renamed" })).Expect(HttpStatusCode.OK).Json["title"]);
        // It reads docs, but may change content in main alone: the docs changeset is visible and its rename is refused.
        Assert.False((bool)(await split.GetJson($"changesets/{docsChangeset}")).Expect(HttpStatusCode.OK).Json["mayRename"]!);
        (await split.PatchJson($"changesets/{docsChangeset}", new JsonObject { ["title"] = "Renamed" })).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
    }
}
