using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Aronia.AspNetCore;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Publishing with an end time under a language-limited grant (docs/spec/09-security.md#grant-limits-m21): the end-time
/// targets are judged by the grant like the published parts, through the direct publish, the together publish and the
/// no-op path.
/// </summary>
public sealed class PublishGrantLimitTests
{
    private const string Editor = "en-editor@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync() => Hosts.StartAsync(new Dictionary<string, string?>
    {
        [$"Aronia:Access:Grants:{Editor}:Roles:0"] = "editor",
        [$"Aronia:Access:Grants:{Editor}:Locales:0"] = "en",
    });

    private static async Task<HttpClient> EditorAsync(AroniaTestHost host) =>
        host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Editor, "EN editor",
            ["content:read", "content:write", "content:publish"], Ct));

    private static string At(AroniaTestHost host, double hours = 2) => host.Clock.GetUtcNow().AddHours(hours).ToString("O");

    private static DateTimeOffset Time(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);

    private static async Task<DateTimeOffset?> UntilAsync(AroniaTestHost host, string entry, string locale = "") =>
        await Database.ScalarTextAsync(host, "SELECT publish_until::text FROM aronia.parts WHERE entry_id = $1 AND locale = $2", Guid.Parse(entry), locale) is { } value
            ? Time(value)
            : null;

    private static async Task<string> BilingualAsync(AroniaTestHost host)
    {
        var (_, root) = await Entries.DocsRootAsync(host);
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject
        {
            ["locale"] = "nb",
            ["fields"] = new JsonObject { ["heading"] = "Hjem", ["slug"] = "home" },
        })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{root}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        return root;
    }

    private static Task<Reply> ChangeEnAsync(HttpClient client, string entry) =>
        client.PatchJson($"entries/{entry}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = "Home, changed" } });

    private static async Task SetUntilAsync(AroniaTestHost host, string entry, string until, params string[] locales)
    {
        var body = new JsonObject { ["publishUntil"] = until, ["target"] = "shared" };
        if (locales.Length > 0)
        {
            body["locales"] = new JsonArray([.. locales.Select(l => (JsonNode)l)]);
        }
        (await host.Authoring.PostJson($"entries/{entry}/publish-until", body)).Expect(HttpStatusCode.OK);
    }

    private static JsonObject Body(string until, string[]? untilLocales, bool withEmptyList = false)
    {
        var body = new JsonObject
        {
            ["locales"] = new JsonArray("en"),
            ["publishUntil"] = until,
        };
        if (untilLocales is not null)
        {
            body["publishUntilLocales"] = new JsonArray([.. untilLocales.Select(l => (JsonNode)l)]);
        }
        if (withEmptyList)
        {
            body["with"] = new JsonArray();
        }
        return body;
    }

    [Fact]
    public async Task A_language_limited_editor_publishes_en_with_en_end_time_but_cannot_end_nb_or_the_entry()
    {
        await using var host = await StartAsync();
        var root = await BilingualAsync(host);
        using var editor = await EditorAsync(host);
        (await ChangeEnAsync(host.Authoring, root)).Expect(HttpStatusCode.OK);
        var until = At(host);

        (await editor.PostJson($"entries/{root}/publish", Body(until, ["nb"]))).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await editor.PostJson($"entries/{root}/publish", Body(until, []))).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        Assert.Null(await UntilAsync(host, root));
        Assert.Null(await UntilAsync(host, root, "en"));
        Assert.Null(await UntilAsync(host, root, "nb"));

        var published = (await editor.PostJson($"entries/{root}/publish", Body(until, null))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["en"], published["published"]!["parts"]!.AsArray().Select(p => (string?)p!["locale"]).ToList());
        Assert.Equal(Time(until), await UntilAsync(host, root, "en"));
        Assert.Null(await UntilAsync(host, root));
        Assert.Null(await UntilAsync(host, root, "nb"));
    }

    [Fact]
    public async Task A_language_limited_editor_publishes_en_with_en_end_time_through_the_together_path_but_not_nb_or_the_entry()
    {
        await using var host = await StartAsync();
        var root = await BilingualAsync(host);
        using var editor = await EditorAsync(host);
        (await ChangeEnAsync(host.Authoring, root)).Expect(HttpStatusCode.OK);
        var until = At(host);

        (await editor.PostJson($"entries/{root}/publish", Body(until, ["nb"], withEmptyList: true))).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await editor.PostJson($"entries/{root}/publish", Body(until, [], withEmptyList: true))).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        Assert.Null(await UntilAsync(host, root));
        Assert.Null(await UntilAsync(host, root, "en"));
        Assert.Null(await UntilAsync(host, root, "nb"));

        var published = (await editor.PostJson($"entries/{root}/publish", Body(until, null, withEmptyList: true))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["en"], published["published"]!["parts"]!.AsArray().Select(p => (string?)p!["locale"]).ToList());
        Assert.Empty(published["with"]!.AsArray());
        Assert.Equal(Time(until), await UntilAsync(host, root, "en"));
        Assert.Null(await UntilAsync(host, root));
        Assert.Null(await UntilAsync(host, root, "nb"));
    }

    [Fact]
    public async Task Setting_only_an_end_time_asks_about_its_targets_too_including_when_nothing_changes()
    {
        await using var host = await StartAsync();
        var root = await BilingualAsync(host);
        using var editor = await EditorAsync(host);
        var whole = At(host, 3);
        var nbUntil = At(host, 4);
        await SetUntilAsync(host, root, whole);
        await SetUntilAsync(host, root, nbUntil, "nb");

        // The requested times are already stored: the no-op path still judges every target.
        foreach (var withEmptyList in new[] { false, true })
        {
            (await editor.PostJson($"entries/{root}/publish", Body(whole, [], withEmptyList)))
                .Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
            (await editor.PostJson($"entries/{root}/publish", Body(nbUntil, ["nb"], withEmptyList)))
                .Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        }
        Assert.Equal(Time(whole), await UntilAsync(host, root));
        Assert.Equal(Time(nbUntil), await UntilAsync(host, root, "nb"));
        Assert.Null(await UntilAsync(host, root, "en"));

        // A new time on a target outside the grant is refused on both publish paths.
        var outside = At(host, 5);
        (await editor.PostJson($"entries/{root}/publish", Body(outside, ["nb"])))
            .Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await editor.PostJson($"entries/{root}/publish", Body(outside, [], withEmptyList: true)))
            .Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        Assert.Equal(Time(whole), await UntilAsync(host, root));
        Assert.Equal(Time(nbUntil), await UntilAsync(host, root, "nb"));

        // Only en's own time changes, alone and with an empty 'with' list.
        var enUntil = At(host, 1);
        (await editor.PostJson($"entries/{root}/publish", Body(enUntil, null))).Expect(HttpStatusCode.OK);
        Assert.Equal(Time(enUntil), await UntilAsync(host, root, "en"));
        Assert.Equal(Time(whole), await UntilAsync(host, root));
        Assert.Equal(Time(nbUntil), await UntilAsync(host, root, "nb"));

        var later = At(host, 2);
        (await editor.PostJson($"entries/{root}/publish", Body(later, null, withEmptyList: true))).Expect(HttpStatusCode.OK);
        Assert.Equal(Time(later), await UntilAsync(host, root, "en"));
        Assert.Equal(Time(whole), await UntilAsync(host, root));
        Assert.Equal(Time(nbUntil), await UntilAsync(host, root, "nb"));
    }
}
