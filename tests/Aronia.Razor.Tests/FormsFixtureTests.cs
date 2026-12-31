using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Aronia.Forms;
using Aronia.Forms.Razor;
using Aronia.AspNetCore;
using Aronia.Problems;
using Aronia.RateLimits;
using Aronia.Razor;

namespace Aronia.Razor.Tests;

/// <summary>
/// The contract between a page's form and the site (docs/spec/07-frontend.md#forms), run from
/// tests/fixtures/forms by the C# side now and by the JavaScript front ends later.
/// </summary>
public sealed class FormsFixtureTests
{
    private static JsonObject Fixture(string name) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(FixtureTests.Root(), "tests", "fixtures", "forms", name)))!.AsObject();

    private static string Camel(string name) => JsonNamingPolicy.CamelCase.ConvertName(name);

    [Fact]
    public void Form_messages_match_the_fixture()
    {
        var fixture = Fixture("messages.json");
        var properties = typeof(FormMessages).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.PropertyType == typeof(string)).ToList();
        Assert.NotEmpty(properties);
        foreach (var (locale, messages) in new[] { ("en", FormMessages.English), ("nb", FormMessages.Norwegian) })
        {
            var expected = fixture[locale]!.AsObject();
            Assert.Equal(properties.Select(p => Camel(p.Name)).Order(StringComparer.Ordinal), expected.Select(p => p.Key).Order(StringComparer.Ordinal));
            foreach (var property in properties)
            {
                Assert.Equal((string?)expected[Camel(property.Name)], (string?)property.GetValue(messages));
            }
        }
    }

    [Fact]
    public async Task Posted_bodies_become_answers_as_the_fixture_says()
    {
        var fixture = Fixture("bodies.json");
        foreach (var item in fixture["cases"]!.AsArray())
        {
            var c = item!.AsObject();
            var name = (string)c["name"]!;
            var mode = (string)c["mode"]!;
            var http = new DefaultHttpContext();
            http.Request.Method = HttpMethods.Post;
            http.Request.ContentType = (string)c["contentType"]!;
            var body = (string)c["body"]!;
            http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
            if (c["expectedStatus"] is { } statusNode)
            {
                var status = (int)statusNode;
                var problem = await Assert.ThrowsAsync<ProblemException>(() => FormSubmissionBodies.ReadAsync(http.Request,
                    forms: mode == "site", requireSite: mode == "cms", requireId: mode == "cms", CancellationToken.None).AsTask());
                Assert.True((int)problem.Problem.Status == status, $"{name}: status {problem.Problem.Status}, expected {status}");
                Assert.Equal(ProblemCode.Usage, problem.Problem.Code);
                // A posted value is never repeated in the problem.
                Assert.DoesNotContain("/contact\0", problem.Problem.Detail ?? "", StringComparison.Ordinal);
                Assert.DoesNotContain(new string('a', 200), problem.Problem.Detail ?? "", StringComparison.Ordinal);
                continue;
            }
            var read = await FormSubmissionBodies.ReadAsync(http.Request, forms: mode == "site", requireSite: mode == "cms",
                requireId: mode == "cms", CancellationToken.None);
            var expected = c["expected"]!.AsObject();
            Assert.True((string?)expected["id"] == read.Id?.ToString(), $"{name}: id {read.Id}");
            Assert.Equal((string)expected["form"]!, read.Form.ToString());
            Assert.Equal((string?)expected["site"], read.Site);
            Assert.Equal((string)expected["locale"]!, read.Locale);
            Assert.Equal((string)expected["page"]!, read.Page);
            Assert.Equal((string?)expected["instance"], read.Instance);
            Assert.Equal((string?)expected["hidden"], read.Hidden);
            Assert.Equal((string?)expected["previewToken"], read.PreviewToken);
            var wanted = expected["answers"]!.AsObject();
            Assert.Equal(wanted.Select(p => p.Key).Order(StringComparer.Ordinal), read.Answers.Keys.Order(StringComparer.Ordinal));
            foreach (var (key, values) in wanted)
            {
                var expectedValues = values!.AsArray().Select(v => (string)v!).ToArray();
                Assert.Equal(expectedValues, read.Answers[key].Values);
            }
        }
    }

    [Fact]
    public void Same_origin_posts_match_the_fixture()
    {
        var fixture = Fixture("origin.json");
        var url = new Uri((string)fixture["url"]!);
        foreach (var item in fixture["cases"]!.AsArray())
        {
            var c = item!.AsObject();
            var headers = c["headers"]!.AsObject().ToDictionary(p => p.Key, p => (string?)p.Value, StringComparer.OrdinalIgnoreCase);
            var same = PreviewRules.IsSameOriginPost(url, name => headers.GetValueOrDefault(name));
            Assert.True((bool)c["sameOrigin"]! == same, $"{c["name"]}: {same}");
        }
    }

    [Fact]
    public void The_answer_contract_matches_the_fixture()
    {
        var fixture = Fixture("answers.json");
        Assert.Equal(FormRoutes.SubmitPath, (string?)fixture["endpoint"]);
        var cookie = fixture["sentCookie"]!.AsObject();
        Assert.Equal(FormSentCookie.Name, (string?)cookie["name"]);
        Assert.Equal(FormSentCookie.MaxAgeSeconds, (int)cookie["maxAgeSeconds"]!);
        var formId = Guid.Parse("0195f0e0-0000-7000-8000-000000000001");
        var header = FormSentCookie.Header(formId, "0", secure: true);
        Assert.Contains($"{(string)cookie["value"]!}".Replace("<formId>", formId.ToString("D"), StringComparison.Ordinal).Replace("<instance>", "0", StringComparison.Ordinal), header, StringComparison.Ordinal);
        var values = fixture["responses"]!.AsArray().Select(r => ((string)r!["kind"]!, (string)r["outcome"]!, (int)r["status"]!)).ToList();
        foreach (var (kind, outcome, status) in values)
        {
            Assert.Contains(kind, new[] { "json", "html" });
            Assert.True(status is 200 or 303 or 400 or 403 or 404 or 405 or 413 or 415 or 422 or 429 or 503, $"{kind} {outcome}: {status}");
        }
        var query = fixture["sentQuery"]!.AsObject();
        Assert.Equal(FormSentQuery.Name, (string?)query["name"]);
        Assert.True((bool)query["noStore"]!);
        Assert.True((bool)query["bypassesPageCache"]!);
        Assert.True((bool)query["canonicalWithoutParameter"]!);
        Assert.True((bool)query["messageNeedsCookieAndParameter"]!);
        var localPaths = fixture["localPaths"]!.AsObject();
        foreach (var item in localPaths["cases"]!.AsArray())
        {
            var c = item!.AsObject();
            var local = PreviewRules.IsLocalPath((string)c["path"]!);
            Assert.True((bool)c["local"]! == local, $"{c["name"]}: {local}");
        }
        var jsonSent = localPaths["jsonSent"]!.AsObject();
        Assert.True(PreviewRules.IsLocalPath((string)jsonSent["localSuccessPage"]!));
        Assert.Equal((string?)jsonSent["kept"], (string?)jsonSent["localSuccessPage"]);
        Assert.False(PreviewRules.IsLocalPath((string)jsonSent["otherSuccessPage"]!));
        Assert.Null((string?)jsonSent["refused"]);
    }

    [Fact]
    public void Error_summary_items_match_the_fixture()
    {
        var fixture = Fixture("summary.json");
        foreach (var item in fixture["cases"]!.AsArray())
        {
            var c = item!.AsObject();
            var actual = FormView.SummaryText((string?)c["label"], (string)c["message"]!);
            Assert.True((string?)c["text"] == actual, $"{c["name"]}: {actual}");
        }
    }

    [Fact]
    public void Form_problem_is_a_class_with_an_internal_constructor()
    {
        Assert.False(typeof(FormProblem).IsValueType);
        var types = new[] { typeof(string), typeof(string), typeof(string), typeof(string), typeof(string) };
        Assert.NotNull(typeof(FormProblem).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null, types, null));
        Assert.Null(typeof(FormProblem).GetConstructor(types));
        Assert.All(typeof(FormProblem).GetProperties(BindingFlags.Public | BindingFlags.Instance),
            property => Assert.True(property.CanRead && !property.CanWrite));
    }

    [Fact]
    public void Package_types_that_need_not_be_public_are_internal()
    {
        Assert.False(typeof(ISiteRoute).IsPublic);
        Assert.False(typeof(IPageCacheBypass).IsPublic);
        Assert.False(typeof(RateLimiting).GetMethod("WriteHeaders", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.IsPublic);
        Assert.False(typeof(FormRateLimit).IsPublic);
    }
}
