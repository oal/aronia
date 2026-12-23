using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Identity;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// An actor confined to one changeset (<see cref="Operations.Actor.ConfinedTo"/>, docs/spec/08-agents.md#where-its-writes-go)
/// changes content nowhere else, whichever operation it calls.
/// </summary>
public sealed class ConfinedActorTests
{
    private const string Client = "confined";

    /// <summary>Makes a changeset, which changes no content; and what a person alone does, refused as such (<c>personRequired</c>).</summary>
    private static readonly HashSet<string> Elsewhere = ["changesets.create", "changesets.approve"];

    private static bool ChangesContent(string operation) =>
        operation.Split('.')[0] is "entries" or "drafts" or "changesets" or "components" && !Elsewhere.Contains(operation);

    [Fact]
    public async Task Every_operation_that_changes_content_is_refused_outside_its_changeset()
    {
        Guid? only = null;
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>().AddIdentity();
            cms.Services.TransformActors(a => a.Client == Client ? a with { ConfinedTo = only } : a);
        });
        only = Guid.Parse(await Cs.CreateAsync(host, "The conversation's"));
        using var confined = host.CreateAuthoringClient();
        confined.DefaultRequestHeaders.Add("Aronia-Client", Client);

        await using var fixtures = await WriteFixtures.CreateAsync(host);
        var wrong = new List<string>();
        foreach (var (operation, setup) in fixtures.Cases.Where(c => ChangesContent(c.Operation)).Concat(Unpublished(host)))
        {
            var (path, body) = await setup();
            var reply = operation switch
            {
                "entries.update" or "changesets.update" => await confined.PatchJson(path, body!),
                "entries.replacePart" => await confined.PutJson(path, body!),
                _ => await confined.PostJson(path, body),
            };
            if (reply.Status != HttpStatusCode.Forbidden || (string?)reply.Json["reason"] != "outsideChangeset")
            {
                wrong.Add($"{operation}: {(int)reply.Status} {reply.Json["reason"]}");
            }
        }
        Assert.Empty(wrong);
    }

    /// <summary>The same for a page that was never published, whose place and visibility change without publishing anything.</summary>
    private static IEnumerable<(string Operation, Func<Task<(string Path, JsonObject? Body)>> Setup)> Unpublished(AroniaTestHost host)
    {
        async Task<string> PageAsync(string slug) => await Entries.CreateAsync(host, Entries.LandingPage(slug, site: "main", parent: await Routes.EntryAtAsync(host, "/")));
        yield return ("entries.move", async () =>
        {
            var parent = await PageAsync("drafted-parent");
            return ($"entries/{await PageAsync("drafted-child")}/move", new JsonObject { ["parent"] = parent });
        });
        yield return ("entries.setVisibility", async () => ($"entries/{await PageAsync("drafted-members")}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") }));
        // Nothing to change is refused alike: what it says doesn't depend on what is there.
        yield return ("entries.setVisibility", async () => ($"entries/{await PageAsync("drafted-public")}/visibility", new JsonObject { ["visibility"] = new JsonArray("public") }));
    }

    [Fact]
    public async Task What_it_does_in_its_changeset_goes_through()
    {
        Guid? only = null;
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>();
            cms.Services.TransformActors(a => a.Client == Client ? a with { ConfinedTo = only } : a);
        });
        var (root, children) = await Cs.PagesAsync(host, "news", "about");
        var changeset = await Cs.CreateAsync(host, "The conversation's");
        only = Guid.Parse(changeset);
        using var confined = host.CreateAuthoringClient();
        confined.DefaultRequestHeaders.Add("Aronia-Client", Client);
        (await confined.PostJson($"entries/{children[0]}/leases", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        (await confined.PostJson($"entries/{children[0]}/move", new JsonObject { ["changeset"] = changeset, ["parent"] = children[1] })).Expect(HttpStatusCode.OK);
        (await confined.PostJson($"entries/{children[1]}/visibility", new JsonObject { ["changeset"] = changeset, ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
        (await confined.PostJson($"entries/{children[0]}/leases/release", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        Assert.NotEmpty(root);
    }
}
