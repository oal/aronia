using System.Linq.Expressions;
using System.Net;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Media.NetVips;
using Aronia.Problems;
using Aronia.Query;
using Aronia.Reading;
using Aronia.Schema;
using Aronia.Serialization;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests.Reading;

/// <summary>
/// Reads in process as the model's C# types (M19-A, docs/spec/07-frontend.md#reading), compared with the Query API's
/// answer to the same selection: the same data, the same cache tags, published and in a preview.
/// </summary>
public sealed class TypedReadTests : IDisposable
{
    private readonly string _blobs = Directory.CreateTempSubdirectory("aronia-blobs-").FullName;

    public void Dispose() => Directory.Delete(_blobs, recursive: true);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Guid Ns = Guid.Parse("7c1f5b1e-2d3a-4e0b-9a55-6f0e4d3c2b1a");

    private static Guid Id(string key) => Aronia.Plans.DeterministicId.Create(Ns, key);

    /// <summary>What the templates and component views of a site with this model would declare.</summary>
    [Include(nameof(Essay.Author), nameof(Person.Company))]
    [Include(nameof(Essay.Related), nameof(Gallery.Curator))]
    [Include(nameof(Essay.Credits), nameof(Credits.Publisher))]
    private sealed class EssayTemplate;

    [Include(nameof(Byline.Person))]
    private sealed class BylineView;

    private sealed class AnyPageTemplate;

    private sealed class EntryTemplate;

    private static readonly ReadIncludes Includes = ReadIncludes.From([(typeof(Essay), typeof(EssayTemplate)), (typeof(Byline), typeof(BylineView))]);

    private const string EssaySelect = "*,author{*,company{*}},related{*,...gallery{*,curator{*}}},credits{*,publisher{*}}," + PartsSelect;

    /// <summary>The bylines' people, as deep as components nest.</summary>
    private const string PartsSelect = "parts{*,...byline{*,person{*}},...box{*,items{*,...byline{*,person{*}},...box{*,items{*,...byline{*,person{*}},...box{*,items{*,...byline{*,person{*}}}}}}}}}";

    private const string ResolveSelect = "*,...essay{" + EssaySelect + "}";

