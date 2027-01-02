using System.Net;

namespace Aronia.IntegrationTests;

/// <summary>Authentication, the meta endpoint and the operation catalog's describe endpoint.</summary>
public sealed class ApiSurfaceTests
{
    [Fact]
    public async Task The_authoring_api_needs_a_token_and_the_query_api_does_not()
    {
        await using var host = await Hosts.StartAsync();

        using var anonymous = host.CreateAuthoringClient(token: null);
        using var wrong = host.CreateAuthoringClient("aru_wrong_token_value");
        (await anonymous.GetJson("meta")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "missingToken");
        (await wrong.GetJson("meta")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "invalidToken");
        (await anonymous.PostJson("entries", Entries.LandingPage("home", site: "main"))).Expect(HttpStatusCode.Unauthorized);
        (await wrong.PostJson("entries/" + Guid.CreateVersion7() + "/publish")).Expect(HttpStatusCode.Unauthorized);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries"));

        // An authoring token unlocks nothing on the Query API, and none is needed for published content.
        (await host.Query.GetJson("sites/main/resolve?path=/")).Expect(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Meta_reports_the_version_catalog_hash_schema_and_actor()
    {
        await using var host = await Hosts.StartAsync();
        var meta = (await host.Authoring.GetJson("meta")).Expect(HttpStatusCode.OK).Json;

        Assert.Equal("0.1.0", (string?)meta["version"]);
        Assert.Equal("development", (string?)meta["environment"]);
        Assert.StartsWith("sha256:", (string?)meta["catalogHash"], StringComparison.Ordinal);
        Assert.Equal(TestModel.TestModel.ManifestHash, (string?)meta["schemaHash"]);
        Assert.True((bool)meta["schemaApplied"]!);
        Assert.Equal("local-developer", (string?)meta["actor"]!["id"]);
    }

    [Fact]
    public async Task The_describe_endpoint_lists_every_operation_with_its_schemas()
    {
        await using var host = await Hosts.StartAsync();
        var list = (await host.Authoring.GetJson("operations")).Expect(HttpStatusCode.OK).Json;

        var names = list["items"]!.AsArray().Select(o => (string?)o!["name"]).ToList();
        Assert.Equal(
        [
            "access.mine", "changesets.abandon", "changesets.addEntry", "changesets.approve", "changesets.compare", "changesets.create", "changesets.diff", "changesets.get", "changesets.list", "changesets.publish",
            "changesets.reject", "changesets.removeEntry", "changesets.requestReview", "changesets.schedule", "changesets.unschedule", "changesets.update", "changesets.updateScheduled", "changesets.validate", "clients.create", "clients.delete", "clients.list", "clients.rotateSecret", "comments.create", "comments.delete", "comments.list", "comments.markFixed", "comments.reopen", "comments.reply", "comments.resolve", "components.extract", "components.inline", "connections.list", "connections.revoke", "drafts.checkpoint", "drafts.discard", "drafts.lease", "drafts.list", "drafts.releaseLease", "drafts.resolveConflicts",
            "entries.addLocale", "entries.alignList", "entries.approvers", "entries.create", "entries.delete", "entries.diff", "entries.duplicate", "entries.events", "entries.find", "entries.get", "entries.getMany", "entries.getVersion", "entries.move", "entries.publish", "entries.replacePart", "entries.restore", "entries.restoreVersion", "entries.search", "entries.setPublishUntil", "entries.setVisibility", "entries.singleton", "entries.unpublish", "entries.update", "entries.validate", "entries.versions",
            "entries.whereUsed", "environment.adopt", "events.list", "events.types", "graphql.listDocuments", "graphql.registerDocuments", "handlers.failures", "handlers.forget", "handlers.list", "handlers.replay", "handlers.skip", "jobs.get", "jobs.getRun", "jobs.list", "jobs.run", "live.stream", "migrations.run", "passkeys.beginRegistration", "passkeys.delete", "passkeys.list", "passkeys.register", "plans.apply", "plans.check", "presence.leave", "presence.list", "presence.report", "preview.createToken", "redirects.check", "redirects.list", "roles.list", "runs.cancel", "runs.get", "runs.list", "schema.apply", "schema.approve", "schema.get", "schema.plan", "sites.list", "sites.tree", "sync.changes", "sync.fetchFiles", "sync.pull", "sync.push", "sync.sources",
            "system.hasEntries", "system.reset", "system.status", "tokens.create", "tokens.list", "tokens.revoke",
            "uploads.create", "uploads.file", "uploads.get", "uploads.link", "users.delete", "users.disable", "users.enable", "users.get", "users.invite", "users.list", "users.recover", "users.revokeInvitation", "users.setPreferences", "users.setRoles", "webhooks.create", "webhooks.delete", "webhooks.deliveries", "webhooks.get", "webhooks.list", "webhooks.redeliver", "webhooks.test", "webhooks.update",
        ], names);

        var update = (await host.Authoring.GetJson("operations/entries.update")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("write", (string?)update["effect"]);
        Assert.Equal("content:write", (string?)update["scope"]);
        Assert.True((bool)update["dryRun"]!);
        Assert.Equal("PATCH", (string?)update["http"]!["method"]);
        Assert.Equal("/api/authoring/v1/entries/{entry}", (string?)update["http"]!["path"]);
        Assert.Equal("object", (string?)update["input"]!["type"]);
        Assert.NotNull(update["input"]!["properties"]!["set"]);
        Assert.NotNull(update["result"]!["properties"]!["entry"]);
        Assert.Equal("publish", (string?)(await host.Authoring.GetJson("operations/entries.publish")).Json["effect"]);
        Assert.Contains("content.write", JsonAssert.Strings(update["permissions"]));
        Assert.NotEmpty(update["examples"]!.AsArray());
        Assert.Contains(update["reasons"]!.AsArray(), r => (string?)r!["reason"] == "fieldConflict" && ((string?)r["hint"])!.Length > 0);
        Assert.True((bool)(await host.Authoring.GetJson("operations/plans.apply")).Json["longRunning"]!);
        Assert.True((bool)(await host.Authoring.GetJson("operations/schema.apply")).Json["destructive"]!);
        Assert.True((bool)(await host.Authoring.GetJson("operations/uploads.file")).Json["file"]!);
        Assert.False((bool)update["file"]!);
        Assert.True((bool)(await host.Authoring.GetJson("operations/live.stream")).Json["stream"]!);
        Assert.False((bool)(await host.Authoring.GetJson("operations/presence.list")).Json["stream"]!);

        (await host.Authoring.GetJson("operations/nope")).Problem(HttpStatusCode.NotFound, "not_found", "operation");
    }
}
