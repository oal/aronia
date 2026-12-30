using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Forms;
using Aronia.FormsModel;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Tokens;
using Aronia.Testing;
using Aronia.IntegrationTests.Forms;

namespace Aronia.IntegrationTests;

/// <summary>
/// The authorization matrix for the forms operations (issue 829, pull request 4): every operation, with a grant
/// limited to one site, an administrator without the permission, a service token with and without forms:read, and an
/// agent. Also every operation on a form that was deleted.
/// </summary>
public sealed partial class AuthorizationMatrixTests
{
    private const string FormsReaderUser = "forms-reader@example.com";
    private const string FormsAdminUser = "forms-admin@example.com";
    private const string FormsLimitedUser = "forms-limited@example.com";

    private static CancellationToken FormsCt => TestContext.Current.CancellationToken;

    private static readonly string[] AllFormsOperations =
    [
        "forms.list", "forms.listSubmissions", "forms.getSubmission", "forms.exportSubmissions",
        "forms.setHandled", "forms.setSpam", "forms.deleteSubmissions", "forms.getRecipients", "forms.setRecipients",
    ];

    private static Task<AroniaTestHost> FormsHostAsync() =>
        FormsSubmissions.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Access:Roles:formsReader:0"] = "content.read",
            ["Aronia:Access:Roles:formsReader:1"] = "forms.readSubmissions",
            ["Aronia:Access:Roles:contentOnly:0"] = "content.read",
            ["Aronia:Access:Grants:forms-reader@example.com:Roles:0"] = "formsReader",
            ["Aronia:Access:Grants:forms-admin@example.com:Roles:0"] = "admin",
            ["Aronia:Access:Grants:forms-limited@example.com:Roles:0"] = "formsReader",
            ["Aronia:Access:Grants:forms-limited@example.com:Site"] = "main",
            ["Aronia:Access:Grants:content-only@example.com:Roles:0"] = "contentOnly",
        });

    private static async Task<string> FormsSubmissionAsync(AroniaTestHost host, HttpClient root, string token, string form, string site = "main")
    {
        var id = Guid.CreateVersion7();
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(id, form, FormsSubmissions.GoodAnswers("Ada", "ada@example.com"), site: site)));
        return id.ToString();
    }

    private static async Task<Reply> FormsCallAsync(HttpClient client, string operation, string form, string submission)
    {
        var ids = new JsonArray(submission);
        return operation switch
        {
            "forms.list" => await client.GetJson("forms"),
            "forms.listSubmissions" => await client.GetJson($"forms/{form}/submissions"),
            "forms.getSubmission" => await client.GetJson($"forms/{form}/submissions/{submission}"),
            "forms.exportSubmissions" => await RawAsync(client, HttpMethod.Get, $"forms/{form}/submissions/export"),
            "forms.setHandled" => await client.PostJson($"forms/{form}/submissions/handled?dryRun=true",
                new JsonObject { ["form"] = form, ["submissions"] = ids.DeepClone(), ["handled"] = true }),
            "forms.setSpam" => await client.PostJson($"forms/{form}/submissions/spam?dryRun=true",
                new JsonObject { ["form"] = form, ["submissions"] = ids.DeepClone(), ["spam"] = true }),
            "forms.deleteSubmissions" => await client.PostJson($"forms/{form}/submissions/delete?dryRun=true",
                new JsonObject { ["form"] = form, ["submissions"] = ids.DeepClone() }),
            "forms.getRecipients" => await client.GetJson($"forms/{form}/recipients"),
            "forms.setRecipients" => await RawAsync(client, HttpMethod.Put, $"forms/{form}/recipients?dryRun=true",
                new JsonObject { ["form"] = form, ["recipients"] = new JsonArray("owner@example.com") }),
            _ => throw new InvalidOperationException(operation),
        };
    }

    [Fact]
    public async Task Every_forms_operation_follows_the_authorization_matrix_and_no_agent_is_offered_the_people_only_ones()
    {
        await using var host = await FormsHostAsync();
        using var root = FormsSubmissions.Root(host);
        var submit = await FormsSubmissions.TokenAsync(host);
        var main = await FormsSubmissions.CreateFormAsync(host, title: "Main form");
        var other = await FormsSubmissions.CreateFormAsync(host, site: "other", title: "Other form");
        var mainSubmission = await FormsSubmissionAsync(host, root, submit, main);
        var otherSubmission = await FormsSubmissionAsync(host, root, submit, other, site: "other");

        var catalog = host.Services.GetRequiredService<OperationCatalog>();
        Assert.All(AllFormsOperations, name => Assert.NotNull(catalog.Find(name)));
        foreach (var name in AllFormsOperations)
        {
            Assert.Equal(name != "forms.list", catalog.Find(name)!.Metadata.NoAgents);
        }
        var readerSecret = await host.Services.IssueUserTokenAsync(FormsReaderUser, "Forms reader", ["content:read", "forms:read"], FormsCt);
        var limitedSecret = await host.Services.IssueUserTokenAsync(FormsLimitedUser, "Limited reader", ["content:read", "forms:read"], FormsCt);
        var adminSecret = await host.Services.IssueUserTokenAsync(FormsAdminUser, "Forms admin", ["admin"], FormsCt);
        var contentOnlySecret = await host.Services.IssueUserTokenAsync("content-only@example.com", "Content only", ["content:read", "forms:read"], FormsCt);
        var serviceWithForms = (await host.ExecuteAsync(new CreateToken
        {
            Name = "Site with forms", Kind = TokenKinds.Service, Scopes = ["content:read", "forms:read"], Roles = ["formsReader"],
        })).Secret!;
        var serviceWithoutForms = (await host.ExecuteAsync(new CreateToken
        {
            Name = "Site without forms", Kind = TokenKinds.Service, Scopes = ["content:read"], Roles = ["formsReader"],
        })).Secret!;
        var serviceWithoutPermission = (await host.ExecuteAsync(new CreateToken
        {
            Name = "Site viewer", Kind = TokenKinds.Service, Scopes = ["content:read", "forms:read"], Roles = ["viewer"],
        })).Secret!;
        var agentSecret = (await host.ExecuteAsync(new CreateToken { Name = "Agent", Agent = true, Scopes = ["admin"] })).Secret!;

        // Anonymous is refused for every operation.
        using var anonymous = host.CreateAuthoringClient(token: null);
        foreach (var operation in AllFormsOperations)
        {
            (await FormsCallAsync(anonymous, operation, main, mainSubmission))
                .Problem(HttpStatusCode.Unauthorized, "unauthenticated", "missingToken");
        }

        // An administrator's * doesn't stand for forms.readSubmissions: forms.list works through content.read, the rest are refused.
        using (var admin = host.CreateAuthoringClient(adminSecret))
        {
            (await FormsCallAsync(admin, "forms.list", main, mainSubmission)).Expect(HttpStatusCode.OK);
            foreach (var operation in AllFormsOperations.Where(o => o != "forms.list"))
            {
                (await FormsCallAsync(admin, operation, main, mainSubmission))
                    .Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
            }
        }

        // A service token with forms:read and a role naming the permission runs every operation.
        using (var service = host.CreateAuthoringClient(serviceWithForms))
        {
            foreach (var operation in AllFormsOperations)
            {
                var reply = await FormsCallAsync(service, operation, main, mainSubmission);
                Assert.True(reply.Status == HttpStatusCode.OK, $"{operation} as the service token answered {(int)reply.Status}: {reply.Body?.ToJsonString()}");
            }
        }

        // Without forms:read the same service token runs only forms.list (content:read).
        using (var service = host.CreateAuthoringClient(serviceWithoutForms))
        {
            (await FormsCallAsync(service, "forms.list", main, mainSubmission)).Expect(HttpStatusCode.OK);
            foreach (var operation in AllFormsOperations.Where(o => o != "forms.list"))
            {
                (await FormsCallAsync(service, operation, main, mainSubmission))
                    .Problem(HttpStatusCode.Forbidden, "refused", "missingScope");
            }
        }

        // With forms:read but a role that doesn't name the permission, only forms.list works.
        using (var service = host.CreateAuthoringClient(serviceWithoutPermission))
        {
            (await FormsCallAsync(service, "forms.list", main, mainSubmission)).Expect(HttpStatusCode.OK);
            foreach (var operation in AllFormsOperations.Where(o => o != "forms.list"))
            {
                (await FormsCallAsync(service, operation, main, mainSubmission))
                    .Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
            }
        }

        // A grant limited to one site runs every operation for its own site and answers not found for another.
        using (var limited = host.CreateAuthoringClient(limitedSecret))
        {
            foreach (var operation in AllFormsOperations)
            {
                var reply = await FormsCallAsync(limited, operation, main, mainSubmission);
                Assert.True(reply.Status == HttpStatusCode.OK, $"{operation} as the limited reader answered {(int)reply.Status}: {reply.Body?.ToJsonString()}");
            }
            foreach (var operation in AllFormsOperations.Where(o => o != "forms.list"))
            {
                var reply = await FormsCallAsync(limited, operation, other, otherSubmission);
                Assert.Equal(HttpStatusCode.NotFound, reply.Status);
                Assert.Equal("not_found", (string?)reply.Json["code"]);
            }
            Assert.DoesNotContain("Other form", (await FormsCallAsync(limited, "forms.list", main, mainSubmission)).Body!.ToJsonString(), StringComparison.Ordinal);
        }

        // A person with content.read only (the token carries forms:read, the role doesn't have the permission) runs forms.list only.
        using (var contentOnly = host.CreateAuthoringClient(contentOnlySecret))
        {
            (await FormsCallAsync(contentOnly, "forms.list", main, mainSubmission)).Expect(HttpStatusCode.OK);
            foreach (var operation in AllFormsOperations.Where(o => o != "forms.list"))
            {
                (await FormsCallAsync(contentOnly, operation, main, mainSubmission))
                    .Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
            }
        }

        // An agent may run forms.list, with counts and no answers, and is refused every people-only operation before the policy.
        using (var agent = host.CreateAuthoringClient(agentSecret))
        {
            var listed = (await FormsCallAsync(agent, "forms.list", main, mainSubmission)).Expect(HttpStatusCode.OK).Json;
            Assert.DoesNotContain("Ada", listed.ToJsonString(), StringComparison.Ordinal);
            Assert.DoesNotContain("ada@example.com", listed.ToJsonString(), StringComparison.Ordinal);
            foreach (var operation in AllFormsOperations.Where(o => o != "forms.list"))
            {
                (await FormsCallAsync(agent, operation, main, mainSubmission))
                    .Problem(HttpStatusCode.Forbidden, "refused", "agentNotAllowed");
            }
        }
        Assert.All(AllFormsOperations.Where(o => o != "forms.list"), operation =>
            Assert.True(catalog.Find(operation)!.Metadata.NoAgents));
    }

    [Fact]
    public async Task Every_forms_operation_works_for_a_deleted_form_until_its_submissions_time_is_out()
    {
        await using var host = await FormsHostAsync();
        using var root = FormsSubmissions.Root(host);
        var submit = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, title: "Deleted form");
        const string Answer = "UNIQUE-DELETED-FORM-ANSWER-829";
        var id = await FormsSubmissionAsyncAnswers(host, root, submit, form, Answer);
        (await host.Authoring.PutJson($"forms/{form}/recipients", new JsonObject
        {
            ["form"] = form, ["recipients"] = new JsonArray("first@example.com"),
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{form}/delete")).Expect(HttpStatusCode.OK);

        // forms.list keeps the deleted form under its title while it has submissions.
        var list = (await host.Authoring.GetJson("forms")).Expect(HttpStatusCode.OK).Json;
        var item = list["items"]!.AsArray().OfType<JsonObject>().Single(i => (string?)i["id"] == form);
        Assert.Equal(("Deleted form", false, true, 1L), ((string?)item["title"], (bool?)item["live"], (bool?)item["deleted"], (long?)item["submissions"]));

        var listed = (await host.Authoring.GetJson($"forms/{form}/submissions")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(id, (string?)listed["items"]![0]!["id"]);
        var read = (await host.Authoring.GetJson($"forms/{form}/submissions/{id}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(Answer, (string?)read["answers"]![0]!["values"]![0]);
        using (var exported = await host.Authoring.GetAsync($"forms/{form}/submissions/export", FormsCt))
        {
            Assert.Equal(HttpStatusCode.OK, exported.StatusCode);
            Assert.Contains(Answer, await exported.Content.ReadAsStringAsync(FormsCt), StringComparison.Ordinal);
        }
        (await host.Authoring.PostJson($"forms/{form}/submissions/handled", new JsonObject
        {
            ["form"] = form, ["submissions"] = new JsonArray(id), ["handled"] = true,
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"forms/{form}/submissions/spam", new JsonObject
        {
            ["form"] = form, ["submissions"] = new JsonArray(id), ["spam"] = true,
        })).Expect(HttpStatusCode.OK);
        Assert.Equal([id], (await host.Authoring.GetJson($"forms/{form}/submissions?spam=true")).Expect(HttpStatusCode.OK)
            .Json["items"]!.AsArray().Select(i => (string?)i!["id"]).ToList());
        var recipients = (await host.Authoring.GetJson($"forms/{form}/recipients")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["first@example.com"], recipients["recipients"]!.AsArray().Select(r => (string?)r));
        (await host.Authoring.PutJson($"forms/{form}/recipients", new JsonObject
        {
            ["form"] = form, ["recipients"] = new JsonArray("second@example.com"),
        })).Expect(HttpStatusCode.OK);
        Assert.Equal(["second@example.com"], (await host.Authoring.GetJson($"forms/{form}/recipients")).Expect(HttpStatusCode.OK)
            .Json["recipients"]!.AsArray().Select(r => (string?)r));

        // Deleting its only submission removes it from the deleted form's counts, and the deleted form then leaves forms.list.
        var deleted = await host.Authoring.PostJson($"forms/{form}/submissions/delete?dryRun=true", new JsonObject
        {
            ["form"] = form, ["submissions"] = new JsonArray(id),
        });
        deleted.Expect(HttpStatusCode.OK);
        Assert.Equal(1L, (long?)deleted.Json["changed"]);
        (await host.Authoring.PostJson($"forms/{form}/submissions/delete", new JsonObject
        {
            ["form"] = form, ["submissions"] = new JsonArray(id),
        }, r => r.Headers.Add("Aronia-Confirm-Token", deleted.Header("Aronia-Confirm-Token")!))).Expect(HttpStatusCode.OK);
        Assert.Empty((await host.Authoring.GetJson($"forms/{form}/submissions")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());
        var after = (await host.Authoring.GetJson("forms")).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(after["items"]!.AsArray(), i => (string?)i!["id"] == form);
    }

    private static async Task<string> FormsSubmissionAsyncAnswers(AroniaTestHost host, HttpClient root, string token, string form, string answer)
    {
        var id = Guid.CreateVersion7();
        FormsSubmissions.ExpectSent(await FormsSubmissions.SubmitAsync(root, token,
            FormsSubmissions.Submission(id, form, FormsSubmissions.GoodAnswers(answer, "ada@example.com"))));
        return id.ToString();
    }

    private static async Task<Reply> RawAsync(HttpClient client, HttpMethod method, string url, JsonNode? body = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }
        var response = await client.SendAsync(request, FormsCt);
        var text = await response.Content.ReadAsStringAsync(FormsCt);
        var problem = response.Content.Headers.ContentType?.MediaType == "application/problem+json"
            ? JsonNode.Parse(text)
            : null;
        return new Reply(response.StatusCode, problem, response);
    }
}