    private async Task<AroniaTestHost> StartAsync(IReadOnlyDictionary<string, string?>? configuration = null, bool includeSettings = true)
    {
        var host = await AroniaTestHost.StartAsync<ReadingModel>(cms => cms.AddSite<ReadingSite>().UseFileSystemBlobs(_blobs).UseNetVips(), configuration: configuration);
        var sha = (string)(await MediaTests.UploadAsync(host, MediaTests.Jpeg(640, 480), "Ridge.jpg")).Expect(HttpStatusCode.Created).Json["blob"]!["sha256"]!;
        var plan = JsonNode.Parse($$"""
            {
              "version": 1, "namespace": "{{Ns}}", "changeset": { "title": "Seed" }, "publish": true,
              "steps": [
                { "create": "person", "key": "nora", "locale": "en", "fields": { "name": "Nora", "bio": "Edits." } },
                { "create": "company", "key": "press", "fields": { "name": "Ridge Press", "founder": { "$key": "nora" } } },
                { "create": "person", "key": "kari", "locale": "en", "fields": { "name": "Kari", "bio": "Writes.", "secret": "shh", "company": { "$key": "press" },
                    "parts": [ { "type": "byline", "key": "inner", "fields": { "text": "Inside", "person": { "$key": "nora" } } } ] } },
                { "create": "topic", "key": "hiking", "fields": { "label": "Hiking" } },
                { "create": "topic", "key": "camping", "fields": { "label": "Camping" } },
                { "create": "bulletin", "key": "bulletin-beta", "fields": { "heading": "Beta", "title": "Aardvark" } },
                { "create": "bulletin", "key": "bulletin-alpha", "fields": { "heading": "Alpha", "title": "Zebra" } },
                { "create": "bulletin", "key": "bulletin-gamma", "fields": { "heading": "Gamma" } },
                { "create": "image", "key": "photo", "locale": "en", "fields": { "blob": { "sha256": "{{sha}}", "focalPoint": { "x": 0.25, "y": 0.75 } }, "alt": "A ridge", "decorative": true } },
                { "create": "byline", "key": "shared", "fields": { "text": "Shared", "person": { "$key": "nora" } } },
                { "create": "gallery", "key": "home", "site": "main", "locale": "en", "fields": { "slug": "home", "heading": "Home", "curator": { "$key": "nora" } } },
                { "create": "essay", "key": "ridge", "site": "main", "parent": { "$key": "home" }, "locale": "en", "fields": {
                    "slug": "ridge", "heading": "The ridge", "pinned": true, "summary": "A long day.", "note": "Bring a map.", "kind": "guide", "publishedOn": "2027-03-02",
                    "body": { "$markdown": "Hello rich world." },
                    "author": { "$key": "kari" }, "editor": { "$key": "nora" }, "topics": [ { "$key": "hiking" }, { "$key": "camping" } ],
                    "related": { "$key": "home" }, "hero": { "$key": "photo" }, "credits": { "publisher": { "$key": "press" } },
                    "more": { "kind": "internal", "ref": { "$key": "home" }, "query": "a=1", "anchor": "top" },
                    "parts": [
                      { "type": "byline", "key": "own", "fields": { "text": "Own", "person": { "$key": "kari" } } },
                      { "type": "byline", "key": "lent", "ref": { "$key": "shared" } },
                      { "type": "box", "key": "box", "fields": { "items": [ { "type": "byline", "key": "deep", "fields": { "text": "Deep", "person": { "$key": "nora" } } } ] } } ] } },
                { "create": "essay", "key": "valley", "site": "main", "parent": { "$key": "home" }, "locale": "en", "fields": {
                    "slug": "valley", "heading": "The valley", "kind": "guide", "publishedOn": "2027-02-01", "author": { "$key": "nora" }, "topics": [ { "$key": "hiking" } ] } },
                { "create": "essay", "key": "lake", "site": "main", "parent": { "$key": "home" }, "locale": "en", "fields": {
                    "slug": "lake", "heading": "The lake", "publishedOn": "2027-03-05", "author": { "$key": "nora" } } },
                { "create": "readingSettings", "key": "settings", "site": "main", "fields": { "start": { "$key": "ridge" }, "contact": { "$key": "kari" } } }
              ]
            }
            """)!;
        if (!includeSettings)
        {
            var steps = plan["steps"]!.AsArray();
            steps.Remove(steps.Single(s => (string?)s!["create"] == "readingSettings"));
        }
        (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan })).Expect(HttpStatusCode.OK);
        return host;
    }

    private static Task<SiteReader> OpenAsync(AroniaTestHost host, ReadRequest? request = null, ReadIncludes? includes = null) =>
        host.Services.GetRequiredService<SiteReaders>().OpenAsync(request, includes, Ct).AsTask();

    private static string Escape(string select) => Uri.EscapeDataString(select);

    private static void AssertSame(JsonNode? rest, JsonNode? typed) => Assert.True(JsonNode.DeepEquals(rest, typed), $"REST:\n{rest}\n\nIn process:\n{typed}");

    private static void AssertSameTags(Reply rest, SiteReader site) => Assert.Equal(JsonAssert.Strings(rest.Json["meta"]!["cacheTags"]).OfType<string>(), site.CacheTags);

    [Fact]
    public async Task A_page_by_path_is_its_type_with_everything_rest_returns_for_the_same_selection()
    {
        await using var host = await StartAsync();
        var rest = (await host.Query.GetJson($"sites/main/resolve?path=/en/ridge&select={Escape(ResolveSelect)}")).Expect(HttpStatusCode.OK);
        var site = await OpenAsync(host, includes: Includes);

        var resolved = Assert.IsType<ResolvedPage>(await site.ResolveAsync("/en/ridge", Ct));
        AssertSame(rest.Json["entry"], resolved.Page.Document);
        AssertSameTags(rest, site);
        Assert.False(site.Personal);
        Assert.Equal(("/en/ridge", "en", "en"), (resolved.Path, resolved.Locale, site.Locale));
        var crumb = Assert.Single(resolved.Breadcrumbs);
        Assert.Equal((Id("home"), "gallery", "Home", "/en"), (crumb.Id, crumb.Type, crumb.Title, crumb.Url));
        Assert.Equal((Id("ridge"), "essay", "en", "The ridge", "/en/ridge"), (resolved.Page.Id, resolved.Page.Type, resolved.Page.Locale, resolved.Page.Title, resolved.Page.Url));
        Assert.NotNull(resolved.Page.PublishedAt);

        var essay = Assert.IsType<Essay>(resolved.Page.Entry);
        Assert.Equal(("The ridge", "A long day.", EssayKind.Guide, new DateOnly(2027, 3, 2)), (essay.Heading, essay.Summary, essay.Kind, essay.PublishedOn));
        // The author and, a level deeper, the author's company.
        Assert.Equal((Id("kari"), "Kari", (string?)null), (essay.Author.Id, essay.Author.Title, essay.Author.Url));
        Assert.Equal("Writes.", essay.Author.Entry!.Bio);
        Assert.Equal("Ridge Press", essay.Author.Entry.Company!.Entry!.Name);
        // A reference to any page, with a reference only one page type has.
        Assert.Equal(("Home", "/en", "en"), (essay.Related!.Title, essay.Related.Url, essay.Related.UrlLocale));
        Assert.Equal("Edits.", Assert.IsType<Gallery>(essay.Related.Entry).Curator!.Entry!.Bio);
        // In a plain object.
        Assert.Equal("Ridge Press", essay.Credits.Publisher!.Entry!.Name);
        Assert.Equal(["Hiking", "Camping"], essay.Topics.Select(t => t.Title));
        // The image and the link, as the stub has them.
        var stub = rest.Json["entry"]!["fields"]!["hero"]!;
        Assert.NotNull(stub["createdAt"]);
        Assert.Null(stub["duration"]);
        Assert.Equal(new AssetFile
        {
            Url = (string)stub["url"]!, MediaType = "image/jpeg", Width = 640, Height = 480, CreatedAt = FieldJson.ItemInstant(stub["createdAt"]!),
            Alt = "A ridge", Decorative = true, FocalPoint = new FocalPoint(0.25, 0.75),
        }, essay.Hero!.File);
        Assert.Equal(HttpStatusCode.OK, (await host.Query.GetAsync(new Uri(essay.Hero.File!.Url!, UriKind.RelativeOrAbsolute), Ct)).StatusCode);
        Assert.Equal(("/en?a=1#top", "Home", "en"), (essay.More!.Url, essay.More.Title, essay.More.UrlLocale));

        // Component views' includes: in the entry's own components, a shared one, and one inside another.
        var own = Assert.IsType<Byline>(essay.Parts[0].Value);
        Assert.Equal("Writes.", own.Person!.Entry!.Bio);
        Assert.True(essay.Parts[1].IsShared);
        Assert.Equal((Id("shared"), typeof(Byline)), (essay.Parts[1].SharedEntryId, essay.Parts[1].SharedType));
        var shared = Assert.IsType<Byline>(essay.Parts[1].Value);
        Assert.Equal(("Shared", "Edits."), (shared.Text, shared.Person!.Entry!.Bio));
        var box = Assert.IsType<Box>(essay.Parts[2].Value);
        Assert.Equal("Edits.", Assert.IsType<Byline>(box.Items[0].Value).Person!.Entry!.Bio);
    }

    [Fact]
    public async Task Resolve_takes_a_sub_selection_any_type_with_the_field_accepts_when_two_give_it_different_kinds()
    {
        // 'lead' is text on a gallery and a component on a label; an essay has neither, so either may be what the select means.
        await using var host = await StartAsync();
        var essay = (await host.Query.GetJson($"sites/main/resolve?path=/en/ridge&select={Escape("heading,lead{...quote{text}}")}")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!.AsObject();
        Assert.Equal("The ridge", (string?)essay["heading"]);
        Assert.False(essay.ContainsKey("lead"));
        (await host.Query.GetJson($"entries/{Id("ridge")}?site=main&select={Escape("heading,lead{...quote{text}}")}")).Expect(HttpStatusCode.OK);
        // Refused only when no type that has the field takes it.
        (await host.Query.GetJson($"sites/main/resolve?path=/en/ridge&select={Escape("heading,lead{...nothing{text}}")}")).Problem(HttpStatusCode.BadRequest, "usage", "badSelect");
        // The type found has the field: checked strictly against it.
        (await host.Query.GetJson($"sites/main/resolve?path=/en&select={Escape("heading,lead{...quote{text}}")}")).Problem(HttpStatusCode.BadRequest, "usage", "badSelect");
        Assert.Equal("Home", (string?)(await host.Query.GetJson($"sites/main/resolve?path=/en&select={Escape("heading,lead")}")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["heading"]);
    }

    [Fact]
    public async Task Reading_an_entry_that_wasnt_included_names_the_include_to_add()
    {
        await using var host = await StartAsync();
        static NotIncludedException Missing(Func<object?> read) => Assert.Throws<NotIncludedException>(read);

        // Without any include: the title and URL are there, the entries aren't.
        var plain = await OpenAsync(host);
        var essay = (Essay)Assert.IsType<ResolvedPage>(await plain.ResolveAsync("/en/ridge", Ct)).Page.Entry;
        Assert.Equal("Kari", essay.Author.Title);
        var author = Missing(() => essay.Author.Entry);
        Assert.Equal(["Author"], author.Path);
        Assert.Contains("""Essay.Author wasn't included""", author.Message, StringComparison.Ordinal);
        Assert.Contains("""[Include("Author")] to the template of Essay""", author.Message, StringComparison.Ordinal);
        Assert.Contains("""[Include("Credits", "Publisher")]""", Missing(() => essay.Credits.Publisher!.Entry).Message, StringComparison.Ordinal);
        Assert.Contains("""[Include("Topics")]""", Missing(() => essay.Topics[1].Entry).Message, StringComparison.Ordinal);
        // A component's include belongs on its view, shared or not and however deep it sits.
        foreach (var byline in new[] { essay.Parts[0].Value, essay.Parts[1].Value, ((Box)essay.Parts[2].Value!).Items[0].Value })
        {
            Assert.Contains("""[Include("Person")] to the component view of Byline""", Missing(() => ((Byline)byline!).Person!.Entry).Message, StringComparison.Ordinal);
        }

        // Inside an included entry the include is a longer path; a component view's doesn't reach in there.
        var site = await OpenAsync(host, includes: Includes);
        var whole = (Essay)Assert.IsType<ResolvedPage>(await site.ResolveAsync("/en/ridge", Ct)).Page.Entry;
        var founder = Missing(() => whole.Author.Entry!.Company!.Entry!.Founder!.Entry);
        Assert.Equal(["Author", "Company", "Founder"], founder.Path);
        // Where the includes came from the classes that render the types, the message names the class too.
        Assert.Contains("""to the template of Essay (EssayTemplate)""", founder.Message, StringComparison.Ordinal);
        Assert.Contains("""[Include("Person", "Company")] to the component view of Byline (BylineView)""",
            Missing(() => ((Byline)whole.Parts[0].Value!).Person!.Entry!.Company!.Entry).Message, StringComparison.Ordinal);
        Assert.Contains("""[Include("Author", "Parts", "Person")]""", Missing(() => ((Byline)whole.Author.Entry!.Parts[0].Value!).Person!.Entry).Message, StringComparison.Ordinal);
        // A read by id or a singleton doesn't take the template's includes: the include goes in the read.
        var read = (await site.EntryAsync<Essay>(Id("ridge"), cancellationToken: Ct))!.Entry;
        var byId = Missing(() => read.Author.Entry);
        Assert.Contains("""name it in the read (include: ["Author"])""", byId.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("template", byId.Message, StringComparison.Ordinal);
        var settings = (await site.SingletonAsync<ReadingSettings>(cancellationToken: Ct))!.Entry;
        Assert.Contains("""name it in the read (include: ["Contact"])""", Missing(() => settings.Contact!.Entry).Message, StringComparison.Ordinal);
        // A type without a template of its own names the one for the nearest interface it has.
        var fallback = await OpenAsync(host, includes: ReadIncludes.From([(typeof(IEntry), typeof(EntryTemplate)), (typeof(IPage), typeof(AnyPageTemplate)), (typeof(Essay), typeof(EssayTemplate))]));
        var gallery = (Gallery)Assert.IsType<ResolvedPage>(await fallback.ResolveAsync("/en", Ct)).Page.Entry;
        Assert.Contains("""[Include("Curator")] to the template of Gallery (AnyPageTemplate)""", Missing(() => gallery.Curator!.Entry).Message, StringComparison.Ordinal);
        var ridge = (Essay)Assert.IsType<ResolvedPage>(await fallback.ResolveAsync("/en/ridge", Ct)).Page.Entry;
        Assert.Contains("""to the template of Essay (EssayTemplate)""", Missing(() => ridge.Editor!.Entry).Message, StringComparison.Ordinal);
        // A query says so in its own words.
        var listed = (await site.Query<Essay>().Where(e => e.Kind, EssayKind.Guide).ToListAsync(Ct))[0].Entry;
        Assert.Contains("""add .Include("Author") to the query""", Missing(() => listed.Author.Entry).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Names_that_start_with_an_acronym_and_members_with_a_key_of_their_own_are_read_by_the_manifests_keys()
    {
        await using var host = await StartAsync();
        var plan = JsonNode.Parse($$"""
            {
              "version": 1, "namespace": "{{Ns}}", "changeset": { "title": "Acronyms" }, "publish": true,
              "steps": [
                { "create": "essay", "key": "questions", "site": "main", "parent": { "id": "{{Id("home")}}" }, "locale": "en", "fields": {
                    "slug": "questions", "heading": "Questions", "kind": "faq", "author": { "id": "{{Id("nora")}}" }, "seoAuthor": { "id": "{{Id("kari")}}" } } },
                { "create": "essay", "key": "code", "site": "main", "parent": { "id": "{{Id("home")}}" }, "locale": "en", "fields": {
                    "slug": "code", "heading": "Code", "kind": "csharp", "author": { "id": "{{Id("nora")}}" } } }
              ]
            }
            """)!;
        (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan })).Expect(HttpStatusCode.OK);
        var site = await OpenAsync(host);

        Assert.Equal(Id("code"), Assert.Single(await site.Query<Essay>().Where(e => e.Kind, EssayKind.CSharp).ToListAsync(Ct)).Id);
        var questions = Assert.Single(await site.Query<Essay>().Where(e => e.Kind, EssayKind.FAQ).Include(nameof(Essay.SEOAuthor)).ToListAsync(Ct));
        Assert.Equal((Id("questions"), "Kari"), (questions.Id, questions.Entry.SEOAuthor!.Entry!.Name));

        // The name a missing include is suggested by works as it stands.
        var plain = Assert.Single(await site.Query<Essay>().WhereIn(e => e.Kind, EssayKind.FAQ).ToListAsync(Ct));
        Assert.Contains("""add .Include("SeoAuthor") to the query""", Assert.Throws<NotIncludedException>(() => plain.Entry.SEOAuthor!.Entry).Message, StringComparison.Ordinal);
        Assert.Equal("Kari", Assert.Single(await site.Query<Essay>().Where(e => e.Kind, EssayKind.FAQ).Include("SeoAuthor").ToListAsync(Ct)).Entry.SEOAuthor!.Entry!.Name);
    }

    [Fact]
    public async Task A_field_with_a_visibility_is_null_for_a_reader_it_doesnt_admit_as_rest_leaves_it_out()
    {
        await using var host = await StartAsync();
        var anonymous = await OpenAsync(host);
        var hidden = (await anonymous.EntryAsync<Essay>(Id("ridge"), [], Ct))!;
        var rest = (await host.Query.GetJson($"entries/{Id("ridge")}?site=main")).Expect(HttpStatusCode.OK);
        Assert.False(rest.Json["fields"]!.AsObject().ContainsKey("note"));
        Assert.Null(hidden.Entry.Note);
        Assert.False(hidden.Document["fields"]!.AsObject().ContainsKey("note"));
        Assert.False(anonymous.Personal);
        var listed = await anonymous.Query<Essay>().Where(e => e.Kind, EssayKind.Guide).ToListAsync(Ct);
        Assert.All(listed, e => Assert.Null(e.Entry.Note));

        // A signed-in visitor (in no group) reads it, and the read is personal.
        var signedIn = await OpenAsync(host, new ReadRequest { VisitorGroups = [] });
        var shown = (await signedIn.EntryAsync<Essay>(Id("ridge"), [], Ct))!;
        Assert.Equal("Bring a map.", shown.Entry.Note);
        Assert.True(signedIn.Personal);
        Assert.Equal("Bring a map.", (await signedIn.Query<Essay>().Where(e => e.Kind, EssayKind.Guide).ToListAsync(Ct)).Single(e => e.Id == Id("ridge")).Entry.Note);
    }

    private static async Task HideAsync(AroniaTestHost host, string key, string visibility) =>
        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET visibility = $2 WHERE entry_id = $1::uuid", Id(key).ToString(), visibility);

    [Fact]
    public async Task A_target_that_isnt_live_or_is_hidden_is_null_as_in_rest_and_a_required_one_is_a_reference_to_nothing()
    {
        await using var host = await StartAsync();
        // The gallery's curator and the settings' start are optional: unpublishing the essay takes the latter's target down.
        (await host.Authoring.PostJson($"entries/{Id("ridge")}/unpublish")).Expect(HttpStatusCode.OK);
        var site = await OpenAsync(host, includes: Includes);
        var rest = (await host.Query.GetJson($"sites/main/singletons/readingSettings?select={Escape("*,start{*},contact{*}")}")).Expect(HttpStatusCode.OK);
        var settings = await site.SingletonAsync<ReadingSettings>(include: ["Start", "Contact"], cancellationToken: Ct);
        Assert.Null(rest.Json["fields"]!["start"]);
        Assert.Null(settings!.Entry.Start);
        Assert.Equal("Kari", settings.Entry.Contact!.Entry!.Name);
        AssertSame(Without(rest.Json, "meta"), settings.Document);
        AssertSameTags(rest, site);

        // Nora is for members only: an anonymous reader gets null where she is, and a member gets her.
        await HideAsync(host, "nora", "members");
        var anonymous = await OpenAsync(host, includes: Includes);
        var valley = (await anonymous.EntryAsync<Essay>(Id("valley"), ["Author.Company"], Ct))!;
        var read = (await host.Query.GetJson($"entries/{Id("valley")}?site=main&select={Escape("*,author{*,company{*}}," + PartsSelect)}")).Expect(HttpStatusCode.OK);
        Assert.Null(read.Json["fields"]!["author"]);
        AssertSame(Without(read.Json, "meta"), valley.Document);
        AssertSameTags(read, anonymous);
        // The C# type says the author is never null: a reference to nothing, whose entry was asked for and isn't here.
        Assert.Equal((Guid.Empty, null, null), (valley.Entry.Author.Id, valley.Entry.Author.Title, valley.Entry.Author.Url));
        Assert.Null(valley.Entry.Author.Entry);
        Assert.Null(valley.Entry.Editor);
        // Not asked for is still a mistake, hidden or not.
        Assert.Throws<NotIncludedException>(() => anonymous.EntryAsync<Essay>(Id("valley"), cancellationToken: Ct).GetAwaiter().GetResult()!.Entry.Author.Entry);
        Assert.False(anonymous.Personal);

        var member = await OpenAsync(host, new ReadRequest { VisitorGroups = ["members"] }, Includes);
        Assert.Equal("Edits.", (await member.EntryAsync<Essay>(Id("valley"), ["Author"], Ct))!.Entry.Author.Entry!.Bio);
        Assert.True(member.Personal);
        // Signed in, in no group: not a member.
        var signedIn = await OpenAsync(host, new ReadRequest { VisitorGroups = [] });
        Assert.Null((await signedIn.EntryAsync<Essay>(Id("valley"), ["Author"], Ct))!.Entry.Author.Entry);
        // A direct read of it says restricted (M20-A): signed in, so forbidden rather than a sign-in away.
        var restricted = await Assert.ThrowsAsync<Aronia.Problems.ProblemException>(() => signedIn.EntryAsync<Person>(Id("nora"), cancellationToken: Ct));
        Assert.Equal(("refused", "restricted"), (restricted.Problem.Code.WireName(), restricted.Problem.Reason));
        Assert.True(signedIn.Personal);
    }

    private static JsonObject Without(JsonObject body, string key)
    {
        var copy = (JsonObject)body.DeepClone();
        copy.Remove(key);
        return copy;
    }

    [Fact]
    public async Task A_preview_reads_the_stack_through_the_same_reads()
    {
        await using var host = await StartAsync();
        var cs = await Cs.CreateAsync(host);
        // The shared draft renames the author; the changeset drafts the essay, moves it to a new address and adds a page.
        (await Cs.PatchAsync(host, Id("kari").ToString(), null, new JsonObject { ["name"] = "Kari Nordmann" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, Id("ridge").ToString(), cs, new JsonObject { ["heading"] = "The long ridge", ["slug"] = "long-ridge" }, "en")).Expect(HttpStatusCode.OK);
        var draft = new JsonObject
        {
            ["type"] = "essay", ["site"] = "main", ["parent"] = Id("home").ToString(), ["locale"] = "en", ["changeset"] = cs,
            // A draft may be incomplete: no author yet, and no heading.
            ["fields"] = new JsonObject { ["slug"] = "fjord", ["kind"] = "guide", ["publishedOn"] = "2027-04-01" },
        };
        var fjord = Guid.Parse((string)(await host.Authoring.PostJson("entries", draft)).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!);
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true, cs);
        var with = PreviewTests.With(token);

        var rest = (await host.Query.GetJson($"sites/main/resolve?path=/en/long-ridge&select={Escape(ResolveSelect)}", with)).Expect(HttpStatusCode.OK);
        var site = await OpenAsync(host, new ReadRequest { PreviewToken = token }, Includes);
        Assert.True(site.Scope.Preview && site.Personal);
        var page = Assert.IsType<ResolvedPage>(await site.ResolveAsync("/en/long-ridge", Ct));
        AssertSame(rest.Json["entry"], page.Page.Document);
        AssertSameTags(rest, site);
        var essay = Assert.IsType<Essay>(page.Page.Entry);
        Assert.Equal(("The long ridge", "Kari Nordmann", "Kari Nordmann"), (essay.Heading, essay.Author.Title, essay.Author.Entry!.Name));
        // The image's URL is bound to the preview token, as over HTTP.
        Assert.Contains("&preview=", essay.Hero!.File!.Url, StringComparison.Ordinal);
        // The page's old address goes to the new one, as it will when the changeset publishes.
        Assert.Equal(new ResolvedRedirect("/en/long-ridge", 301, "en"), await site.ResolveAsync("/en/ridge", Ct));

        // A list is of the stack's entries.
        var list = await OpenAsync(host, new ReadRequest { PreviewToken = token }, Includes);
        var listed = (await host.Query.GetJson(
            $"entries?site=main&type=essay&where[kind]=guide&sort=-publishedOn&limit=2&select={Escape("*,author{*}," + PartsSelect)}", with)).Expect(HttpStatusCode.OK);
        var guides = await list.Query<Essay>().Where(e => e.Kind, EssayKind.Guide).OrderByDescending(e => e.PublishedOn).Include(nameof(Essay.Author)).Take(2).ToListAsync(Ct);
        AssertSame(listed.Json["items"], new JsonArray([.. guides.Select(g => g.Document.DeepClone())]));
        AssertSameTags(listed, list);
        Assert.Equal([fjord, Id("ridge")], guides.Select(g => g.Id));
        // What the draft doesn't have yet is empty where the type says it can't be missing.
        Assert.Equal(("", (string?)null, (Person?)null), (guides[0].Entry.Heading, guides[0].Entry.Author.Title, guides[0].Entry.Author.Entry));

        // Published reads see none of it, and a preview token is checked like the Query API checks it.
        Assert.Equal("The ridge", (await (await OpenAsync(host)).EntryAsync<Essay>(Id("ridge"), cancellationToken: Ct))!.Entry.Heading);
        var refused = await Assert.ThrowsAsync<ProblemException>(() => OpenAsync(host, new ReadRequest { PreviewToken = token[..^4] + "0000" }));
        Assert.Equal(ProblemCode.Unauthenticated, refused.Problem.Code);
        var readToken = (string)(await host.Authoring.PostJson("tokens", new JsonObject { ["kind"] = "read", ["name"] = "Server", ["site"] = "main" })).Expect(HttpStatusCode.Created).Json["secret"]!;
        Assert.Equal(ProblemCode.Unauthenticated, (await Assert.ThrowsAsync<ProblemException>(() => OpenAsync(host, new ReadRequest { PreviewToken = readToken }))).Problem.Code);
    }

    [Fact]
    public async Task A_previews_marks_are_in_the_texts_and_nowhere_outside_a_preview()
    {
        await using var host = await StartAsync();
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true);
        var site = await OpenAsync(host, new ReadRequest { PreviewToken = token, Stega = true }, Includes);
        var essay = (Essay)Assert.IsType<ResolvedPage>(await site.ResolveAsync("/en/ridge", Ct)).Page.Entry;
        Assert.NotEqual("The ridge", essay.Heading);
        Assert.Equal("The ridge", Stega.Clean(essay.Heading));
        Assert.Equal("Kari", Stega.Clean(essay.Author.Entry!.Name));
        Assert.Equal(EssayKind.Guide, essay.Kind);
        var published = await OpenAsync(host, new ReadRequest { Stega = true });
        Assert.Equal("The ridge", (await published.EntryAsync<Essay>(Id("ridge"), cancellationToken: Ct))!.Entry.Heading);
    }

    [Fact]
    public async Task A_list_filters_sorts_and_limits_as_the_query_api_does()
    {
        await using var host = await StartAsync();

        async Task<List<string?>> Titles(Func<SiteQuery<Essay>, SiteQuery<Essay>> build, string query)
        {
            var site = await OpenAsync(host);
            var rest = (await host.Query.GetJson("entries?site=main&type=essay&" + query)).Expect(HttpStatusCode.OK);
            var typed = await build(site.Query<Essay>()).ToListAsync(Ct);
            AssertSame(rest.Json["items"], new JsonArray([.. typed.Select(t => t.Document.DeepClone())]));
            AssertSameTags(rest, site);
            return [.. typed.Select(t => t.Title)];
        }

        Assert.Equal(["The ridge", "The valley"], await Titles(q => q.Where(e => e.Kind, EssayKind.Guide).OrderByDescending(e => e.PublishedOn).Take(3), "where[kind]=guide&sort=-publishedOn&limit=3"));
        Assert.Equal(["The ridge", "The lake"], await Titles(q => q.Where(e => e.PublishedOn, Is.AtLeast, new DateOnly(2027, 3, 1)).OrderBy(e => e.PublishedOn),
            "where[publishedOn][gte]=2027-03-01&sort=publishedOn"));
        // Every filter has to hold, two on one field too.
        Assert.Equal(["The ridge"], await Titles(q => q.Where(e => e.PublishedOn, Is.GreaterThan, new DateOnly(2027, 2, 1)).Where(e => e.PublishedOn, Is.LessThan, new DateOnly(2027, 3, 5)),
            "where[publishedOn][gt]=2027-02-01&where[publishedOn][lt]=2027-03-05"));
        Assert.Equal(["The lake", "The valley"], await Titles(q => q.Where(e => e.Author, new Ref<Person>(Id("nora"))).OrderBy("title"), $"where[author]={Id("nora")}&sort=title"));
        Assert.Equal(["The ridge"], await Titles(q => q.WhereContains(e => e.Topics, Id("hiking"), Id("camping")), $"where[topics][contains]={Id("hiking")},{Id("camping")}"));
        Assert.Equal(["The lake"], await Titles(q => q.WhereIn(e => e.Kind, EssayKind.Story).OrderBy(e => e.Kind).OrderBy("title"), "where[kind][in]=story&sort=kind,title"));
        Assert.Equal(["The lake", "The valley"], await Titles(q => q.Where(e => e.Editor, null).OrderBy("title"), "where[editor][exists]=false&sort=title"));
        Assert.Equal(["The ridge"], await Titles(q => q.Where(e => e.Editor, Is.NotEqualTo, null), "where[editor][exists]=true"));
        Assert.Equal(["The ridge"], await Titles(q => q.WhereExists(e => e.Editor), "where[editor][exists]=true"));
        Assert.Equal(["The ridge"], await Titles(q => q.Where(e => e.Heading, Is.ContainingText, "RIDGE").OrderBy("title"), "where[heading][containsText]=RIDGE&sort=title"));
        Assert.Equal(["The lake", "The ridge", "The valley"], await Titles(q => q.Where(e => e.Heading, Is.StartingWith, "the").OrderBy("title"), "where[heading][startsWith]=the&sort=title"));
        Assert.Equal(["The lake", "The ridge", "The valley"], await Titles(q => q.Where("parent", Id("home")).OrderBy("title"), $"where[parent]={Id("home")}&sort=title"));

        // Over an interface: every page type, each item its own C# type.
        var pages = await (await OpenAsync(host)).Query<IPage>().OrderBy("title").ToListAsync(Ct);
        Assert.Equal([typeof(Gallery), typeof(Essay), typeof(Essay), typeof(Essay)], pages.Select(p => p.Entry.GetType()));

        // The engine's own refusals, not new ones.
        async Task<string?> Refused(Func<SiteQuery<Essay>, SiteQuery<Essay>> build) =>
            (await Assert.ThrowsAsync<ProblemException>(async () => await build((await OpenAsync(host)).Query<Essay>()).ToListAsync(Ct))).Problem.Reason;
        // ARN0038 reports these at build time; this checks what a build that ignores it gets.
#pragma warning disable ARN0038
        Assert.Equal("notFilterable", await Refused(q => q.Where(e => e.Summary, "A long day.")));
        Assert.Equal("notFilterable", await Refused(q => q.Where(e => e.Kind, Is.StartingWith, EssayKind.Guide)));
        Assert.Equal("notSortable", await Refused(q => q.OrderBy(e => e.Summary)));
#pragma warning restore ARN0038
        Assert.Equal("badInput", await Refused(q => q.Take(501)));
    }

    [Fact]
    public async Task A_list_skips_entries_and_reads_the_total_as_the_query_api_does()
    {
        await using var host = await StartAsync();
        var site = await OpenAsync(host);
        var rest = (await host.Query.GetJson("entries?site=main&type=essay&sort=title&limit=1&offset=1&count=exact")).Expect(HttpStatusCode.OK);
        var page = await site.Query<Essay>().OrderBy("title").Skip(1).Take(1).WithTotal().ToPageAsync(Ct);
        AssertSame(rest.Json["items"], new JsonArray([.. page.Items.Select(e => e.Document.DeepClone())]));
        Assert.Equal((int)rest.Json["total"]!, page.Total);
        Assert.Equal((string?)rest.Json["next"], page.Next);
        Assert.Equal(["The ridge"], page.Items.Select(e => e.Title));

        // Past the end: none, with the real total.
        var pastRest = (await host.Query.GetJson("entries?site=main&type=essay&sort=title&limit=1&offset=3&count=exact")).Expect(HttpStatusCode.OK);
        var past = await site.Query<Essay>().OrderBy("title").Skip(3).Take(1).WithTotal().ToPageAsync(Ct);
        Assert.Empty(past.Items);
        Assert.Equal((int)pastRest.Json["total"]!, past.Total);
        Assert.Null(past.Next);

        // Projected, with the cut document and the selector's value.
        const string select = "heading,summary";
        var projectedRest = (await host.Query.GetJson($"entries?site=main&type=essay&sort=title&limit=1&offset=2&count=exact&select={Uri.EscapeDataString(select)}")).Expect(HttpStatusCode.OK);
        var projected = await site.Query<Essay>().OrderBy("title").Skip(2).Take(1).Select(e => new { e.Heading, e.Summary }).WithTotal().ToPageAsync(Ct);
        AssertSame(projectedRest.Json["items"], new JsonArray([.. projected.Items.Select(i => i.Document.DeepClone())]));
        Assert.Equal((int)projectedRest.Json["total"]!, projected.Total);
        Assert.Equal((string?)projectedRest.Json["next"], projected.Next);
        Assert.Equal("The valley", Assert.Single(projected.Items).Value.Heading);

        // Skip and After are refused together, and negative offsets are badInput.
        var together = await Assert.ThrowsAsync<ProblemException>(() => site.Query<Essay>().Skip(1).After("x").ToListAsync(Ct));
        Assert.Equal("badInput", together.Problem.Reason);
        Assert.Equal("/offset", Assert.Single(together.Problem.Errors).Pointer);
        var negative = await Assert.ThrowsAsync<ProblemException>(() => site.Query<Essay>().Skip(-1).ToListAsync(Ct));
        Assert.Equal("badInput", negative.Problem.Reason);
        Assert.Equal("/offset", Assert.Single(negative.Problem.Errors).Pointer);

        // MaxOffset holds for typed reads too.
        await using var bounded = await StartAsync(new Dictionary<string, string?> { ["Aronia:Query:MaxOffset"] = "2" });
        var boundedSite = await OpenAsync(bounded);
        Assert.Equal(3, (await boundedSite.Query<Essay>().OrderBy("title").Skip(2).Take(1).WithTotal().ToPageAsync(Ct)).Total);
        var over = await Assert.ThrowsAsync<ProblemException>(() => boundedSite.Query<Essay>().Skip(3).ToListAsync(Ct));
        Assert.Equal("badInput", over.Problem.Reason);
        Assert.Equal("/offset", Assert.Single(over.Problem.Errors).Pointer);
    }

    [Fact]
    public async Task Sorting_by_title_uses_the_entry_title_when_a_type_has_its_own_unsortable_title_field()
    {
        await using var host = await StartAsync();
        var site = await OpenAsync(host);
        var rest = (await host.Query.GetJson("entries?site=main&type=bulletin&sort=title")).Expect(HttpStatusCode.OK);
        var typed = await site.Query<Bulletin>().OrderBy("title").ToListAsync(Ct);
        AssertSame(rest.Json["items"], new JsonArray([.. typed.Select(t => t.Document.DeepClone())]));
        Assert.Equal(["Alpha", "Beta", "Gamma"], typed.Select(t => t.Title));
        Assert.Equal(["Zebra", "Aardvark", null], typed.Select(t => t.Entry.Title));
    }

    [Fact]
    public async Task A_list_below_a_page_at_any_depth_is_the_query_apis()
    {
        await using var host = await StartAsync();
        var plan = JsonNode.Parse($$"""
            {
              "version": 1, "namespace": "{{Ns}}", "changeset": { "title": "Deeper" }, "publish": true,
              "steps": [ { "create": "essay", "key": "summit", "site": "main", "parent": { "$key": "ridge" }, "locale": "en",
                "fields": { "slug": "summit", "heading": "The summit", "author": { "$key": "nora" } } } ]
            }
            """)!;
        (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan })).Expect(HttpStatusCode.OK);

        async Task<List<string?>> Titles(Func<SiteQuery<Essay>, SiteQuery<Essay>> build, string query)
        {
            var site = await OpenAsync(host);
            var rest = (await host.Query.GetJson("entries?site=main&type=essay&" + query)).Expect(HttpStatusCode.OK);
            var typed = await build(site.Query<Essay>()).ToListAsync(Ct);
            AssertSame(rest.Json["items"], new JsonArray([.. typed.Select(t => t.Document.DeepClone())]));
            return [.. typed.Select(t => t.Title)];
        }

        // The parent's children only, and every page below the ancestor.
        Assert.Equal(["The lake", "The ridge", "The valley"], await Titles(q => q.Where("parent", Id("home")).OrderBy("title"), $"where[parent]={Id("home")}&sort=title"));
        Assert.Equal(["The lake", "The ridge", "The summit", "The valley"],
            await Titles(q => q.Where("ancestor", Id("home")).OrderBy("title"), $"where[ancestor]={Id("home")}&sort=title"));
        Assert.Equal(["The summit"], await Titles(q => q.Where("ancestor", Id("ridge")), $"where[ancestor]={Id("ridge")}"));
    }

    [Fact]
    public async Task A_list_in_a_locale_keeps_only_what_has_that_locale_when_it_filters_on_it()
    {
        await using var host = await StartAsync();
        (await host.Authoring.PostJson($"entries/{Id("home")}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en" })).Expect(HttpStatusCode.Created);
        (await Cs.PatchAsync(host, Id("home").ToString(), null, new JsonObject { ["heading"] = "Hjem" }, "nb")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{Id("home")}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);

        var site = await OpenAsync(host, new ReadRequest { Locale = "nb" });
        // The fallback chain serves the English pages too; filtering on the locale leaves them out.
        Assert.Equal([("Hjem", "nb"), ("The lake", "en"), ("The ridge", "en"), ("The valley", "en")],
            (await site.Query<IPage>().OrderBy("title").ToListAsync(Ct)).Select(p => (p.Title, p.Locale)));
        var rest = (await host.Query.GetJson("entries?site=main&type=gallery,essay&locale=nb&where[locale]=nb")).Expect(HttpStatusCode.OK);
        var typed = await site.Query<IPage>().Where("locale", "nb").ToListAsync(Ct);
        Assert.Equal(rest.Json["items"]!.AsArray().Select(i => ((string)i!["id"]!, (string)i["locale"]!)), typed.Select(t => (t.Id.ToString(), t.Locale)));
        Assert.Equal([("Hjem", "nb")], typed.Select(p => (p.Title, p.Locale)));
    }

    [Fact]
    public async Task A_page_with_its_total_counts_every_match_as_the_query_api_does()
    {
        await using var host = await StartAsync();
        var site = await OpenAsync(host);
        var rest = (await host.Query.GetJson("entries?site=main&type=essay&sort=title&limit=2&count=exact")).Expect(HttpStatusCode.OK);
        var page = await site.Query<Essay>().OrderBy("title").Take(2).WithTotal().ToPageAsync(Ct);
        AssertSame(rest.Json["items"], new JsonArray([.. page.Items.Select(t => t.Document.DeepClone())]));
        AssertSameTags(rest, site);
        Assert.Equal((int)rest.Json["total"]!, page.Total);
        Assert.Equal(3, page.Total);
        // Every page has the same total, and a filter counts what it keeps.
        Assert.Equal(3, (await site.Query<Essay>().OrderBy("title").Take(2).After(page.Next).WithTotal().ToPageAsync(Ct)).Total);
        Assert.Equal(2, (await site.Query<Essay>().Where(e => e.Kind, EssayKind.Guide).Take(1).WithTotal().ToPageAsync(Ct)).Total);
        Assert.Equal(0, (await site.Query<Essay>().Where(e => e.Kind, EssayKind.Story).Where(e => e.Editor, Is.NotEqualTo, null).WithTotal().ToPageAsync(Ct)).Total);
        // Without asking, there is no count.
        Assert.Null((await site.Query<Essay>().ToPageAsync(Ct)).Total);
    }

    [Fact]
    public async Task Counts_by_a_fields_values_are_the_query_apis_with_the_values_types()
    {
        await using var host = await StartAsync();

        async Task<ValueCounts<TValue>> Counts<TValue>(Func<SiteQuery<Essay>, Task<ValueCounts<TValue>>> count, string query)
        {
            var site = await OpenAsync(host);
            var rest = (await host.Query.GetJson("entries/counts?site=main&type=essay&" + query)).Expect(HttpStatusCode.OK);
            var typed = await count(site.Query<Essay>());
            Assert.Equal(rest.Json["items"]!.AsArray().Select(i => (int)i!["count"]!), typed.Items.Select(i => i.Count));
            Assert.Equal((bool)rest.Json["more"]!, typed.More);
            AssertSameTags(rest, site);
            return typed;
        }

        var topics = await Counts(q => q.CountByAsync(e => e.Topics, cancellationToken: Ct), "by=topics");
        Assert.Equal([("Hiking", Id("hiking"), 2), ("Camping", Id("camping"), 1)], topics.Items.Select(i => (i.Value.Title, i.Value.Id, i.Count)));
        // The target's fields aren't read with a count, and the reference says so.
        Assert.Contains("Topics", Assert.Throws<NotIncludedException>(() => topics.Items[0].Value.Entry).Message);

        var kinds = await Counts(q => q.CountByAsync(e => e.Kind, cancellationToken: Ct), "by=kind");
        Assert.Equal([new(EssayKind.Guide, 2), new(EssayKind.Story, 1)], kinds.Items);
        var authors = await Counts(q => q.CountByAsync(e => e.Author, limit: 1, Ct), "by=author&limit=1");
        Assert.Equal(("Nora", 2), (Assert.Single(authors.Items).Value.Title, authors.Items[0].Count));
        Assert.True(authors.More);
        // Entries without a value aren't counted, and the query's filters hold.
        Assert.Equal(["Nora"], (await Counts(q => q.CountByAsync(e => e.Editor, cancellationToken: Ct), "by=editor")).Items.Select(i => i.Value.Title));
        var stories = await Counts(q => q.Where(e => e.Kind, EssayKind.Guide).CountByAsync(e => e.Author, cancellationToken: Ct), "by=author&where[kind]=guide");
        Assert.Equal([1, 1], stories.Items.Select(i => i.Count));

        var reader = await OpenAsync(host);
        await Assert.ThrowsAsync<ProblemException>(() => reader.Query<Essay>().CountByAsync(e => e.Kind, limit: 501, Ct));

        // A field the reader doesn't get isn't counted for them either, and for who does, the answer is theirs alone.
        (await host.Query.GetJson("entries/counts?site=main&type=essay&by=pinned")).Problem(HttpStatusCode.BadRequest, "usage", "fieldHidden");
        await Assert.ThrowsAsync<ProblemException>(() => reader.Query<Essay>().CountByAsync(e => e.Pinned, cancellationToken: Ct));
        Assert.False(reader.Personal);
        var signedIn = await OpenAsync(host, new ReadRequest { VisitorGroups = [] });
        Assert.Equal([new(true, 1)], (await signedIn.Query<Essay>().CountByAsync(e => e.Pinned, cancellationToken: Ct)).Items);
        Assert.True(signedIn.Personal);
    }

    [Fact]
    public async Task A_list_filters_on_the_entries_ids_as_the_query_api_does()
    {
        await using var host = await StartAsync();

        async Task<List<string?>> Titles(Func<SiteQuery<Essay>, SiteQuery<Essay>> build, string query)
        {
            var site = await OpenAsync(host);
            var rest = (await host.Query.GetJson("entries?site=main&type=essay&" + query)).Expect(HttpStatusCode.OK);
            var typed = await build(site.Query<Essay>()).ToListAsync(Ct);
            AssertSame(rest.Json["items"], new JsonArray([.. typed.Select(t => t.Document.DeepClone())]));
            AssertSameTags(rest, site);
            return [.. typed.Select(t => t.Title)];
        }

        Assert.Equal(["The ridge"], await Titles(q => q.Where("id", Id("ridge")), $"where[id]={Id("ridge")}"));
        Assert.Equal(["The lake", "The valley"], await Titles(q => q.Where("id", Is.NotEqualTo, Id("ridge")).OrderBy("title"), $"where[id][ne]={Id("ridge")}&sort=title"));
        // A list of ids as it comes, and ids one by one.
        List<Guid> listed = [Id("ridge"), Id("lake")];
        Assert.Equal(["The lake", "The ridge"], await Titles(q => q.WhereIn("id", listed).OrderBy("title"), $"where[id][in]={Id("ridge")},{Id("lake")}&sort=title"));
        Assert.Equal(["The lake", "The ridge"], await Titles(q => q.WhereIn("id", Id("ridge"), Id("lake"), Id("kari")).OrderBy("title"),
            $"where[id][in]={Id("ridge")},{Id("lake")},{Id("kari")}&sort=title"));
        Assert.Equal(["The valley"], await Titles(q => q.Where("id", Is.NotEqualTo, Id("ridge")).Where("id", Is.NotEqualTo, Id("lake")),
            $"where[id][nin]={Id("ridge")},{Id("lake")}"));

        // A string is one value, not its characters, and a content field is named with a lambda.
        var reader = await OpenAsync(host);
        Assert.Equal(3, (await reader.Query<Essay>().WhereIn("locale", "en").ToListAsync(Ct)).Count);
        Assert.Throws<ArgumentException>(() => reader.Query<Essay>().WhereIn("kind", "guide"));

        // An id is an id, and 'in' takes at most 100 of them.
        var refused = (await host.Query.GetJson("entries?site=main&type=essay&where[id]=ridge")).Expect(HttpStatusCode.BadRequest);
        Assert.Equal("badInput", (string?)refused.Json["reason"]);
        Assert.Equal("notFilterable", (string?)(await host.Query.GetJson("entries?site=main&type=essay&where[id][gt]=" + Id("ridge"))).Expect(HttpStatusCode.BadRequest).Json["reason"]);
        var many = Enumerable.Range(0, 101).Select(_ => Guid.NewGuid()).ToList();
        Assert.Equal("badInput", (await Assert.ThrowsAsync<ProblemException>(async () => await (await OpenAsync(host)).Query<Essay>().WhereIn("id", many).ToListAsync(Ct))).Problem.Reason);
    }

    [Fact]
    public async Task Entries_by_id_come_in_the_order_given_with_what_isnt_there_left_out()
    {
        await using var host = await StartAsync();
        var site = await OpenAsync(host, new ReadRequest { Locale = "en" });

        // The tree's children, whole, in the editors' order: one read for the tree and one for the entries.
        var children = (await site.TreeAsync(Id("home"), depth: 1, cancellationToken: Ct)).Items.Where(i => i.Depth == 1).Select(i => i.Id).ToList();
        var essays = await site.EntriesAsync<Essay>(children, ["Author.Company"], Ct);
        Assert.Equal(children, essays.Select(e => e.Id));
        Assert.Equal(["The ridge", "The valley", "The lake"], essays.Select(e => e.Title));
        Assert.Equal("Ridge Press", essays[0].Entry.Author.Entry!.Company!.Entry!.Name);

        // The documents are the Query API's for the same selection.
        var rest = (await host.Query.GetJson($"entries?site=main&type=essay&locale=en&where[id][in]={string.Join(",", children)}&select=*,author{{*,company{{*}}}}")).Expect(HttpStatusCode.OK);
        var byId = rest.Json["items"]!.AsArray().ToDictionary(i => Guid.Parse((string)i!["id"]!), i => i);
        foreach (var essay in essays)
        {
            AssertSame(byId[essay.Id], essay.Document);
        }

        // An id that names nothing, another type's entry or a repeat is left out, and every id's tag is kept.
        var missing = Guid.CreateVersion7();
        var later = await OpenAsync(host);
        var some = await later.EntriesAsync<Essay>([Id("lake"), missing, Id("kari"), Id("ridge"), Id("lake")], cancellationToken: Ct);
        Assert.Equal([Id("lake"), Id("ridge")], some.Select(e => e.Id));
        Assert.Contains($"e:{missing}", later.CacheTags);
        Assert.Contains($"e:{Id("kari")}", later.CacheTags);
        Assert.Contains("l:main:essay:en", later.CacheTags);

        // Over an interface, each its own type; none asked for is none read.
        Assert.Equal([typeof(Person), typeof(Essay)], (await later.EntriesAsync<IEntry>([Id("kari"), Id("ridge")], cancellationToken: Ct)).Select(e => e.Entry.GetType()));
        Assert.Empty(await later.EntriesAsync<Essay>([], cancellationToken: Ct));

        // A reader who isn't admitted gets a list without it, where EntryAsync says restricted.
        await HideAsync(host, "valley", "members");
        var anonymous = await OpenAsync(host);
        Assert.Equal([Id("ridge"), Id("lake")], (await anonymous.EntriesAsync<Essay>(children, cancellationToken: Ct)).Select(e => e.Id));
        Assert.Equal("restricted", (await Assert.ThrowsAsync<ProblemException>(() => anonymous.EntryAsync<Essay>(Id("valley"), cancellationToken: Ct))).Problem.Reason);
        var member = await OpenAsync(host, new ReadRequest { VisitorGroups = ["members"] });
        Assert.Equal(children, (await member.EntriesAsync<Essay>(children, cancellationToken: Ct)).Select(e => e.Id));

        // More ids than the engine's 'in' takes are read in parts, up to a page of the tree; more than that is refused.
        var many = Enumerable.Range(0, 150).Select(_ => Guid.NewGuid()).ToList();
        many[5] = Id("ridge");
        many[120] = Id("lake");
        Assert.Equal([Id("ridge"), Id("lake")], (await site.EntriesAsync<Essay>(many, cancellationToken: Ct)).Select(e => e.Id));
        Assert.Equal("badInput", (await Assert.ThrowsAsync<ProblemException>(() => site.EntriesAsync<Essay>([.. Enumerable.Range(0, 501).Select(_ => Guid.NewGuid())], cancellationToken: Ct))).Problem.Reason);
    }

    [Fact]
    public async Task Entries_by_id_read_in_parts_no_larger_than_a_page()
    {
        await using var host = await StartAsync(new Dictionary<string, string?> { ["Aronia:Query:MaxLimit"] = "2" });
        var site = await OpenAsync(host, new ReadRequest { Locale = "en" });
        Assert.Equal([Id("lake"), Id("valley")], (await site.EntriesAsync<Essay>([Id("lake"), Id("valley")], cancellationToken: Ct)).Select(e => e.Id));
        Assert.Equal("badInput", (await Assert.ThrowsAsync<ProblemException>(() => site.EntriesAsync<Essay>([Id("lake"), Id("valley"), Id("ridge")], cancellationToken: Ct))).Problem.Reason);
    }

    [Fact]
    public async Task The_tree_is_the_query_apis_in_the_editors_order()
    {
        await using var host = await StartAsync();
        var rest = (await host.Query.GetJson($"sites/main/tree?root={Id("home")}&depth=1&select=sys")).Expect(HttpStatusCode.OK);
        var site = await OpenAsync(host, new ReadRequest { Locale = "en" });
        var tree = await site.TreeAsync(Id("home"), depth: 1, cancellationToken: Ct);
        AssertSameTags(rest, site);
        Assert.Equal(rest.Json["items"]!.AsArray().Select(i => ((string)i!["id"]!, (string)i["type"]!, (string?)i["sys"]!["title"], (string?)i["sys"]!["url"], (int)i["depth"]!, (bool)i["hasChildren"]!)),
            tree.Items.Select(i => (i.Id.ToString(), i.Type, i.Title, i.Url, i.Depth, i.HasChildren)));
        Assert.Equal([(Id("home"), (Guid?)null, "en", 0), (Id("ridge"), Id("home"), "en", 1), (Id("valley"), Id("home"), "en", 1), (Id("lake"), Id("home"), "en", 1)],
            tree.Items.Select(i => (i.Id, i.ParentId, i.UrlLocale!, i.Depth)));
        Assert.Null(tree.Next);

        // From the site's root in pieces, and from a page that isn't there.
        var first = await site.TreeAsync(limit: 2, cancellationToken: Ct);
        Assert.Equal(["Home", "The ridge"], first.Items.Select(i => i.Title));
        Assert.Equal(["The valley", "The lake"], (await site.TreeAsync(limit: 2, after: first.Next, cancellationToken: Ct)).Items.Select(i => i.Title));
        Assert.Empty((await site.TreeAsync(Guid.NewGuid(), cancellationToken: Ct)).Items);
    }

    [Fact]
    public async Task A_locale_falls_back_and_the_resolved_paths_locale_is_the_one_read_in()
    {
        await using var host = await StartAsync();
        (await host.Authoring.PostJson($"entries/{Id("home")}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en" })).Expect(HttpStatusCode.Created);
        (await Cs.PatchAsync(host, Id("home").ToString(), null, new JsonObject { ["heading"] = "Hjem" }, "nb")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{Id("home")}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);

        var site = await OpenAsync(host, includes: Includes);
        var home = Assert.IsType<ResolvedPage>(await site.ResolveAsync("/nb", Ct));
        Assert.Equal(("Hjem", "nb", "nb"), (home.Page.Title, home.Locale, site.Locale));
        Assert.Equal("/en", home.Page.Alternates["en"]);
        // Later reads are Norwegian: the essays have no Norwegian, so they come in English, and the home page doesn't.
        var rest = (await host.Query.GetJson($"entries/{Id("ridge")}?site=main&locale=nb&select={Escape(EssaySelect)}")).Expect(HttpStatusCode.OK);
        var ridge = (await site.EntryAsync<Essay>(Id("ridge"), ["Author.Company", "Related.Curator", "Credits.Publisher"], Ct))!;
        AssertSame(Without(rest.Json, "meta"), ridge.Document);
        Assert.Equal(("en", "nb"), (ridge.Locale, ridge.RequestedLocale));
        Assert.Equal([("The lake", "en"), ("The ridge", "en"), ("The valley", "en")], (await site.Query<Essay>().OrderBy("title").ToListAsync(Ct)).Select(e => (e.Title, e.Locale)));
        Assert.Equal("Hjem", (await site.EntryAsync<Gallery>(Id("home"), cancellationToken: Ct))!.Title);
        // A locale the request names wins over the path's.
        var english = await OpenAsync(host, new ReadRequest { Locale = "en" });
        Assert.Equal("Home", (await english.EntryAsync<Gallery>(Id("home"), cancellationToken: Ct))!.Title);
    }

    [Fact]
    public async Task A_fallback_documents_references_resolve_in_the_locale_read()
    {
        await using var host = await StartAsync();
        // The home gallery (the target) is live in both locales, the ridge essay (the source) in en only.
        (await host.Authoring.PostJson($"entries/{Id("home")}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en" })).Expect(HttpStatusCode.Created);
        (await Cs.PatchAsync(host, Id("home").ToString(), null, new JsonObject { ["slug"] = "hjem", ["heading"] = "Hjem" }, "nb")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{Id("home")}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);

        var site = await OpenAsync(host, request: new ReadRequest { Locale = "nb" }, includes: Includes);
        var rest = (await host.Query.GetJson($"entries/{Id("ridge")}?site=main&locale=nb&select={Escape(EssaySelect)}")).Expect(HttpStatusCode.OK);
        var ridge = (await site.EntryAsync<Essay>(Id("ridge"), ["Author.Company", "Related.Curator", "Credits.Publisher"], Ct))!;
        AssertSame(Without(rest.Json, "meta"), ridge.Document);
        Assert.Equal(("en", "nb"), (ridge.Locale, ridge.RequestedLocale));
        var essay = ridge.Entry;
        Assert.Equal(("Hjem", "/nb", "nb"), (essay.Related!.Title, essay.Related.Url, essay.Related.UrlLocale));
        Assert.Equal("Hjem", Assert.IsType<Gallery>(essay.Related.Entry).Heading);
        Assert.Equal(("/nb?a=1#top", "Hjem", "nb"), (essay.More!.Url, essay.More.Title, essay.More.UrlLocale));
    }

    [Fact]
    public async Task What_isnt_there_is_nothing_and_its_tags_are_kept()
    {
        await using var host = await StartAsync();
        var site = await OpenAsync(host);
        var nothing = Assert.IsType<ResolvedNothing>(await site.ResolveAsync("/en/none", Ct));
        Assert.False(nothing.Gone);
        Assert.Null(await site.EntryAsync<Essay>(Guid.CreateVersion7(), cancellationToken: Ct));
        // Another type's entry isn't an essay, with an include only essays have too.
        Assert.Null(await site.EntryAsync<Essay>(Id("kari"), ["Related"], Ct));
        Assert.Equal("Kari", (await site.EntryAsync<IEntry>(Id("kari"), cancellationToken: Ct))!.Title);
        Assert.Contains("r:main:en", site.CacheTags);
        // A standalone component is an entry too.
        var shared = (await site.EntryAsync<Byline>(Id("shared"), ["Person"], Ct))!;
        Assert.Equal("Edits.", shared.Entry.Person!.Entry!.Bio);
        Assert.Equal("Shared", (await (await OpenAsync(host, includes: Includes)).EntryAsync<IPart>(Id("shared"), cancellationToken: Ct))!.Title);

        (await host.Authoring.PostJson($"entries/{Id("settings")}/unpublish")).Expect(HttpStatusCode.OK);
        var later = await OpenAsync(host);
        Assert.Null(await later.SingletonAsync<ReadingSettings>(cancellationToken: Ct));
        Assert.Contains("s:main", later.CacheTags);
        Assert.Contains("l:main:readingSettings:en", later.CacheTags);

        await Assert.ThrowsAsync<InvalidOperationException>(() => later.SingletonAsync<Essay>(cancellationToken: Ct));
        Assert.Equal(ProblemCode.NotFound, (await Assert.ThrowsAsync<ProblemException>(() => OpenAsync(host, new ReadRequest { Site = "other" }))).Problem.Code);
    }

    [Fact]
    public async Task A_singleton_read_before_its_first_publish_has_the_tag_that_publish_emits()
    {
        await using var host = await StartAsync(includeSettings: false);
        var site = await OpenAsync(host, new ReadRequest { Locale = "en" });
        Assert.Null(await site.SingletonAsync<ReadingSettings>(cancellationToken: Ct));
        Assert.Contains("s:main", site.CacheTags);
        Assert.Contains("l:main:readingSettings:en", site.CacheTags);

        var id = (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "readingSettings", ["site"] = "main", ["fields"] = new JsonObject(),
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.events WHERE type = 'entry.published' AND entry_id = $1::uuid AND $2 = ANY(cache_tags)", id, "l:main:readingSettings:en"));
    }

    [Fact]
    public async Task An_include_that_names_no_reference_is_refused_with_the_reason()
    {
        await using var host = await StartAsync();
        var readers = host.Services.GetRequiredService<SiteReaders>();
        readers.Check(Includes);
        string Refused(Type model, params string[] path) =>
            Assert.Throws<ArgumentException>(() => readers.Check(new ReadIncludes([new DeclaredInclude(model, path)]))).Message;

        Assert.Equal("""The include ("Writer") of Essay can't be read: Essay has no property 'Writer'.""", Refused(typeof(Essay), "Writer"));
        Assert.Contains("Person has no property 'Employer'", Refused(typeof(Essay), "Author", "Employer"), StringComparison.Ordinal);
        Assert.Contains("carries its file", Refused(typeof(Essay), "Hero"), StringComparison.Ordinal);
        Assert.Contains("carries its URL and title", Refused(typeof(Essay), "More"), StringComparison.Ordinal);
        Assert.Contains("plain object", Refused(typeof(Essay), "Credits"), StringComparison.Ordinal);
        Assert.Contains("holds components", Refused(typeof(Essay), "Parts"), StringComparison.Ordinal);
        Assert.Contains("isn't a reference", Refused(typeof(Essay), "Heading"), StringComparison.Ordinal);
        Assert.Contains("names no reference", Refused(typeof(Essay)), StringComparison.Ordinal);
        // A page has a slug, but no property for it.
        Assert.Contains("no property 'Slug'", Refused(typeof(Essay), "Slug"), StringComparison.Ordinal);
        Assert.Contains("more than 3 references deep", Refused(typeof(Essay), "Author", "Company", "Founder", "Company"), StringComparison.Ordinal);
        Assert.Contains("isn't a content type", Refused(typeof(string), "Length"), StringComparison.Ordinal);
        // A read checks what it is given the same way.
        var site = readers.Open(new ReadScope(ReadSource.Published, ReadingSite.Definition, Reader.Anonymous), cancellationToken: Ct);
        await Assert.ThrowsAsync<ArgumentException>(() => site.EntryAsync<Essay>(Id("ridge"), ["Writer"], Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => site.Query<Essay>().Include("Writer").ToListAsync(Ct));
    }

    [Fact]
    public async Task What_was_read_writes_back_without_what_the_read_resolved()
    {
        await using var host = await StartAsync();
        var site = await OpenAsync(host, includes: Includes);
        var essay = (Essay)Assert.IsType<ResolvedPage>(await site.ResolveAsync("/en/ridge", Ct)).Page.Entry;
        var info = ReadingModel.Model.Find<Essay>()!;
        var fields = info.ToFields(essay);
        var text = fields.ToJsonString();
        foreach (var resolved in new[] { "Ridge Press", "Writes.", "Edits.", "Shared", "\"url\"", "\"sys\"" })
        {
            Assert.DoesNotContain(resolved, text, StringComparison.Ordinal);
        }
        // Sent back, it changes nothing.
        fields["slug"] = "ridge";
        var reply = (await host.Authoring.PatchJson($"entries/{Id("ridge")}", new JsonObject { ["locale"] = "en", ["set"] = fields })).Expect(HttpStatusCode.OK);
        Assert.True((bool)reply.Json["unchanged"]!, reply.Json.ToJsonString());
    }

    [Fact]
    public async Task While_a_schema_plan_is_pending_reads_are_the_codes_types_over_the_applied_schema()
    {
        var host = await StartAsync();
        try
        {
            // The database applied an older manifest: three fields had other names, and one the code no longer has waits
            // to be pruned, which a start never does by itself.
            var manifest = JsonNode.Parse(ReadingModel.ManifestJson)!.AsObject();
            JsonArray Fields(string type) => manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == type)!["fields"]!.AsArray();
            async Task Rename(string type, string from, string to)
            {
                var field = (JsonObject)Fields(type).Single(f => (string?)f!["key"] == from)!;
                field["key"] = to;
                field.Remove("renamedFrom");
                foreach (var (table, column) in new[] { ("versions", "data"), ("drafts", "data"), ("published_documents", "doc") })
                {
                    await Database.ExecuteAsync(host, $"""UPDATE aronia.{table} SET {column} = replace({column}::text, '"' || $1 || '":', '"' || $2 || '":')::jsonb""", from, to);
                }
            }
            await Rename("essay", "author", "writer");
            await Rename("essay", "publishedOn", "date");
            // "person" is a property's key only here: the type's name is a value.
            await Rename("byline", "person", "who");
            Fields("company").Add(JsonNode.Parse("""{ "key": "motto", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false }"""));
            manifest["hash"] = "sha256:older";
            await Database.ExecuteAsync(host, "UPDATE aronia.versions SET data = data || '{\"motto\":\"Up\"}' WHERE entry_id = $1::uuid", Id("press").ToString());
            await Database.ExecuteAsync(host, "UPDATE aronia.schema_revisions SET hash = 'sha256:older', manifest = $1::jsonb", manifest.ToJsonString());
            host = await host.RestartAsync();
            Assert.True(host.Services.GetRequiredService<Aronia.Schema.SchemaRegistry>().IsPending);
            Assert.Equal("Kari", (string?)(await host.Query.GetJson($"entries/{Id("ridge")}?site=main")).Expect(HttpStatusCode.OK).Json["fields"]!["writer"]!["sys"]!["title"]);

            var site = await OpenAsync(host, includes: Includes);
            var essay = Assert.IsType<Essay>(Assert.IsType<ResolvedPage>(await site.ResolveAsync("/en/ridge", Ct)).Page.Entry);
            Assert.Equal(("Writes.", "Ridge Press", EssayKind.Guide), (essay.Author.Entry!.Bio, essay.Author.Entry.Company!.Entry!.Name, essay.Kind));
            Assert.Equal(new DateOnly(2027, 3, 2), essay.PublishedOn);
            Assert.Equal("Writes.", ((Byline)essay.Parts[0].Value!).Person!.Entry!.Bio);
            Assert.Throws<NotIncludedException>(() => essay.Editor!.Entry);
            var guides = await site.Query<Essay>().Where(e => e.PublishedOn, Is.AtMost, new DateOnly(2027, 3, 2)).OrderByDescending(e => e.PublishedOn).ToListAsync(Ct);
            Assert.Equal(["The ridge", "The valley"], guides.Select(g => g.Title));
            Assert.Throws<NotIncludedException>(() => guides[0].Entry.Author.Entry);
            var byAuthor = await site.Query<Essay>().CountByAsync(e => e.Author, cancellationToken: Ct);
            Assert.Equal([("Nora", 2), ("Kari", 1)], byAuthor.Items.Select(i => (i.Value.Title!, i.Count)));
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task What_a_pending_plan_hasnt_made_yet_has_its_cache_tags_all_the_same()
    {
        var host = await StartAsync();
        try
        {
            // The database applied a manifest without two types; a field the code no longer has keeps the plan waiting.
            var manifest = JsonNode.Parse(ReadingModel.ManifestJson)!.AsObject();
            var types = manifest["types"]!.AsArray();
            foreach (var added in new[] { "topic", "readingSettings" })
            {
                types.Remove(types.Single(t => (string?)t!["key"] == added));
            }
            var essay = types.Single(t => (string?)t!["key"] == "essay")!["fields"]!.AsArray();
            essay.Remove(essay.Single(f => (string?)f!["key"] == "topics"));
            types.Single(t => (string?)t!["key"] == "company")!["fields"]!.AsArray()
                .Add(JsonNode.Parse("""{ "key": "motto", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false }"""));
            manifest["hash"] = "sha256:older";
            await Database.ExecuteAsync(host, "UPDATE aronia.versions SET data = data || '{\"motto\":\"Up\"}' WHERE entry_id = $1::uuid", Id("press").ToString());
            await Database.ExecuteAsync(host, "UPDATE aronia.schema_revisions SET hash = 'sha256:older', manifest = $1::jsonb", manifest.ToJsonString());
            host = await host.RestartAsync();
            Assert.True(host.Services.GetRequiredService<Aronia.Schema.SchemaRegistry>().IsPending);

            // Publishing one, once the plan is applied, purges what showed none: a list of it, a list of every entry, the singleton.
            var site = await OpenAsync(host);
            Assert.Empty(await site.Query<Topic>().ToListAsync(Ct));
            Assert.Equal(["l:main:topic:en"], site.CacheTags);
            site = await OpenAsync(host);
            Assert.NotEmpty(await site.Query<IEntry>().ToListAsync(Ct));
            Assert.Contains("l:main:topic:en", site.CacheTags);
            Assert.Contains("l:main:essay:en", site.CacheTags);
            site = await OpenAsync(host);
            Assert.Null(await site.SingletonAsync<ReadingSettings>(cancellationToken: Ct));
            Assert.Equal(["s:main", "x:main"], site.CacheTags);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_singleton_miss_under_a_pending_plan_shares_a_tag_with_its_first_publish()
    {
        var host = await StartAsync(includeSettings: false);
        try
        {
            // The database applied a manifest without the singleton type and with a field the code no longer has; that
            // stored field keeps the plan waiting for confirmation, so the plan isn't auto-applied at startup.
            var manifest = JsonNode.Parse(ReadingModel.ManifestJson)!.AsObject();
            var types = manifest["types"]!.AsArray();
            types.Remove(types.Single(t => (string?)t!["key"] == "readingSettings"));
            types.Single(t => (string?)t!["key"] == "company")!["fields"]!.AsArray()
                .Add(JsonNode.Parse("""{ "key": "motto", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false }"""));
            manifest["hash"] = "sha256:older";
            await Database.ExecuteAsync(host, "UPDATE aronia.versions SET data = data || '{\"motto\":\"Up\"}' WHERE entry_id = $1::uuid", Id("press").ToString());
            await Database.ExecuteAsync(host, "UPDATE aronia.schema_revisions SET hash = 'sha256:older', manifest = $1::jsonb", manifest.ToJsonString());
            host = await host.RestartAsync();
            Assert.True(host.Services.GetRequiredService<SchemaRegistry>().IsPending);

            var site = await OpenAsync(host, new ReadRequest { Locale = "en" });
            Assert.Null(await site.SingletonAsync<ReadingSettings>(cancellationToken: Ct));
            var missTags = site.CacheTags.ToList();
            Assert.Equal(["s:main", "x:main"], missTags);

            (await host.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.OK);
            var id = (string)(await host.Authoring.PostJson("entries", new JsonObject
            {
                ["type"] = "readingSettings", ["site"] = "main", ["fields"] = new JsonObject(),
            })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
            (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
            var shared = false;
            foreach (var tag in missTags)
            {
                if (await Database.ScalarAsync(host,
                    "SELECT count(*) FROM aronia.events WHERE type = 'entry.published' AND entry_id = $1::uuid AND $2 = ANY(cache_tags)", id, tag) > 0)
                {
                    shared = true;
                }
            }
            Assert.True(shared, "the first publish carries a tag the pending-plan miss carried");
            Assert.Equal(1, await Database.ScalarAsync(host,
                "SELECT count(*) FROM aronia.events WHERE type = 'entry.published' AND entry_id = $1::uuid AND $2 = ANY(cache_tags)", id, "x:main"));
        }
        finally
        {
            await host.DisposeAsync();
        }
    }


    private static void AssertSameEntry<T, TResult>(EntryRead<T> expected, EntryValue<TResult> actual) where T : class
    {
        Assert.Equal(
            (expected.Id, expected.Type, expected.Title, expected.Url, expected.UrlLocale, expected.Locale, expected.RequestedLocale, expected.PublishedAt, expected.FirstPublishedAt, expected.UpdatedAt),
            (actual.Id, actual.Type, actual.Title, actual.Url, actual.UrlLocale, actual.Locale, actual.RequestedLocale, actual.PublishedAt, actual.FirstPublishedAt, actual.UpdatedAt));
        Assert.Equal(expected.Alternates, actual.Alternates);
    }

    private static string Describe(Essay essay) => essay.Heading;

    private static string DescribeEntry(Person person) => person.Name;

    private static string ProbeOverload(object value) => "object";

    private static string ProbeOverload(IComparable value) => "comparable";

    [Fact]
    public async Task A_projected_query_matches_REST_and_reads_only_what_its_selector_names()
    {
        await using var host = await StartAsync();
        var site = await OpenAsync(host);
        const string select = "heading,summary,author{name}";
        var rest = (await host.Query.GetJson("entries?site=main&type=essay&sort=-publishedOn&limit=2&count=exact&select=" + Uri.EscapeDataString(select))).Expect(HttpStatusCode.OK);
        var page = await site.Query<Essay>().OrderByDescending(e => e.PublishedOn)
            .Select(e => new { e.Heading, e.Summary, Author = e.Author.Entry!.Name }).Take(2).WithTotal().ToPageAsync(Ct);
        var allRest = (await host.Query.GetJson("entries?site=main&type=essay&sort=-publishedOn&select=" + Uri.EscapeDataString(select))).Expect(HttpStatusCode.OK);
        Assert.Equal(rest.Json["items"]!.AsArray().Select(i => i!.ToJsonString()), page.Items.Select(i => i.Document.ToJsonString()));
        Assert.Equal((int)rest.Json["total"]!, page.Total);
        Assert.Equal(3, page.Total);
        Assert.NotNull(page.Next);
        Assert.Equal((Id("lake"), "The lake"), (page.Items[0].Id, page.Items[0].Value.Heading));
        Assert.Equal((Id("ridge"), "The ridge", "A long day.", "Kari"), (page.Items[1].Id, page.Items[1].Value.Heading, page.Items[1].Value.Summary, page.Items[1].Value.Author));

        // Metadata matches an unprojected read of the same entry, and paging continues with the engine's cursor.
        var read = (await site.EntryAsync<Essay>(Id("ridge"), cancellationToken: Ct))!;
        AssertSameEntry(read, page.Items[1]);
        var next = await site.Query<Essay>().OrderByDescending(e => e.PublishedOn)
            .Select(e => new { e.Heading, e.Summary, Author = e.Author.Entry!.Name }).Take(2).WithTotal().After(page.Next).ToPageAsync(Ct);
        var last = Assert.Single(next.Items);
        Assert.Equal((Id("valley"), 3), (last.Id, next.Total));
        Assert.Null(next.Next);
        Assert.Equal(allRest.Json["items"]!.AsArray().Skip(2).Select(i => i!.ToJsonString()), new[] { last.Document.ToJsonString() });

        // Where, OrderBy and Take work before or after Select, on fields the projection doesn't name.
        var after = await site.Query<Essay>().Select(e => e.Summary).Where(e => e.Kind, EssayKind.Guide).OrderBy(e => e.PublishedOn).Take(1).ToListAsync(Ct);
        var afterRest = (await host.Query.GetJson("entries?site=main&type=essay&where[kind]=guide&sort=publishedOn&limit=1&select=summary")).Expect(HttpStatusCode.OK);
        Assert.Equal(afterRest.Json["items"]!.AsArray().Select(i => i!.ToJsonString()), after.Select(i => i.Document.ToJsonString()));
        Assert.Equal("The valley", after[0].Title);
        Assert.Null(after[0].Value);

        // A bare member selector returns just that value; Document is still the cut document.
        var bare = await site.Query<Essay>().Where(e => e.Kind, EssayKind.Guide).OrderByDescending(e => e.PublishedOn).Take(1).Select(e => e.Summary).ToListAsync(Ct);
        var bareRest = (await host.Query.GetJson("entries?site=main&type=essay&where[kind]=guide&sort=-publishedOn&limit=1&select=summary")).Expect(HttpStatusCode.OK);
        Assert.Equal("A long day.", Assert.Single(bare).Value);
        Assert.Equal(bareRest.Json["items"]!.AsArray().Select(i => i!.ToJsonString()), bare.Select(i => i.Document.ToJsonString()));

        // A reference the selector returns stays a stub; it is only included when the selector reads through it or Include asks.
        var stub = await site.Query<Essay>().Where(e => e.Kind, EssayKind.Guide).OrderByDescending(e => e.PublishedOn).Take(1).Select(e => e.Author).ToListAsync(Ct);
        Assert.Equal((Id("kari"), "Kari"), (stub[0].Value.Id, stub[0].Value.Title));
        Assert.Throws<NotIncludedException>(() => stub[0].Value.Entry);
        var stubRest = (await host.Query.GetJson("entries?site=main&type=essay&where[kind]=guide&sort=-publishedOn&limit=1&select=author")).Expect(HttpStatusCode.OK);
        Assert.Equal(stubRest.Json["items"]!.AsArray().Select(i => i!.ToJsonString()), stub.Select(i => i.Document.ToJsonString()));

        // Include adds the reference whole to the selection even though the selector doesn't name it; Value still only exposes Heading.
        var included = await site.Query<Essay>().Select(e => new { e.Heading }).Include(nameof(Essay.Author), nameof(Person.Company))
            .Where(e => e.Kind, EssayKind.Guide).OrderByDescending(e => e.PublishedOn).Take(1).ToListAsync(Ct);
        var includedRest = (await host.Query.GetJson("entries?site=main&type=essay&where[kind]=guide&sort=-publishedOn&limit=1&select="
            + Uri.EscapeDataString("heading,author{*,company{*}}"))).Expect(HttpStatusCode.OK);
        Assert.Equal("The ridge", Assert.Single(included).Value.Heading);
        Assert.Equal(includedRest.Json["items"]!.AsArray().Select(i => i!.ToJsonString()), included.Select(i => i.Document.ToJsonString()));

        // A deep reference path expands the reference only as far as the selector reads, and matches the REST sub-selection.
        var nested = await site.Query<Essay>().Where("id", Id("ridge"))
            .Select(e => new { e.Heading, Author = e.Author.Entry!.Name, Company = e.Author.Entry!.Company!.Entry!.Name }).ToListAsync(Ct);
        var nestedRest = (await host.Query.GetJson($"entries/{Id("ridge")}?site=main&select=" + Uri.EscapeDataString("heading,author{name,company{name}}"))).Expect(HttpStatusCode.OK);
        Assert.Equal(("The ridge", "Kari", "Ridge Press"), (nested[0].Value.Heading, nested[0].Value.Author, nested[0].Value.Company));
        Assert.Equal(nestedRest.Json["fields"]!.AsObject().Select(f => (f.Key, f.Value?.ToJsonString())), nested[0].Document["fields"]!.AsObject().Select(f => (f.Key, f.Value?.ToJsonString())));
        Assert.Equal(Without(nestedRest.Json, "meta").ToJsonString(), nested[0].Document.ToJsonString());
        var viaValue = await site.Query<Essay>().Where("id", Id("ridge")).Select(e => e.Author.Entry!.Name).ToListAsync(Ct);
        Assert.Equal("Kari", Assert.Single(viaValue).Value);
    }

    [Fact]
    public async Task A_projected_search_finds_text_inside_nested_components()
    {
        await using var host = await StartAsync();
        await host.Services.GetRequiredService<Aronia.Search.SearchIndexer>().RebuildAsync(Ct);
        var site = await OpenAsync(host);
        var hits = await site.Search<Essay>("Deep").WithSnippets().Select(e => e.Heading).ToListAsync(Ct);
        var hit = Assert.Single(hits);
        Assert.Equal("The ridge", hit.Entry.Value);
        Assert.Contains("Deep", hit.Snippet, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_projected_search_matches_REST_and_reads_only_what_its_selector_names()
    {
        await using var host = await StartAsync();
        await host.Services.GetRequiredService<Aronia.Search.SearchIndexer>().RebuildAsync(Ct);
        var site = await OpenAsync(host);
        async Task<Reply> RestAsync(string query) => (await host.Query.GetJson("search?site=main&type=essay&" + query)).Expect(HttpStatusCode.OK);
        static IEnumerable<string> Items(Reply rest) => rest.Json["items"]!.AsArray().Select(i => i!.ToJsonString());
        static IEnumerable<string> Documents<T>(IEnumerable<SearchValue<T>> hits) => hits.Select(h => h.Entry.Document.ToJsonString());

        // A result list: the metadata every hit has, the selector's field, and the snippet of the whole text.
        var rest = await RestAsync("q=rich&snippet=true&select=heading");
        var hit = Assert.Single(await site.Search<Essay>("rich").WithSnippets().Select(e => e.Heading).ToListAsync(Ct));
        Assert.Equal(Items(rest), Documents([hit]));
        AssertSameTags(rest, site);
        Assert.Equal((Id("ridge"), "The ridge", "The ridge"), (hit.Entry.Id, hit.Entry.Title, hit.Entry.Value));
        Assert.DoesNotContain(hit.Entry.Document["fields"]!.AsObject(), p => p.Key is "summary" or "body");
        Assert.Contains("long day. Hello rich world", hit.Snippet, StringComparison.Ordinal);
        Assert.Equal("rich", hit.Snippet![Assert.Single(hit.Matches)]);
        Assert.Null(hit.Section);
        var whole = Assert.Single(await site.Search<Essay>("rich").WithSnippets().ToListAsync(Ct));
        Assert.Equal((whole.Snippet, whole.Entry.Url, whole.Entry.Title), (hit.Snippet, hit.Entry.Url, hit.Entry.Title));

        // Options and paging work before or after Select, and pages go on with the engine's cursor.
        var titles = new List<string>();
        string? cursor = null;
        for (var pages = 0; ; pages++)
        {
            var from = cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor);
            var page = await site.Search<Essay>("the").AsYouType().Select(e => new { e.Heading, Author = e.Author.Entry!.Name }).Take(1).After(cursor).ToPageAsync(Ct);
            var restPage = await RestAsync("q=the&prefix=true&limit=1&select=" + Uri.EscapeDataString("heading,author{name}") + from);
            Assert.Equal(Items(restPage), Documents(page.Items));
            Assert.Equal((string?)restPage.Json["next"], page.Next);
            Assert.All(page.Items, i => Assert.Null(i.Snippet));
            titles.AddRange(page.Items.Select(i => i.Entry.Value.Heading + " by " + i.Entry.Value.Author));
            if (page.Next is null)
            {
                break;
            }
            Assert.True(pages < 5);
            cursor = page.Next;
        }
        Assert.Equal(["The lake by Nora", "The ridge by Kari", "The valley by Nora"], titles.Order(StringComparer.Ordinal));

        // Include, a computed field (its inputs are left out of the document) and an interface's types, as for a list.
        var included = await site.Search<Essay>("ridge").Select(e => new { e.SummaryLength }).AsYouType().WithSnippets().Include(nameof(Essay.Author)).ToListAsync(Ct);
        Assert.Equal(20, Assert.Single(included).Entry.Value.SummaryLength);
        Assert.Equal(Items(await RestAsync("q=ridge&prefix=true&snippet=true&select=" + Uri.EscapeDataString("summaryLength,author{*}"))), Documents(included));
        var headed = await site.Search<IHeaded>("home").Select(h => h.Heading).ToListAsync(Ct);
        Assert.Equal(("gallery", "Home"), (Assert.Single(headed).Entry.Type, headed[0].Entry.Value));

        // It is refused for the same reasons as without Select.
        await Assert.ThrowsAsync<ProblemException>(() => site.Search<Essay>(" ").Select(e => e.Heading).ToListAsync(Ct));
        Assert.Empty(await site.Search<Essay>("nowhere").Select(e => e.Heading).ToListAsync(Ct));
        Assert.Throws<ArgumentNullException>(() => site.Search<Essay>("a").Select<string>(null!));

        // A field with a visibility stays out for a reader it doesn't admit.
        var note = await site.Search<Essay>("ridge").Select(e => new { e.Note }).ToListAsync(Ct);
        Assert.Null(Assert.Single(note).Entry.Value.Note);
        var member = await OpenAsync(host, new ReadRequest { VisitorGroups = [] });
        Assert.Equal("Bring a map.", Assert.Single(await member.Search<Essay>("ridge").Select(e => new { e.Note }).ToListAsync(Ct)).Entry.Value.Note);

        // A field with an edit permission ([RequiresPermission]) filters like a listing's, and search matches REST.
        (await host.Authoring.PatchJson($"entries/{Id("ridge")}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["internal"] = "Marked" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{Id("ridge")}/publish")).Expect(HttpStatusCode.OK);
        var internalSearch = await site.Search<Essay>("rich").Where(e => e.Internal, "Marked").ToListAsync(Ct);
        var internalRest = await RestAsync("q=rich&select=heading&where[internal][eq]=Marked");
        Assert.Equal([Id("ridge").ToString()], internalSearch.Select(i => i.Entry.Id.ToString()).ToList());
        Assert.Equal([Id("ridge").ToString()], internalRest.Json["items"]!.AsArray().Select(i => (string)i!["id"]!).ToList());
    }

    [Fact]
    public async Task A_search_skips_hits_and_reads_the_total_and_kind_as_the_query_api_does()
    {
        await using var host = await StartAsync();
        await host.Services.GetRequiredService<Aronia.Search.SearchIndexer>().RebuildAsync(Ct);
        var site = await OpenAsync(host);
        async Task<Reply> RestAsync(string query) => (await host.Query.GetJson("search?site=main&type=essay&q=the&prefix=true&" + query)).Expect(HttpStatusCode.OK);

        // Plain hits: the same page, next cursor, total and kind.
        var rest = await RestAsync("limit=1&offset=1&count=exact");
        var page = await site.Search<Essay>("the").AsYouType().Skip(1).Take(1).WithTotal().ToPageAsync(Ct);
        Assert.Equal([.. rest.Json["items"]!.AsArray().Select(i => (string)i!["id"]!)], page.Items.Select(i => i.Entry.Id.ToString()));
        Assert.Equal((string?)rest.Json["next"], page.Next);
        Assert.Equal((int)rest.Json["total"]!, page.Total);
        Assert.Equal(SearchTotalKind.Exact, page.TotalKind);

        // Past the end: empty, with the real total.
        var past = await RestAsync("limit=1&offset=3&count=exact");
        var pastPage = await site.Search<Essay>("the").AsYouType().Skip(3).Take(1).WithTotal().ToPageAsync(Ct);
        Assert.Empty(pastPage.Items);
        Assert.Null(pastPage.Next);
        Assert.Equal((int)past.Json["total"]!, pastPage.Total);
        Assert.Equal(SearchTotalKind.Exact, pastPage.TotalKind);

        // Projected, with the selector's value and the cut document.
        const string select = "heading";
        var projectedRest = await RestAsync($"limit=1&offset=1&count=exact&select={select}");
        var projected = await site.Search<Essay>("the").AsYouType().Select(e => new { e.Heading }).Skip(1).Take(1).WithTotal().ToPageAsync(Ct);
        Assert.Equal([.. projectedRest.Json["items"]!.AsArray().Select(i => (string)i!["id"]!)], projected.Items.Select(i => i.Entry.Id.ToString()));
        Assert.Equal((string?)projectedRest.Json["next"], projected.Next);
        Assert.Equal((int)projectedRest.Json["total"]!, projected.Total);
        Assert.Equal(SearchTotalKind.Exact, projected.TotalKind);
        Assert.NotEmpty(Assert.Single(projected.Items).Entry.Value.Heading);

        // Skip and After are refused together, as a listing's are.
        var together = await Assert.ThrowsAsync<ProblemException>(() => site.Search<Essay>("the").AsYouType().Skip(1).After("x").ToListAsync(Ct));
        Assert.Equal("badInput", together.Problem.Reason);
        Assert.Equal("/offset", Assert.Single(together.Problem.Errors).Pointer);
    }

    [Fact]
    public async Task A_projected_query_traverses_objects_components_and_calls_methods_on_field_values()
    {
        await using var host = await StartAsync();
        var site = await OpenAsync(host);

        var deep = await site.Query<Essay>().Where("id", Id("ridge"))
            .Select(e => new
            {
                Text = e.Body.ToPlainText(),
                Author = e.Author.Entry!.Name,
                Company = e.Author.Entry!.Company!.Entry!.Name,
                Publisher = e.Credits.Publisher!.Entry!.Name,
                Byline = ((Byline)e.Parts[0].Value!).Text,
            }).ToListAsync(Ct);
        const string select = "body,author{name,company{name}},credits{publisher{name}},parts{...byline{text}}";
        var rest = (await host.Query.GetJson($"entries/{Id("ridge")}?site=main&select=" + Uri.EscapeDataString(select))).Expect(HttpStatusCode.OK);
        Assert.Equal(("Hello rich world.", "Kari", "Ridge Press", "Ridge Press", "Own"),
            (deep[0].Value.Text, deep[0].Value.Author, deep[0].Value.Company, deep[0].Value.Publisher, deep[0].Value.Byline));
        Assert.Equal(Without(rest.Json, "meta").ToJsonString(), deep[0].Document.ToJsonString());

        // Methods on field values and component collections work too.
        var parts = await site.Query<Essay>().Where("id", Id("ridge")).Select(e => new
        {
            Keys = e.Parts.Select(p => p.Key).ToList(),
            Topic = e.Topics.Select(t => t.Title).ToList(),
            HasAuthor = e.Author.Entry!.Name.Length > 0,
        }).ToListAsync(Ct);
        Assert.Equal(["own", "lent", "box"], parts[0].Value.Keys);
        Assert.Equal(["Hiking", "Camping"], parts[0].Value.Topic);
        Assert.True(parts[0].Value.HasAuthor);
    }

    [Fact]
    public async Task A_projected_query_handles_interfaces_computed_fields_and_captured_values()
    {
        await using var host = await StartAsync();
        var site = await OpenAsync(host);

        // Over an interface, the same member names become a selection per returned type.
        var rest = (await host.Query.GetJson("entries?site=main&type=essay,gallery&sort=title&select=heading")).Expect(HttpStatusCode.OK);
        var headed = await site.Query<IHeaded>().OrderBy("title").Select(h => new { h.Heading }).ToListAsync(Ct);
        Assert.Equal(rest.Json["items"]!.AsArray().Select(i => i!.ToJsonString()), headed.Select(i => i.Document.ToJsonString()));
        Assert.Equal(rest.Json["items"]!.AsArray().Select(i => (string?)i!["fields"]!["heading"]), headed.Select(i => i.Value.Heading));
        Assert.Contains(headed, h => h.Type == "gallery");
        Assert.Contains(headed, h => h.Type == "essay");

        // A computed field reads its inputs into the model for evaluation; the returned document is still cut to the selection.
        var computed = await site.Query<Essay>().Where(e => e.Kind, EssayKind.Guide).OrderByDescending(e => e.PublishedOn)
            .Select(e => new { e.SummaryLength }).ToListAsync(Ct);
        var computedRest = (await host.Query.GetJson("entries?site=main&type=essay&where[kind]=guide&sort=-publishedOn&select=summaryLength")).Expect(HttpStatusCode.OK);
        Assert.Equal(computedRest.Json["items"]!.AsArray().Select(i => i!.ToJsonString()), computed.Select(i => i.Document.ToJsonString()));
        Assert.Equal([20, 10], computed.Select(i => i.Value.SummaryLength));
        Assert.Equal("The valley", computed[1].Title);
        var mixed = await site.Query<Essay>().Where("id", Id("ridge"))
            .Select(e => new { e.Heading, e.SummaryLength, Author = e.Author.Entry!.Name }).ToListAsync(Ct);
        var mixedRest = (await host.Query.GetJson($"entries/{Id("ridge")}?site=main&select=" + Uri.EscapeDataString("heading,summaryLength,author{name}"))).Expect(HttpStatusCode.OK);
        Assert.Equal(("The ridge", 20, "Kari"), (mixed[0].Value.Heading, mixed[0].Value.SummaryLength, mixed[0].Value.Author));
        Assert.Equal(Without(mixedRest.Json, "meta").ToJsonString(), mixed[0].Document.ToJsonString());

        // Captured closure values compile per call while the selection shape is cached: each sees its own value.
        var labels = new List<(string Label, string Heading)>();
        foreach (var suffix in new[] { " one", " two" })
        {
            var rows = await site.Query<Essay>().OrderByDescending(e => e.PublishedOn).Take(1)
                .Select(e => new { e.Heading, Label = e.Heading + suffix }).ToListAsync(Ct);
            labels.Add((rows[0].Value.Label, rows[0].Value.Heading));
            Assert.Equal(["date", "heading", "writer"], rows[0].Document["fields"]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal));
        }
        Assert.Equal([("The lake one", "The lake"), ("The lake two", "The lake")], labels);
        var prefix = "The";
        var starts = await site.Query<Essay>().Where("id", Id("ridge")).Select(e => new { Match = e.Heading.StartsWith(prefix) }).ToListAsync(Ct);
        Assert.True(Assert.Single(starts).Value.Match);
        var other = "A";
        var misses = await site.Query<Essay>().Where("id", Id("ridge")).Select(e => new { Match = e.Heading.StartsWith(other) }).ToListAsync(Ct);
        Assert.False(Assert.Single(misses).Value.Match);
        // Literal constants are part of the structural key, so cached compiled projections don't share their values.
        var one = await site.Query<Essay>().Where("id", Id("ridge")).Select(e => new { e.Heading, N = 1 }).ToListAsync(Ct);
        var two = await site.Query<Essay>().Where("id", Id("ridge")).Select(e => new { e.Heading, N = 2 }).ToListAsync(Ct);
        Assert.Equal((1, 2), (one[0].Value.N, two[0].Value.N));
    }

    [Fact]
    public async Task A_projected_selector_that_cannot_say_what_it_reads_is_refused_by_name()
    {
        await using var host = await StartAsync();
        var site = await OpenAsync(host);
        var query = site.Query<Essay>();

        var self = Assert.Throws<ArgumentException>(() => query.Select(e => e));
        Assert.Contains("'e'", self.Message, StringComparison.Ordinal);
        Assert.Contains("itself", self.Message, StringComparison.Ordinal);
        var wrapped = Assert.Throws<ArgumentException>(() => query.Select(e => new { e }));
        Assert.Contains("'e'", wrapped.Message, StringComparison.Ordinal);
        var array = Assert.Throws<ArgumentException>(() => query.Select(e => new[] { e }));
        Assert.Contains("'e'", array.Message, StringComparison.Ordinal);
        var lambda = Assert.Throws<ArgumentException>(() => query.Select(e => e.Topics.Select(_ => e)));
        Assert.Contains("'e'", lambda.Message, StringComparison.Ordinal);
        var switchParameter = Expression.Parameter(typeof(Essay), "e");
        var switchedBody = Expression.Switch(Expression.Property(switchParameter, nameof(Essay.Kind)), switchParameter,
            Expression.SwitchCase(switchParameter, Expression.Constant(EssayKind.Guide)));
        var switched = Assert.Throws<ArgumentException>(() => query.Select(Expression.Lambda<Func<Essay, Essay>>(switchedBody, switchParameter)));
        Assert.Contains("'e'", switched.Message, StringComparison.Ordinal);
        var method = Assert.Throws<ArgumentException>(() => query.Select(e => e.ToString()));
        Assert.Contains("ToString", method.Message, StringComparison.Ordinal);
        Assert.Contains("'e'", method.Message, StringComparison.Ordinal);
        var helper = Assert.Throws<ArgumentException>(() => query.Select(e => Describe(e)));
        Assert.Contains("Describe", helper.Message, StringComparison.Ordinal);
        Assert.Contains("'e'", helper.Message, StringComparison.Ordinal);
        var referenceMethod = Assert.Throws<ArgumentException>(() => query.Select(e => e.Author.Entry!.ToString()));
        Assert.Contains("ToString", referenceMethod.Message, StringComparison.Ordinal);
        Assert.Contains("e.Author.Entry", referenceMethod.Message, StringComparison.Ordinal);
        var referenceHelper = Assert.Throws<ArgumentException>(() => query.Select(e => DescribeEntry(e.Author.Entry!)));
        Assert.Contains("DescribeEntry", referenceHelper.Message, StringComparison.Ordinal);
        Assert.Contains("e.Author.Entry", referenceHelper.Message, StringComparison.Ordinal);
    }


    [Fact]
    public async Task A_projected_read_keeps_stored_values_under_an_earlier_key_and_reads_through_a_pending_rename()
    {
        var host = await StartAsync();
        try
        {
            // A value stored under the field's earlier key still reads when the selector names the current field.
            await Database.ExecuteAsync(host, """
                UPDATE aronia.published_documents
                SET doc = jsonb_set(doc, '{fields}', ((doc -> 'fields') - 'publishedOn') || jsonb_build_object('date', doc -> 'fields' -> 'publishedOn'))
                WHERE entry_id = $1::uuid AND locale = 'en'
                """, Id("ridge").ToString());
            var site = await OpenAsync(host);
            var aliased = await site.Query<Essay>().Where("id", Id("ridge")).Select(e => new { e.PublishedOn, e.Heading }).ToListAsync(Ct);
            var aliasRest = (await host.Query.GetJson($"entries/{Id("ridge")}?site=main&select=publishedOn,heading")).Expect(HttpStatusCode.OK);
            Assert.Equal((new DateOnly(2027, 3, 2), "The ridge", "2027-03-02", "2027-03-02"),
                (aliased[0].Value.PublishedOn, aliased[0].Value.Heading, (string?)aliased[0].Document["fields"]!["publishedOn"], (string?)aliased[0].Document["fields"]!["date"]));
            Assert.Equal(Without(aliasRest.Json, "meta").ToJsonString(), aliased[0].Document.ToJsonString());

            // A host whose own model is newer than the applied manifest maps the code's field to the applied key.
            var manifest = JsonNode.Parse(ReadingModel.ManifestJson)!.AsObject();
            var types = manifest["types"]!.AsArray();
            foreach (var added in new[] { "topic", "readingSettings" })
            {
                types.Remove(types.Single(t => (string?)t!["key"] == added));
            }
            var essay = types.Single(t => (string?)t!["key"] == "essay")!.AsObject();
            essay["fields"]!.AsArray().Remove(essay["fields"]!.AsArray().Single(f => (string?)f!["key"] == "topics"));
            var field = essay["fields"]!.AsArray().Single(f => (string?)f!["key"] == "publishedOn")!.AsObject();
            field["key"] = "date";
            field.Remove("renamedFrom");
            // A field the code no longer has with stored data keeps the plan waiting (it needs destructive confirmation).
            types.Single(t => (string?)t!["key"] == "company")!["fields"]!.AsArray()
                .Add(JsonNode.Parse("""{ "key": "motto", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false }"""));
            manifest["hash"] = "sha256:older";
            await Database.ExecuteAsync(host, "UPDATE aronia.versions SET data = data || '{\"motto\":\"Up\"}' WHERE entry_id = $1::uuid", Id("press").ToString());
            await Database.ExecuteAsync(host,
                "UPDATE aronia.published_documents SET doc = jsonb_set(doc, '{fields}', ((doc -> 'fields') - 'publishedOn') || jsonb_build_object('date', doc -> 'fields' -> 'publishedOn')) WHERE type = 'essay' AND doc -> 'fields' ? 'publishedOn'");
            await Database.ExecuteAsync(host, "UPDATE aronia.schema_revisions SET hash = 'sha256:older', manifest = $1::jsonb", manifest.ToJsonString());
            host = await host.RestartAsync();
            Assert.True(host.Services.GetRequiredService<SchemaRegistry>().IsPending);
            site = await OpenAsync(host);
            var pending = await site.Query<Essay>().Where(e => e.Kind, EssayKind.Guide).OrderByDescending(e => e.PublishedOn)
                .Select(e => new { e.PublishedOn, e.Heading }).ToListAsync(Ct);
            var pendingRest = (await host.Query.GetJson("entries?site=main&type=essay&where[kind]=guide&sort=-date&select=date,heading")).Expect(HttpStatusCode.OK);
            Assert.Equal(["The ridge", "The valley"], pending.Select(p => p.Value.Heading));
            Assert.Equal(new DateOnly(2027, 3, 2), pending[0].Value.PublishedOn);
            Assert.Equal(pendingRest.Json["items"]!.AsArray().Select(i => i!.ToJsonString()), pending.Select(p => p.Document.ToJsonString()));
            var pendingComputed = await site.Query<Essay>().Where(e => e.Kind, EssayKind.Guide).OrderByDescending(e => e.PublishedOn)
                .Select(e => new { e.PublishedOn, e.SummaryLength }).ToListAsync(Ct);
            var pendingComputedRest = (await host.Query.GetJson("entries?site=main&type=essay&where[kind]=guide&sort=-date&select=date,summaryLength")).Expect(HttpStatusCode.OK);
            Assert.Equal([20, 10], pendingComputed.Select(p => p.Value.SummaryLength));
            Assert.Equal(pendingComputedRest.Json["items"]!.AsArray().Select(i => i!.ToJsonString()), pendingComputed.Select(p => p.Document.ToJsonString()));
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_projected_read_agrees_with_GraphQL_for_the_same_selection()
    {
        await using var host = await StartAsync();
        var site = await OpenAsync(host);
        var typed = await site.Query<Essay>().OrderByDescending(e => e.PublishedOn)
            .Select(e => new { e.Heading, e.Summary, Author = e.Author.Entry!.Name }).Take(2).WithTotal().ToPageAsync(Ct);
        var answer = (await host.Query.PostJson("graphql", new JsonObject
        {
            ["query"] = """
                { essays(site: "main", sort: [publishedOn_DESC], first: 2) {
                    nodes { id heading summary author { name } }
                    pageInfo { hasNextPage } totalCount } }
                """,
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Null(answer["errors"]);
        var entries = answer["data"]!["essays"]!;
        var nodes = entries["nodes"]!.AsArray();
        Assert.Equal(typed.Items.Select(i => i.Id.ToString()), nodes.Select(n => (string?)n!["id"]));
        Assert.Equal(typed.Items.Select(i => i.Value.Heading), nodes.Select(n => (string?)n!["heading"]));
        Assert.Equal(typed.Items.Select(i => i.Value.Summary), nodes.Select(n => (string?)n!["summary"]));
        Assert.Equal(typed.Items.Select(i => i.Value.Author), nodes.Select(n => (string?)n!["author"]!["name"]));
        Assert.Equal(3, (long)entries["totalCount"]!);
        Assert.True((bool)entries["pageInfo"]!["hasNextPage"]!);
        Assert.Equal(site.CacheTags.Order(StringComparer.Ordinal),
            answer["extensions"]!["cacheTags"]!.AsArray().Select(t => (string)t!).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_projected_query_traverses_chained_linq_operators()
    {
        await using var host = await StartAsync();
        var site = await OpenAsync(host);
        const string topicsSelect = "topics{label}";
        var rest = (await host.Query.GetJson($"entries/{Id("ridge")}?site=main&select={Uri.EscapeDataString(topicsSelect)}")).Expect(HttpStatusCode.OK);

        var chained = await site.Query<Essay>().Where("id", Id("ridge")).Select(e => new
        {
            Labels = e.Topics.Where(t => t.Title != "").Select(t => t.Entry!.Label).ToList(),
            Ordered = e.Topics.OrderBy(t => t.Title).Select(t => t.Entry!.Label).ToList(),
            Indexed = e.Topics.Select((t, i) => t.Entry!.Label + ":" + i).ToList(),
            Filtered = e.Topics.Where((t, i) => t.Title != "" && i >= 0).Select(t => t.Entry!.Label).ToList(),
        }).ToListAsync(Ct);
        var item = Assert.Single(chained);
        Assert.Equal(["Hiking", "Camping"], item.Value.Labels);
        Assert.Equal(["Camping", "Hiking"], item.Value.Ordered);
        Assert.Equal(["Hiking:0", "Camping:1"], item.Value.Indexed);
        Assert.Equal(["Hiking", "Camping"], item.Value.Filtered);
        Assert.Equal(Without(rest.Json, "meta").ToJsonString(), item.Document.ToJsonString());

        const string partsSelect = "parts{...byline{text}}";
        var partsRest = (await host.Query.GetJson($"entries/{Id("ridge")}?site=main&select={Uri.EscapeDataString(partsSelect)}")).Expect(HttpStatusCode.OK);
        var parts = await site.Query<Essay>().Where("id", Id("ridge")).Select(e => new
        {
            Texts = e.Parts.Where(p => p.Key == "own").Select(p => ((Byline)p.Value!).Text).ToList(),
            Keys = e.Parts.OrderBy(p => p.Key).Select(p => p.Key).ToList(),
        }).ToListAsync(Ct);
        Assert.Equal(["Own"], parts[0].Value.Texts);
        Assert.Equal(["box", "lent", "own"], parts[0].Value.Keys);
        Assert.Equal(Without(partsRest.Json, "meta").ToJsonString(), parts[0].Document.ToJsonString());

        // A captured delegate over references is refused, while one over scalar values is fine.
        Func<Ref<Topic>, bool> predicate = t => t.Title != "";
        var refused = Assert.Throws<ArgumentException>(() => site.Query<Essay>().Select(e => e.Topics.Where(predicate).Select(t => t.Entry!.Label).ToList()));
        Assert.Contains("captured delegate", refused.Message, StringComparison.Ordinal);
        Assert.Contains("Where", refused.Message, StringComparison.Ordinal);
        Func<string?, bool> nonEmpty = s => s?.Length > 0;
        var scalar = await site.Query<Essay>().Where("id", Id("ridge"))
            .Select(e => e.Topics.Select(t => t.Title).Where(nonEmpty).ToList()).ToListAsync(Ct);
        Assert.Equal(["Hiking", "Camping"], Assert.Single(scalar).Value);
    }

    [Fact]
    public async Task A_projected_query_reads_and_trims_computed_fields_inside_references()
    {
        await using var host = await StartAsync();
        var site = await OpenAsync(host);
        var nested = await site.Query<Essay>().Where("id", Id("ridge"))
            .Select(e => new { e.Heading, e.Author.Entry!.NameUpper }).ToListAsync(Ct);
        var rest = (await host.Query.GetJson($"entries/{Id("ridge")}?site=main&select={Uri.EscapeDataString("heading,author{nameUpper}")}")).Expect(HttpStatusCode.OK);
        Assert.Equal(("The ridge", "KARI"), (nested[0].Value.Heading, nested[0].Value.NameUpper));
        Assert.Equal(Without(rest.Json, "meta").ToJsonString(), nested[0].Document.ToJsonString());

        var both = await site.Query<Essay>().Where("id", Id("ridge"))
            .Select(e => new { e.Author.Entry!.Name, e.Author.Entry!.NameUpper }).ToListAsync(Ct);
        var bothRest = (await host.Query.GetJson($"entries/{Id("ridge")}?site=main&select={Uri.EscapeDataString("author{name,nameUpper}")}")).Expect(HttpStatusCode.OK);
        Assert.Equal(("Kari", "KARI"), (both[0].Value.Name, both[0].Value.NameUpper));
        Assert.Equal(Without(bothRest.Json, "meta").ToJsonString(), both[0].Document.ToJsonString());
    }

    [Fact]
    public async Task A_projected_computed_field_keeps_included_references_in_the_document()
    {
        await using var host = await StartAsync();
        var site = await OpenAsync(host);
        var included = await site.Query<Essay>().Where("id", Id("ridge"))
            .Select(e => new { e.SummaryLength }).Include(nameof(Essay.Author)).ToListAsync(Ct);
        var rest = (await host.Query.GetJson($"entries/{Id("ridge")}?site=main&select={Uri.EscapeDataString("summaryLength,author{*}")}")).Expect(HttpStatusCode.OK);
        Assert.Equal(20, Assert.Single(included).Value.SummaryLength);
        Assert.Equal(Without(rest.Json, "meta").ToJsonString(), included[0].Document.ToJsonString());

        var mixed = await site.Query<Essay>().Where("id", Id("ridge"))
            .Select(e => new { e.SummaryLength, e.Author.Entry!.Name }).Include(nameof(Essay.Author)).ToListAsync(Ct);
        Assert.Equal((20, "Kari"), (mixed[0].Value.SummaryLength, mixed[0].Value.Name));
        Assert.Equal(Without(rest.Json, "meta").ToJsonString(), mixed[0].Document.ToJsonString());
    }

    [Fact]
    public async Task A_projected_cache_key_distinguishes_literals_and_method_overloads()
    {
        await using var host = await StartAsync();
        var site = await OpenAsync(host);
        var literal1 = await site.Query<Essay>().Where("id", Id("ridge"))
            .Select(e => string.Concat(e.Heading, "a);C(System.String:b")).ToListAsync(Ct);
        var literal2 = await site.Query<Essay>().Where("id", Id("ridge"))
            .Select(e => string.Concat(e.Heading, "a", "b")).ToListAsync(Ct);
        Assert.Equal("The ridgea);C(System.String:b", literal1[0].Value);
        Assert.Equal("The ridgeab", literal2[0].Value);

        var parameter = Expression.Parameter(typeof(Essay), "e");
        var heading = Expression.Property(parameter, nameof(Essay.Heading));
        const System.Reflection.BindingFlags Static = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        var objectCall = typeof(TypedReadTests).GetMethod(nameof(ProbeOverload), Static, null, [typeof(object)], null)!;
        var comparableCall = typeof(TypedReadTests).GetMethod(nameof(ProbeOverload), Static, null, [typeof(IComparable)], null)!;
        Assert.NotNull(objectCall);
        Assert.NotNull(comparableCall);
        var first = Expression.Lambda<Func<Essay, string>>(Expression.Call(objectCall, heading), parameter);
        var second = Expression.Lambda<Func<Essay, string>>(Expression.Call(comparableCall, heading), parameter);
        var firstResult = await site.Query<Essay>().Where("id", Id("ridge")).Select(first).ToListAsync(Ct);
        var secondResult = await site.Query<Essay>().Where("id", Id("ridge")).Select(second).ToListAsync(Ct);
        Assert.Equal("object", firstResult[0].Value);
        Assert.Equal("comparable", secondResult[0].Value);
    }

    [Fact]
    public async Task Returned_reference_and_component_models_are_selected_whole()
    {
        await using var host = await StartAsync();
        var site = await OpenAsync(host);
        var whole = await site.Query<Essay>().Where("id", Id("ridge"))
            .Select(e => new { Entry = e.Author.Entry, Name = e.Author.Entry!.Name }).ToListAsync(Ct);
        var rest = (await host.Query.GetJson($"entries/{Id("ridge")}?site=main&select={Uri.EscapeDataString("author{*}")}")).Expect(HttpStatusCode.OK);
        Assert.Equal(("Kari", "Writes.", Id("press"), "Kari"),
            (whole[0].Value.Entry!.Name, whole[0].Value.Entry!.Bio, whole[0].Value.Entry!.Company!.Id, whole[0].Value.Name));
        Assert.Equal(Without(rest.Json, "meta").ToJsonString(), whole[0].Document.ToJsonString());

        var part = await site.Query<Essay>().Where("id", Id("ridge"))
            .Select(e => new { Part = e.Parts[0], Text = ((Byline)e.Parts[0].Value!).Text }).ToListAsync(Ct);
        var partRest = (await host.Query.GetJson($"entries/{Id("ridge")}?site=main&select={Uri.EscapeDataString("parts{*}")}")).Expect(HttpStatusCode.OK);
        Assert.Equal(("Own", "Own", Id("kari")),
            (((Byline)part[0].Value.Part.Value!).Text, part[0].Value.Text, ((Byline)part[0].Value.Part.Value!).Person!.Id));
        Assert.Equal(Without(partRest.Json, "meta").ToJsonString(), part[0].Document.ToJsonString());
    }

    [Fact]
    public async Task Field_fallback_lenders_cover_both_selections_when_one_localized_type_is_referenced_twice()
    {
        await using var host = await StartAsync();
        // A localized person with fallback values in en and empty nb values; both are required for the lender documents.
        var person = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "person", ["locale"] = "en",
            ["fields"] = new JsonObject { ["name"] = "Fallback person", ["bio"] = "English bio", ["motto"] = "English motto" },
        });
        (await host.Authoring.PostJson($"entries/{person}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject() })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{person}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        // One essay references the same person as author and editor, selected differently (bio vs motto, and editor whole).
        var essay = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "essay", ["site"] = "main", ["locale"] = "nb",
            ["fields"] = new JsonObject
            {
                ["slug"] = "fallback-lenders", ["heading"] = "Fallback essay", ["kind"] = "guide",
                ["author"] = person, ["editor"] = person,
            },
        });
        var engine = host.Services.GetRequiredService<QueryEngine>();
        var site = engine.Schema.FindSite("main")! with { FieldFallback = true };
        var scope = new ReadScope(ReadSource.Published, site, Reader.Anonymous) { View = engine.View };

        var selected = await engine.EntryAsync(scope, Guid.Parse(essay), "nb", SelectParser.Parse("author{bio},editor{motto}"), Ct);
        var fields = selected.Body!["fields"]!.AsObject();
        Assert.Equal("English bio", (string?)fields["author"]!["fields"]!["bio"]);
        Assert.Equal("English motto", (string?)fields["editor"]!["fields"]!["motto"]);
        Assert.False(fields["author"]!["fields"]!.AsObject().ContainsKey("motto"));
        Assert.False(fields["editor"]!["fields"]!.AsObject().ContainsKey("bio"));

        // IncludesAll for the second reference: the lender document for the type stays whole, so both fallback fields arrive.
        var all = await engine.EntryAsync(scope, Guid.Parse(essay), "nb", SelectParser.Parse("author{bio},editor{*}"), Ct);
        var allFields = all.Body!["fields"]!.AsObject();
        Assert.Equal("English bio", (string?)allFields["author"]!["fields"]!["bio"]);
        var editor = allFields["editor"]!["fields"]!.AsObject();
        Assert.Equal(("English bio", "English motto"), ((string?)editor["bio"], (string?)editor["motto"]));
    }

    [Fact]
    public async Task Computed_projection_inputs_do_not_make_the_answer_personal()
    {
        await using var host = await StartAsync();
        var scopes = host.Services.GetRequiredService<ReadScopes>();
        var readers = host.Services.GetRequiredService<SiteReaders>();
        async Task<ReadScope> MemberScopeAsync() => await scopes.CreateAsync(scopes.Site("main"),
            new QueryAccess(Reader.WithGroups([]), ReadSource.Published, Personal: false), false, Ct);

        // SummaryLength's inputs are public; NoteLength's input Note is signed-in only, and still the returned document
        // only carries the computed output, so it isn't marked restricted (as REST select=noteLength isn't).
        var computed = readers.Open(await MemberScopeAsync(), "en", cancellationToken: Ct);
        var typed = await computed.Query<Essay>().Where("id", Id("ridge")).Select(e => new { e.NoteLength }).ToListAsync(Ct);
        Assert.Equal(12, Assert.Single(typed).Value.NoteLength);
        Assert.False(computed.Personal);
        var engine = host.Services.GetRequiredService<QueryEngine>();
        var rest = await engine.EntryAsync(await MemberScopeAsync(), Id("ridge"), "en", "noteLength", Ct);
        Assert.False(rest.Restricted);
        Assert.Equal(rest.Body!.ToJsonString(), typed[0].Document.ToJsonString());

        // Naming the restricted field itself still returns it and marks the answer personal.
        var explicitNote = readers.Open(await MemberScopeAsync(), "en", cancellationToken: Ct);
        var withNote = await explicitNote.Query<Essay>().Where("id", Id("ridge"))
            .Select(e => new { e.NoteLength, e.Note }).ToListAsync(Ct);
        Assert.Equal((12, "Bring a map."), (withNote[0].Value.NoteLength, withNote[0].Value.Note));
        Assert.True(explicitNote.Personal);
    }

    [Fact]
    public async Task A_projection_reads_a_computed_value_with_a_visibility_as_nothing_where_it_doesnt_admit_the_reader()
    {
        await using var host = await StartAsync();
        var anonymous = await OpenAsync(host);
        // Heading is everyone's, so the getters could work the values out: the rule is theirs, not the heading's.
        var hidden = Assert.Single(await anonymous.Query<Essay>().Where("id", Id("ridge")).Select(e => new { e.InsideLine, e.InsideWords, e.Heading }).ToListAsync(Ct));
        Assert.Equal((null, 0, "The ridge"), (hidden.Value.InsideLine, hidden.Value.InsideWords.Count, hidden.Value.Heading));
        Assert.DoesNotContain(hidden.Document["fields"]!.AsObject(), f => f.Key.StartsWith("inside", StringComparison.Ordinal));
        Assert.False(anonymous.Personal);

        var signedIn = await OpenAsync(host, new ReadRequest { VisitorGroups = [] });
        var read = Assert.Single(await signedIn.Query<Essay>().Where("id", Id("ridge")).Select(e => new { e.InsideLine, e.InsideWords }).ToListAsync(Ct));
        Assert.Equal("Inside: The ridge", read.Value.InsideLine);
        Assert.Equal(["The", "ridge"], read.Value.InsideWords);
        Assert.True(signedIn.Personal);
    }

    [Fact]
    public async Task An_instance_gives_a_computed_value_with_a_visibility_only_to_a_reader_it_admits()
    {
        await using var host = await StartAsync();
        var anonymous = await OpenAsync(host);
        var read = (await anonymous.EntryAsync<Essay>(Id("ridge"), cancellationToken: Ct))!;
        Assert.Equal((null, 0, "THE RIDGE"), (read.Entry.InsideLine, read.Entry.InsideWords.Count, read.Entry.SEOHeadline));
        Assert.False(anonymous.Personal);
        // A copy is still that reader's, and it is equal to one that hides nothing.
        var copy = read.Entry with { Heading = "Another" };
        Assert.Null(copy.InsideLine);
        var listed = Assert.Single(await anonymous.Query<Essay>().Where("id", Id("ridge")).ToListAsync(Ct));
        Assert.Null(listed.Entry.InsideLine);
        Assert.Null(listed.Entry.InsideCount);

        var signedIn = await OpenAsync(host, new ReadRequest { VisitorGroups = [] });
        var admitted = (await signedIn.EntryAsync<Essay>(Id("ridge"), cancellationToken: Ct))!;
        Assert.Equal("Inside: The ridge", admitted.Entry.InsideLine);
        Assert.Equal("The ridge".Length, admitted.Entry.InsideCount);
        Assert.Equal(["The", "ridge"], admitted.Entry.InsideWords);
        Assert.True(signedIn.Personal);

        // One the code makes itself is nobody's read, and what a read hides doesn't make two entries different.
        var made = new Essay { Heading = "Made here", Author = null! };
        var restricted = made with { };
        ((Aronia.Serialization.IComputedAccess)restricted).Restrict(new Aronia.Serialization.ComputedAccess(["insideLine"]));
        Assert.Equal(("Inside: Made here", null), (made.InsideLine, restricted.InsideLine));
        Assert.Equal(made, restricted);
        Assert.Equal(made.GetHashCode(), restricted.GetHashCode());
    }

    [Fact]
    public async Task An_entry_of_a_type_the_model_does_not_know_returns_no_fields_by_a_selection_as_before()
    {
        await using var host = await StartAsync();
        var scopes = host.Services.GetRequiredService<ReadScopes>();
        var scope = await scopes.CreateAsync(scopes.Site("main"),
            new QueryAccess(Reader.Anonymous, ReadSource.Published, Personal: false), false, Ct);
        var shaper = new DocumentShaper(host.Services.GetRequiredService<QueryEngine>(), scope, Ct);
        var id = Guid.CreateVersion7();
        var document = new JsonObject
        {
            ["id"] = id.ToString(), ["type"] = "gone", ["locale"] = "en", ["site"] = "main",
            ["sys"] = new JsonObject { ["title"] = "Gone", ["url"] = "/en/gone", ["publishedAt"] = "2027-01-01T00:00:00Z" },
            ["fields"] = new JsonObject { ["heading"] = "Gone", ["summary"] = "Summary" },
        }.ToJsonString();
        var shaped = await shaper.ShapeAsync([new ShapeRequest(new DocumentHit(id, "main", "en", "gone", "public", document), SelectParser.Parse("heading"), "en")]);
        Assert.Equal("{}", shaped[0]["fields"]!.ToJsonString());
        Assert.Equal(("gone", "en"), ((string?)shaped[0]["type"], (string?)shaped[0]["locale"]));
    }

    private sealed class ProbeBag
    {
        public List<Ref<Person>> Refs { get; } = [];
    }

    private sealed class ProbeOuter
    {
        public ProbeInner Inner { get; } = new();
    }

    private sealed class ProbeInner
    {
        public Ref<Person>? Author { get; set; }
    }

    private static string AcceptObject(object? value) => value?.ToString() ?? "";

    private static string BagIds(ProbeBag bag) => string.Join(",", bag.Refs.Select(r => r.Id));

    private static string DescribeRef(Ref<Person> author) => author.Entry!.Name;

    private static string DescribeTopic(Ref<Topic> topic) => topic.Entry!.Label;

    private static string DescribePart(Component<IPart> part) => ((Byline)part.Value!).Text ?? "";

    private static string DescribeParts(Components<IPart> parts) => ((Byline)parts[0].Value!).Text ?? "";

    private static string DescribeTopics(Refs<Topic> topics) => topics[0].Entry!.Label;

    private static bool CompareExact(string left, string right) => left == right;

    private static bool CompareNever(string left, string right) => false;

    private interface IAdderFirst
    {
        void Add(string value);
    }

    private interface IAdderSecond
    {
        void Add(string value);
    }

    private sealed class TwoAdders : IAdderFirst, IAdderSecond, IEnumerable<string>
    {
        private readonly List<string> _log = [];

        void IAdderFirst.Add(string value) => _log.Add("first:" + value);

        void IAdderSecond.Add(string value) => _log.Add("second:" + value);

        public IEnumerator<string> GetEnumerator() => _log.GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => _log.GetEnumerator();

        public override string ToString() => string.Join(",", _log);
    }

    private static string ListResult(string heading, TwoAdders adders) => heading + "|" + adders;

    [Fact]
    public async Task A_projected_computed_field_under_an_include_trims_deeper_model_only_inputs()
    {
        await using var host = await StartAsync();
        var site = await OpenAsync(host);
        var typed = await site.Query<Essay>().Where("id", Id("ridge"))
            .Select(e => new { e.Author.Entry!.Company!.Entry!.Founder!.Entry!.NameUpper })
            .Include(nameof(Essay.Author), nameof(Person.Company)).ToListAsync(Ct);
        var rest = (await host.Query.GetJson($"entries/{Id("ridge")}?site=main&select={Escape("author{*,company{*,founder{nameUpper}}}")}")).Expect(HttpStatusCode.OK);
        var item = Assert.Single(typed);
        Assert.Equal("NORA", item.Value.NameUpper);
        Assert.Equal(Without(rest.Json, "meta").ToJsonString(), item.Document.ToJsonString());
        var founder = item.Document["fields"]!["author"]!["fields"]!["company"]!["fields"]!["founder"]!["fields"]!.AsObject();
        Assert.Equal(["nameUpper"], founder.Select(p => p.Key).ToArray());
        Assert.False(site.Personal);

        // A stored computed value is read from storage without reading or showing its hidden input, and without marking
        // the answer or showing the field.
        var hidden = await site.Query<Essay>().Where("id", Id("ridge"))
            .Select(e => new { e.NoteLength }).Include(nameof(Essay.Author)).ToListAsync(Ct);
        var hiddenRest = (await host.Query.GetJson($"entries/{Id("ridge")}?site=main&select={Escape("noteLength,author{*}")}")).Expect(HttpStatusCode.OK);
        var hiddenItem = Assert.Single(hidden);
        Assert.Equal(12, hiddenItem.Value.NoteLength);
        Assert.Equal(Without(hiddenRest.Json, "meta").ToJsonString(), hiddenItem.Document.ToJsonString());
        Assert.False(hiddenItem.Document["fields"]!.AsObject().ContainsKey("note"));
        Assert.False(site.Personal);
    }

    [Fact]
    public async Task A_projected_query_refuses_unsupported_model_collection_operators_by_name_and_runs_selectmany()
    {
        await using var host = await StartAsync();
        var site = await OpenAsync(host);
        var query = site.Query<Essay>().Where("id", Id("ridge"));

        void Refused(string method, Func<object> select)
        {
            var refused = Assert.Throws<ArgumentException>(select);
            Assert.Contains(method, refused.Message, StringComparison.Ordinal);
            Assert.Contains("e.Topics", refused.Message, StringComparison.Ordinal);
        }

        Refused("GroupBy", () => query.Select(e => e.Topics.GroupBy(t => t.Title).Select(g => g.First().Entry!.Label).ToList()));
        Refused("ToDictionary", () => query.Select(e => e.Topics.ToDictionary(t => t.Id, t => t).Values.Select(t => t.Entry!.Label).ToList()));
        Refused("Aggregate", () => query.Select(e => e.Topics.Aggregate("", (acc, t) => acc + t.Entry!.Label)));
        Refused("Concat", () => query.Select(e => e.Topics.Concat(e.Topics).Select(t => t.Entry!.Label).ToList()));
        Refused("Union", () => query.Select(e => e.Topics.Union(e.Topics).Select(t => t.Entry!.Label).ToList()));
        Refused("Intersect", () => query.Select(e => e.Topics.Intersect(e.Topics).Select(t => t.Entry!.Label).ToList()));
        Refused("Except", () => query.Select(e => e.Topics.Except(e.Topics).Select(t => t.Entry!.Label).ToList()));
        Refused("Join", () => query.Select(e => e.Topics.Join(e.Topics, t => t.Id, t => t.Id, (a, b) => a.Entry!.Label).ToList()));
        Refused("GroupJoin", () => query.Select(e => e.Topics.GroupJoin(e.Topics, t => t.Id, t => t.Id, (a, b) => a.Entry!.Label).ToList()));
        Refused("Zip", () => query.Select(e => e.Topics.Zip(e.Topics, (a, b) => a.Entry!.Label).ToList()));

        var rest = (await host.Query.GetJson($"entries/{Id("ridge")}?site=main&select={Escape("topics{label}")}")).Expect(HttpStatusCode.OK);
        var many = await site.Query<Essay>().Where("id", Id("ridge"))
            .Select(e => e.Topics.SelectMany(t => new[] { t }).Select(t => t.Entry!.Label).ToList()).ToListAsync(Ct);
        Assert.Equal(["Hiking", "Camping"], Assert.Single(many).Value);
        Assert.Equal(Without(rest.Json, "meta").ToJsonString(), many[0].Document.ToJsonString());
    }

    [Fact]
    public async Task A_reference_model_only_input_does_not_make_a_projection_personal()
    {
        await using var host = await StartAsync();
        await HideAsync(host, "kari", "members");
        var scopes = host.Services.GetRequiredService<ReadScopes>();
        async Task<ReadScope> MemberScopeAsync() => await scopes.CreateAsync(scopes.Site("main"),
            new QueryAccess(Reader.WithGroups(["members"]), ReadSource.Published, Personal: false), false, Ct);
        var readers = host.Services.GetRequiredService<SiteReaders>();
        var reader = readers.Open(await MemberScopeAsync(), "en", cancellationToken: Ct);
        var typed = await reader.Query<Essay>().Where("id", Id("ridge")).Select(e => new { e.AuthorId }).ToListAsync(Ct);
        var rest = await host.Services.GetRequiredService<QueryEngine>().EntryAsync(await MemberScopeAsync(), Id("ridge"), "en", "authorId", Ct);
        Assert.False(rest.Restricted);
        Assert.False(reader.Personal);
        Assert.Equal(Id("kari").ToString(), Assert.Single(typed).Value.AuthorId);
        Assert.Equal(rest.Body!.ToJsonString(), typed[0].Document.ToJsonString());
        Assert.DoesNotContain("author", typed[0].Document["fields"]!.AsObject().Select(p => p.Key));
    }

    [Fact]
    public async Task A_projected_computed_field_with_a_hidden_input_matches_REST_without_showing_or_marking_it()
    {
        await using var host = await StartAsync();
        var site = await OpenAsync(host);
        var typed = await site.Query<Essay>().Where("id", Id("ridge")).Select(e => new { e.NoteLength }).ToListAsync(Ct);
        var rest = (await host.Query.GetJson($"entries/{Id("ridge")}?site=main&select=noteLength")).Expect(HttpStatusCode.OK);
        var item = Assert.Single(typed);
        Assert.Equal(12, item.Value.NoteLength);
        Assert.Equal(Without(rest.Json, "meta").ToJsonString(), item.Document.ToJsonString());
        Assert.False(item.Document["fields"]!.AsObject().ContainsKey("note"));
        Assert.False(site.Personal);

        var signedIn = await OpenAsync(host, new ReadRequest { VisitorGroups = [] });
        var admitted = await signedIn.Query<Essay>().Where("id", Id("ridge")).Select(e => new { e.NoteLength }).ToListAsync(Ct);
        Assert.Equal(12, Assert.Single(admitted).Value.NoteLength);
        Assert.Equal(Without(rest.Json, "meta").ToJsonString(), admitted[0].Document.ToJsonString());
    }

    [Fact]
    public async Task A_projected_selector_passing_a_model_bearing_value_to_a_helper_is_refused_by_name()
    {
        await using var host = await StartAsync();
        var query = (await OpenAsync(host)).Query<Essay>();
        var cases = new (string Helper, string Path, Func<object> Select)[]
        {
            ("DescribeRef", "e.Author", () => query.Select(e => DescribeRef(e.Author))),
            ("DescribeTopic", "e.Topics", () => query.Select(e => DescribeTopic(e.Topics[0]))),
            ("DescribePart", "e.Parts", () => query.Select(e => DescribePart(e.Parts[0]))),
            ("DescribeParts", "e.Parts", () => query.Select(e => DescribeParts(e.Parts))),
            ("DescribeTopics", "e.Topics", () => query.Select(e => DescribeTopics(e.Topics))),
        };
        foreach (var (helper, path, select) in cases)
        {
            var refused = Assert.Throws<ArgumentException>(select);
            Assert.Contains(helper, refused.Message, StringComparison.Ordinal);
            Assert.Contains(path, refused.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_projected_query_selects_only_fields_through_arrays_containers_and_chained_components()
    {
        await using var host = await StartAsync();
        var site = await OpenAsync(host);
        var authorRest = (await host.Query.GetJson($"entries/{Id("ridge")}?site=main&select={Escape("author{name}")}")).Expect(HttpStatusCode.OK);
        var array = await site.Query<Essay>().Where("id", Id("ridge"))
            .Select(e => new[] { e.Author.Entry }.Select(a => a!.Name).ToList()).ToListAsync(Ct);
        Assert.Equal(["Kari"], Assert.Single(array).Value);
        Assert.Equal(Without(authorRest.Json, "meta").ToJsonString(), array[0].Document.ToJsonString());

        var container = await site.Query<Essay>().Where("id", Id("ridge"))
            .Select(e => new { e.Author.Entry }.Entry!.Name).ToListAsync(Ct);
        Assert.Equal("Kari", Assert.Single(container).Value);
        Assert.Equal(Without(authorRest.Json, "meta").ToJsonString(), container[0].Document.ToJsonString());

        var partsRest = (await host.Query.GetJson($"entries/{Id("ridge")}?site=main&select={Escape("parts{...byline{text}}")}")).Expect(HttpStatusCode.OK);
        var parts = await site.Query<Essay>().Where("id", Id("ridge"))
            .Select(e => e.Parts.Select(p => p.Value).Where(p => p is Byline).Select(b => ((Byline)b!).Text).ToList()).ToListAsync(Ct);
        Assert.Equal(["Own", "Shared"], Assert.Single(parts).Value);
        Assert.Equal(Without(partsRest.Json, "meta").ToJsonString(), parts[0].Document.ToJsonString());
    }

    [Fact]
    public async Task A_projected_cache_key_keeps_datetime_precision_type_identity_switch_comparison_and_list_add()
    {
        await using var host = await StartAsync();
        var site = await OpenAsync(host);
        const System.Reflection.BindingFlags Static = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        var parameter = Expression.Parameter(typeof(Essay), "e");
        var heading = Expression.Property(parameter, nameof(Essay.Heading));
        var concat = typeof(string).GetMethod(nameof(string.Concat), [typeof(string), typeof(string)])!;

        Expression<Func<Essay, string>> WithDate(DateTime value) =>
            Expression.Lambda<Func<Essay, string>>(Expression.Call(concat, heading,
                Expression.Call(Expression.Property(Expression.Constant(value), nameof(DateTime.Ticks)),
                    typeof(long).GetMethod(nameof(long.ToString), Type.EmptyTypes)!)), parameter);
        var firstTime = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddTicks(1);
        var secondTime = firstTime.AddTicks(1);
        var dated = await site.Query<Essay>().Where("id", Id("ridge")).Select(WithDate(firstTime)).ToListAsync(Ct);
        var dated2 = await site.Query<Essay>().Where("id", Id("ridge")).Select(WithDate(secondTime)).ToListAsync(Ct);
        Assert.Equal("The ridge" + firstTime.Ticks, dated[0].Value);
        Assert.Equal("The ridge" + secondTime.Ticks, dated2[0].Value);

        static Type MakeType(string assemblyName)
        {
            var assembly = System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(new System.Reflection.AssemblyName(assemblyName),
                System.Reflection.Emit.AssemblyBuilderAccess.Run);
            var module = assembly.DefineDynamicModule(assemblyName);
            return module.DefineType("Collision.Shared", System.Reflection.TypeAttributes.Public).CreateType()!;
        }
        var typeA = MakeType("DupA");
        var typeB = MakeType("DupB");
        Expression<Func<Essay, string>> WithType(Type value) =>
            Expression.Lambda<Func<Essay, string>>(Expression.Call(concat, heading,
                Expression.Property(Expression.Constant(value), nameof(Type.AssemblyQualifiedName))), parameter);
        var typedA = await site.Query<Essay>().Where("id", Id("ridge")).Select(WithType(typeA)).ToListAsync(Ct);
        var typedB = await site.Query<Essay>().Where("id", Id("ridge")).Select(WithType(typeB)).ToListAsync(Ct);
        Assert.Contains("DupA", typedA[0].Value, StringComparison.Ordinal);
        Assert.Contains("DupB", typedB[0].Value, StringComparison.Ordinal);

        var exact = typeof(TypedReadTests).GetMethod(nameof(CompareExact), Static, null, [typeof(string), typeof(string)], null)!;
        var never = typeof(TypedReadTests).GetMethod(nameof(CompareNever), Static, null, [typeof(string), typeof(string)], null)!;
        Expression<Func<Essay, string>> WithSwitch(System.Reflection.MethodInfo comparison)
        {
            var p = Expression.Parameter(typeof(Essay), "e");
            var h = Expression.Property(p, nameof(Essay.Heading));
            var switched = Expression.Switch(h, Expression.Constant("default"), comparison,
                Expression.SwitchCase(Expression.Constant("matched"), Expression.Constant("The ridge")));
            return Expression.Lambda<Func<Essay, string>>(Expression.Call(concat, h, switched), p);
        }
        var matched = await site.Query<Essay>().Where("id", Id("ridge")).Select(WithSwitch(exact)).ToListAsync(Ct);
        var unmatched = await site.Query<Essay>().Where("id", Id("ridge")).Select(WithSwitch(never)).ToListAsync(Ct);
        Assert.Equal("The ridgematched", matched[0].Value);
        Assert.Equal("The ridgedefault", unmatched[0].Value);

        var addFirst = typeof(IAdderFirst).GetMethod(nameof(IAdderFirst.Add))!;
        var addSecond = typeof(IAdderSecond).GetMethod(nameof(IAdderSecond.Add))!;
        var listHelper = typeof(TypedReadTests).GetMethod(nameof(ListResult), Static)!;
        Expression<Func<Essay, string>> WithList(System.Reflection.MethodInfo add)
        {
            var p = Expression.Parameter(typeof(Essay), "e");
            var h = Expression.Property(p, nameof(Essay.Heading));
            var list = Expression.ListInit(Expression.New(typeof(TwoAdders)), Expression.ElementInit(add, Expression.Constant("x")));
            return Expression.Lambda<Func<Essay, string>>(Expression.Call(listHelper, h, list), p);
        }
        var firstAdd = await site.Query<Essay>().Where("id", Id("ridge")).Select(WithList(addFirst)).ToListAsync(Ct);
        var secondAdd = await site.Query<Essay>().Where("id", Id("ridge")).Select(WithList(addSecond)).ToListAsync(Ct);
        Assert.Equal("The ridge|first:x", firstAdd[0].Value);
        Assert.Equal("The ridge|second:x", secondAdd[0].Value);
    }

    [Fact]
    public async Task A_projected_computed_field_uses_the_stored_value_under_an_included_or_whole_returned_reference()
    {
        await using var host = await StartAsync();
        var site = await OpenAsync(host);
        var rest = (await host.Query.GetJson($"entries/{Id("ridge")}?site=main&select={Escape("author{*}")}")).Expect(HttpStatusCode.OK);

        var included = await site.Query<Essay>().Where("id", Id("ridge"))
            .Select(e => new { e.Author.Entry!.SecretLength }).Include(nameof(Essay.Author)).ToListAsync(Ct);
        var item = Assert.Single(included);
        Assert.Equal(3, item.Value.SecretLength);
        Assert.Equal(Without(rest.Json, "meta").ToJsonString(), item.Document.ToJsonString());
        var includedFields = item.Document["fields"]!["author"]!["fields"]!.AsObject();
        Assert.DoesNotContain("secret", includedFields.Select(p => p.Key));
        Assert.DoesNotContain("oldSecret", includedFields.Select(p => p.Key));
        Assert.Contains("secretLength", includedFields.Select(p => p.Key));
        Assert.False(site.Personal);

        var whole = await site.Query<Essay>().Where("id", Id("ridge"))
            .Select(e => new { Entry = e.Author.Entry, e.Author.Entry!.SecretLength }).ToListAsync(Ct);
        var returned = Assert.Single(whole);
        Assert.Equal(3, returned.Value.SecretLength);
        // The model returned whole never holds a hidden field; its getter recomputes without it, while the selected
        // computed value above came from storage and matches the document.
        Assert.Null(returned.Value.Entry!.Secret);
        Assert.Equal(0, returned.Value.Entry!.SecretLength);
        Assert.Equal(Without(rest.Json, "meta").ToJsonString(), returned.Document.ToJsonString());
        var returnedFields = returned.Document["fields"]!["author"]!["fields"]!.AsObject();
        Assert.DoesNotContain("secret", returnedFields.Select(p => p.Key));
        Assert.DoesNotContain("oldSecret", returnedFields.Select(p => p.Key));
        Assert.False(site.Personal);

        // A signed-in reader admitted to the field keeps it and its deprecated alias.
        var signedIn = await OpenAsync(host, new ReadRequest { VisitorGroups = [] });
        var admitted = await signedIn.Query<Essay>().Where("id", Id("ridge"))
            .Select(e => new { Entry = e.Author.Entry }).ToListAsync(Ct);
        var admittedFields = Assert.Single(admitted).Document["fields"]!["author"]!["fields"]!.AsObject();
        Assert.Equal("shh", (string?)admittedFields["secret"]);
        Assert.Equal("shh", (string?)admittedFields["oldSecret"]);
        Assert.True(signedIn.Personal);
    }

    [Fact]
    public async Task A_projected_selector_passing_wrapped_or_initialized_models_is_refused()
    {
        await using var host = await StartAsync();
        var query = (await OpenAsync(host)).Query<Essay>();
        var cases = new (string Helper, Func<object> Select)[]
        {
            ("AcceptObject", () => query.Select(e => AcceptObject((object)new { e.Author.Entry }))),
            ("AcceptObject", () => query.Select(e => AcceptObject(true ? new { e.Author.Entry } : new { e.Author.Entry }))),
            ("AcceptObject", () => query.Select(e => AcceptObject(new object[] { "x", e.Author.Entry! }))),
            ("BagIds", () => query.Select(e => BagIds(new ProbeBag { Refs = { e.Author } }))),
            ("AcceptObject", () => query.Select(e => AcceptObject(new ProbeOuter { Inner = { Author = e.Author } }))),
        };
        foreach (var (helper, select) in cases)
        {
            var refused = Assert.Throws<ArgumentException>(select);
            Assert.Contains(helper, refused.Message, StringComparison.Ordinal);
        }
        var parameter = Expression.Parameter(typeof(Essay), "e");
        var switchOnAuthor = Expression.Switch(Expression.Property(parameter, nameof(Essay.Author)), Expression.Constant("none"),
            Expression.SwitchCase(Expression.Constant("some"), Expression.Constant(null, typeof(Ref<Person>))));
        var switched = Assert.Throws<ArgumentException>(() => query.Select(Expression.Lambda<Func<Essay, string>>(switchOnAuthor, parameter)));
        Assert.Contains("switches on 'e.Author'", switched.Message, StringComparison.Ordinal);
        var coalesced = Assert.Throws<ArgumentException>(() => query.Select(e => (e.Editor ?? e.Author).Entry!.Name));
        Assert.Contains("coalesces", coalesced.Message, StringComparison.Ordinal);
        Assert.Contains("e.Author", coalesced.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_projected_cache_key_preserves_decimal_scale()
    {
        await using var host = await StartAsync();
        var site = await OpenAsync(host);
        var one = await site.Query<Essay>().Where("id", Id("ridge"))
            .Select(e => string.Concat(e.Heading, (1.0m).ToString(System.Globalization.CultureInfo.InvariantCulture))).ToListAsync(Ct);
        var two = await site.Query<Essay>().Where("id", Id("ridge"))
            .Select(e => string.Concat(e.Heading, (1.00m).ToString(System.Globalization.CultureInfo.InvariantCulture))).ToListAsync(Ct);
        Assert.Equal("The ridge1.0", Assert.Single(one).Value);
        Assert.Equal("The ridge1.00", Assert.Single(two).Value);
    }

    [Fact]
    public async Task A_projected_whole_component_keeps_the_readers_declared_component_includes()
    {
        await using var host = await StartAsync();
        var site = await OpenAsync(host, includes: Includes);
        var parts = await site.Query<Essay>().Where("id", Id("ridge"))
            .Select(e => new { Part = e.Parts[0] }).ToListAsync(Ct);
        var part = Assert.IsType<Byline>(Assert.Single(parts).Value.Part.Value);
        Assert.Equal("Own", part.Text);
        Assert.Equal("Writes.", part.Person!.Entry!.Bio);
    }

    [Fact]
    public async Task Rest_select_by_a_renamed_fields_earlier_key_keeps_its_value()
    {
        await using var host = await StartAsync();
        var rest = (await host.Query.GetJson($"entries/{Id("ridge")}?site=main&select=date")).Expect(HttpStatusCode.OK);
        var fields = rest.Json["fields"]!.AsObject();
        Assert.Equal("2027-03-02", (string?)fields["date"]);
        Assert.Equal("2027-03-02", (string?)fields["publishedOn"]);
    }

    [Fact]
    public async Task A_computed_reference_value_respects_the_targets_visibility_without_leaking_it()
    {
        await using var host = await StartAsync();
        await HideAsync(host, "kari", "members");
        var site = await OpenAsync(host);
        var rest = (await host.Query.GetJson($"entries/{Id("ridge")}?site=main&select={Escape("authorTitle,authorId")}")).Expect(HttpStatusCode.OK);
        var typed = await site.Query<Essay>().Where("id", Id("ridge"))
            .Select(e => new { e.AuthorTitle, e.AuthorId }).ToListAsync(Ct);
        var item = Assert.Single(typed);
        Assert.Equal((string?)rest.Json["fields"]!["authorTitle"], item.Value.AuthorTitle);
        Assert.Equal((string?)rest.Json["fields"]!["authorId"], item.Value.AuthorId);
        Assert.DoesNotContain("Kari", item.Value.AuthorTitle + item.Document.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal(Without(rest.Json, "meta").ToJsonString(), item.Document.ToJsonString());
        // The hidden reference is null in the model, not a stub carrying its title or URL.
        var entry = (await site.EntryAsync<Essay>(Id("ridge"), ["Author"], Ct))!.Entry;
        Assert.Null(entry.Author.Entry);
        Assert.Equal((Guid.Empty, (string?)null, (string?)null), (entry.Author.Id, entry.Author.Title, entry.Author.Url));
        Assert.False(site.Personal);
    }

    [Fact]
    public async Task Rest_and_GraphQL_select_a_computed_value_without_reading_or_returning_its_hidden_input()
    {
        await using var host = await StartAsync();
        var rest = (await host.Query.GetJson($"entries/{Id("ridge")}?site=main&select={Escape("noteLength,summaryLength,author{secretLength,secret}")}")).Expect(HttpStatusCode.OK);
        var fields = rest.Json["fields"]!.AsObject();
        Assert.Equal(12, (int)fields["noteLength"]!);
        Assert.Equal(20, (int)fields["summaryLength"]!);
        var authorFields = fields["author"]!["fields"]!.AsObject();
        Assert.Equal(3, (int)authorFields["secretLength"]!);
        Assert.DoesNotContain("secret", authorFields.Select(p => p.Key));
        Assert.True(rest.Response.Headers.CacheControl!.Public);

        var query = $$"""{ entry(id: "{{Id("ridge")}}", site: "main") { ... on Essay { noteLength summaryLength author { secretLength } } } }""";
        var gql = await host.Query.GetJson("graphql?query=" + Escape(query));
        Assert.Equal(HttpStatusCode.OK, gql.Status);
        Assert.Null(gql.Body!["errors"]);
        var entry = gql.Body!["data"]!["entry"]!;
        Assert.Equal(12, (int)entry["noteLength"]!);
        Assert.Equal(20, (int)entry["summaryLength"]!);
        Assert.Equal(3, (int)entry["author"]!["secretLength"]!);
        Assert.True(gql.Response.Headers.CacheControl!.Public);

        // An admitted reader still gets the computed values; the hidden input stays out of documents and GraphQL.
        var signedIn = await OpenAsync(host, new ReadRequest { VisitorGroups = [] });
        var admitted = await signedIn.Query<Essay>().Where("id", Id("ridge")).Select(e => new { e.NoteLength }).ToListAsync(Ct);
        Assert.Equal(12, Assert.Single(admitted).Value.NoteLength);
        Assert.False(admitted[0].Document["fields"]!.AsObject().ContainsKey("note"));
    }

    private sealed record CaptureHolder(string Text);

    [Fact]
    public async Task A_projected_capture_slots_match_a_reused_constant_node()
    {
        await using var host = await StartAsync();
        var site = await OpenAsync(host);
        var parameter = Expression.Parameter(typeof(Essay), "e");
        var heading = Expression.Property(parameter, nameof(Essay.Heading));
        var concat = typeof(string).GetMethod(nameof(string.Concat), [typeof(string), typeof(string), typeof(string)])!;
        Expression<Func<Essay, string>> With(Expression left, Expression right) =>
            Expression.Lambda<Func<Essay, string>>(Expression.Call(concat, heading,
                Expression.Property(left, nameof(CaptureHolder.Text)),
                Expression.Property(right, nameof(CaptureHolder.Text))), parameter);
        var shared = Expression.Constant(new CaptureHolder("xy"));
        var first = await site.Query<Essay>().Where("id", Id("ridge")).Select(With(shared, shared)).ToListAsync(Ct);
        Assert.Equal("The ridgexyxy", Assert.Single(first).Value);
        var second = await site.Query<Essay>().Where("id", Id("ridge"))
            .Select(With(Expression.Constant(new CaptureHolder("p")), Expression.Constant(new CaptureHolder("s")))).ToListAsync(Ct);
        Assert.Equal("The ridgeps", Assert.Single(second).Value);
    }

    [Fact]
    public async Task A_projected_computed_field_with_an_acronym_property_reads_its_stored_value()
    {
        await using var host = await StartAsync();
        var site = await OpenAsync(host);
        var rest = (await host.Query.GetJson($"entries/{Id("ridge")}?site=main&select=seoHeadline")).Expect(HttpStatusCode.OK);
        var acronym = await site.Query<Essay>().Where("id", Id("ridge")).Select(e => new { e.SEOHeadline }).ToListAsync(Ct);
        var item = Assert.Single(acronym);
        Assert.Equal("THE RIDGE", item.Value.SEOHeadline);
        Assert.Equal(Without(rest.Json, "meta").ToJsonString(), item.Document.ToJsonString());
    }

    [Fact]
    public async Task A_projected_capture_shares_one_compiled_delegate_across_closure_values()
    {
        await using var host = await StartAsync();
        var site = await OpenAsync(host);
        var before = site.Model.CompiledProjectionCount;
        var labels = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            var label = $"L{i}";
            var rows = await site.Query<Essay>().Where("id", Id("ridge"))
                .Select(e => new { e.Heading, Label = label }).ToListAsync(Ct);
            labels.Add(Assert.Single(rows).Value.Label);
        }
        Assert.Equal(["L0", "L1", "L2", "L3", "L4"], labels);
        Assert.Equal(before + 1, site.Model.CompiledProjectionCount);
    }

    [Fact]
    public async Task A_projected_computed_value_selects_only_itself_and_pending_new_computed_falls_back_to_its_getter()
    {
        await using var host = await StartAsync();
        var site = await OpenAsync(host);
        var types = site.Model.EntryTypes(typeof(Essay), site.Scope.Site);
        Expression<Func<Essay, object>> selector = e => new { e.SummaryLength, e.AuthorTitle };
        var projection = site.Model.Projection<Essay, object>(selector, types);
        var selection = site.Model.SelectionForProjection(site.Scope.Site, typeof(Essay), types, [], ReadIncludes.None, projection, site.Scope.Reader);
        Assert.Equal(["authorTitle", "summaryLength"], selection.ForEntryType("essay").Fields.Keys.Order(StringComparer.Ordinal).ToArray());

        var stored = await site.Query<Essay>().Where("id", Id("ridge"))
            .Select(e => new { e.SummaryLength, e.AuthorTitle }).ToListAsync(Ct);
        var storedItem = Assert.Single(stored);
        Assert.Equal((20, ""), (storedItem.Value.SummaryLength, storedItem.Value.AuthorTitle));
        Assert.Equal(["authorTitle", "date", "summaryLength", "writer"], storedItem.Document["fields"]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal).ToArray());
        // A computed value derived from a hidden input is public as a stored field.
        var derived = await site.Query<Essay>().Where("id", Id("ridge")).Select(e => new { e.NoteEchoLength }).ToListAsync(Ct);
        Assert.Equal(13, Assert.Single(derived).Value.NoteEchoLength);
        Assert.False(site.Personal);

        // A computed property the code adds while the applied manifest lacks it has no stored value: fall back to its
        // getter from visible fields, and never read a hidden field as an input.
        var fresh = await OpenAsync(host);
        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET doc = doc #- '{fields,noteEchoLength}' WHERE type = 'essay'");
        var manifest = JsonNode.Parse(ReadingModel.ManifestJson)!.AsObject();
        var essay = manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == "essay")!.AsObject();
        var computed = essay["computed"]!.AsArray();
        computed.Remove(computed.Single(c => (string?)c!["key"] == "noteEchoLength"));
        // A field with stored data that the applied manifest doesn't have keeps the plan waiting (destructive prune).
        manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == "company")!["fields"]!.AsArray()
            .Add(JsonNode.Parse("""{ "key": "motto", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false }"""));
        manifest["hash"] = "sha256:older";
        await Database.ExecuteAsync(host, "UPDATE aronia.versions SET data = data || '{\"motto\":\"Up\"}' WHERE entry_id = $1::uuid", Id("press").ToString());
        await Database.ExecuteAsync(host, "UPDATE aronia.schema_revisions SET hash = 'sha256:older', manifest = $1::jsonb", manifest.ToJsonString());
        await using var restarted = await host.RestartAsync();
        Assert.True(restarted.Services.GetRequiredService<SchemaRegistry>().IsPending);
        var pendingSite = await OpenAsync(restarted);
        var pendingTypes = pendingSite.Model.EntryTypes(typeof(Essay), pendingSite.Scope.Site);
        Expression<Func<Essay, object>> pendingSelector = e => new { e.SummaryLength, e.NoteEchoLength, e.AuthorTitle };
        var pendingProjection = pendingSite.Model.Projection<Essay, object>(pendingSelector, pendingTypes);
        var pendingSelection = pendingSite.Model.SelectionForProjection(pendingSite.Scope.Site, typeof(Essay), pendingTypes, [], ReadIncludes.None,
            pendingProjection, pendingSite.Scope.Reader);
        var pendingFields = pendingSelection.ForEntryType("essay").Fields;
        Assert.DoesNotContain("note", pendingFields.Keys);
        Assert.Contains("heading", pendingFields.Keys);
        var pending = await pendingSite.Query<Essay>().Where("id", Id("ridge"))
            .Select(e => new { e.SummaryLength, e.NoteEchoLength, e.AuthorTitle }).ToListAsync(Ct);
        var item = Assert.Single(pending);
        Assert.Equal((20, 1, ""), (item.Value.SummaryLength, item.Value.NoteEchoLength, item.Value.AuthorTitle));
        var fields = item.Document["fields"]!.AsObject();
        Assert.Equal(["authorTitle", "date", "summaryLength", "writer"], fields.Select(p => p.Key).Order(StringComparer.Ordinal).ToArray());
        Assert.DoesNotContain("note", fields.Select(p => p.Key));
        Assert.False(pendingSite.Personal);

        // A reader admitted to the hidden input gets a separate selection from the same pending view and evaluates the
        // getter from the visible input.
        var signedIn = await OpenAsync(restarted, new ReadRequest { VisitorGroups = [] });
        var admitted = await signedIn.Query<Essay>().Where("id", Id("ridge")).Select(e => new { e.NoteEchoLength }).ToListAsync(Ct);
        Assert.Equal(13, Assert.Single(admitted).Value.NoteEchoLength);
        Assert.DoesNotContain("note", admitted[0].Document["fields"]!.AsObject().Select(p => p.Key));
        _ = fresh;
    }

    [Fact]
    public async Task A_stored_computed_null_shadows_its_getter()
    {
        await using var host = await StartAsync();
        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET doc = jsonb_set(doc, '{fields,authorTitle}', 'null') WHERE type = 'essay'");
        var site = await OpenAsync(host);
        var typed = await site.Query<Essay>().Where("id", Id("ridge")).Select(e => new { e.AuthorTitle }).ToListAsync(Ct);
        var item = Assert.Single(typed);
        Assert.Null(item.Value.AuthorTitle);
        Assert.True(item.Document["fields"]!.AsObject().ContainsKey("authorTitle"));
        Assert.Null(item.Document["fields"]!["authorTitle"]);
        var rest = (await host.Query.GetJson($"entries/{Id("ridge")}?site=main&select=authorTitle")).Expect(HttpStatusCode.OK);
        Assert.Equal(Without(rest.Json, "meta").ToJsonString(), item.Document.ToJsonString());
    }

}
