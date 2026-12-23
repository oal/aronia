using System.Net;
using System.Text.Json.Nodes;
using Aronia.Operations;
using Aronia.Plans;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// Fixes from the local production rehearsal (scripts/stress/rehearsal.sh): the sample host in Production behind a TLS
/// proxy with a real identity provider, S3 blobs, SMTP and passkeys, set up the way the docs say.
/// </summary>
public sealed class RehearsalFixTests
{
    private static PlanDocument SeedPlan(bool publish) => new()
    {
        Namespace = Guid.Parse("3d7c1f0e-5b2a-4c8d-9e6f-a1b2c3d4e5f6"),
        Changeset = new PlanChangeset { Title = "Seed" },
        Steps = [new PlanStep { Create = "author", Key = "kari", Fields = new JsonObject { ["name"] = "Kari Nordmann" } }],
        Publish = publish,
    };

    private static JsonObject Body(PlanDocument plan) =>
        new() { ["plan"] = System.Text.Json.JsonSerializer.SerializeToNode(plan, Aronia.Json.AroniaJson.Context.PlanDocument) };

    [Fact]
    public async Task A_plan_that_publishes_where_publishing_needs_an_approval_is_refused_without_naming_a_changeset_it_rolled_back()
    {
        // aronia seed on a site whose publishes need a person's approval: the plan is one transaction, so its changeset
        // is rolled back with the refusal. The refusal used to carry the publish's own fix (review that changeset) and
        // its approval page, both naming a changeset that no longer exists.
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>(),
            configuration: new Dictionary<string, string?> { ["Aronia:Approvals:Required"] = "true" });
        foreach (var path in new[] { "plans/apply?dryRun=true", "plans/apply" })
        {
            var problem = (await host.Authoring.PostJson(path, Body(SeedPlan(publish: true)))).Problem(HttpStatusCode.Forbidden, "refused", "approvalRequired");
            Assert.Null(problem["fix"]);
            Assert.Null(problem["changeset"]);
            Assert.Null(problem["approvalPath"]);
            Assert.Contains("publish: false", (string?)problem["hint"], StringComparison.Ordinal);
            Assert.Contains("nothing of it was kept", (string?)problem["detail"], StringComparison.Ordinal);
        }
        var changesets = (await host.Authoring.GetJson("changesets")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Empty(changesets);

        // What the hint says works: the plan without publishing leaves its changeset to review.
        var applied = (await host.Authoring.PostJson("plans/apply", Body(SeedPlan(publish: false)))).Expect(HttpStatusCode.OK).Json;
        var changeset = (string)applied["changeset"]!;
        (await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);

    }

    [Fact]
    public async Task A_plan_into_a_changeset_that_was_there_before_keeps_the_publishs_own_refusal()
    {
        // The plan's writes roll back with the refusal, but the changeset it named was there before and still is.
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>(),
            configuration: new Dictionary<string, string?> { ["Aronia:Approvals:Required"] = "true" });
        var open = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Seed" })).Expect(HttpStatusCode.Created).Json["id"]!;
        var into = SeedPlan(publish: true) with { Changeset = new PlanChangeset { Title = "Seed", Id = Guid.Parse(open) } };
        var refused = (await host.Authoring.PostJson("plans/apply", Body(into))).Problem(HttpStatusCode.Forbidden, "refused", "approvalRequired");
        Assert.DoesNotContain("nothing of it was kept", (string?)refused["detail"], StringComparison.Ordinal);
        (await host.Authoring.GetJson($"changesets/{open}")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Both_APIs_answers_carry_the_security_headers_09_promises()
    {
        // 09's web hardening lists CSP, frame-ancestors and Referrer-Policy on the Authoring API; through the proxy its
        // answers carried none of them (nor nosniff).
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>());
        using var stranger = host.CreateAuthoringClient("aru_not_a_token");
        foreach (var (client, path, status) in new[]
                 {
                     (host.Authoring, "meta", HttpStatusCode.OK),
                     (host.Authoring, "changesets", HttpStatusCode.OK),
                     (stranger, "changesets", HttpStatusCode.Unauthorized),
                     (host.Query, "/api/query/v1/schema", HttpStatusCode.OK),
                     (host.Query, "/api/query/v1/openapi.json", HttpStatusCode.OK),
                     (host.Query, "/api/query/v1/nothing/here", HttpStatusCode.NotFound),
                 })
        {
            using var response = await client.GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);
            Assert.Equal(status, response.StatusCode);
            Assert.Equal("nosniff", string.Join("", response.Headers.GetValues("X-Content-Type-Options")));
            Assert.Equal("default-src 'none'; frame-ancestors 'none'", string.Join("", response.Headers.GetValues("Content-Security-Policy")));
            Assert.Equal("no-referrer", string.Join("", response.Headers.GetValues("Referrer-Policy")));
        }
    }

    [Fact]
    public async Task An_input_with_many_mistakes_is_refused_with_the_first_of_them()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>());
        var roles = new JsonArray();
        for (var i = 0; i < 20_000; i++)
        {
            roles.Add((JsonNode)i);
        }
        var refused = (await host.Authoring.PostJson("users", new JsonObject { ["email"] = "a@example.com", ["roles"] = roles })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal(InputBinding.MaxErrors, refused["errors"]!.AsArray().Count);
        Assert.Equal("/roles/0", (string?)refused["errors"]![0]!["pointer"]);
        Assert.EndsWith("Only the first 50 errors are listed.", (string?)refused["detail"], StringComparison.Ordinal);

        var large = new JsonObject { ["client"] = new string('c', 70 * 1024) };
        (await host.Authoring.PostJson("auth/local", large)).Problem(HttpStatusCode.BadRequest, "usage", "tooComplex");
    }
}
