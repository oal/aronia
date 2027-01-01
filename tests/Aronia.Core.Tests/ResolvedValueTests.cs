using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Assets;
using Aronia.Serialization;

namespace Aronia.Core.Tests;

/// <summary>
/// What references, assets, links and shared components carry after a read: there to render with, and nowhere else
/// (equality, hash codes, what is written back, values being authored).
/// </summary>
public sealed class ResolvedValueTests
{
    private interface IPart : IComponent;

    private sealed record Note(string Text, Ref<Person>? By) : IPart;

    private sealed record Person(string Name) : IEntry;

    /// <summary>A read that included the fields it is told, and reads every target as a person.</summary>
    private sealed class Level(params string[] included) : ReadLevel
    {
        public string Path { get; private init; } = "";

        public override ReadLevel Inside(string field, string? component) =>
            new Level(included) { Path = $"{Path}{field}{(component is null ? "" : $"({component})")}/" };

        public override bool Includes(string field) => included.Contains(Path + field);

        public override object? ReadEntry(string field, string type, JsonObject fields) => type == "person" ? new Person((string)fields["name"]!) : null;

        public override NotIncludedException NotIncluded(string field) => new($"Include {Path}{field}.", [field]);
    }

    private static readonly Guid Id = Guid.Parse("0198c0de-0000-7000-8000-000000000001");

    private static JsonObject Json(string json) => (JsonObject)JsonNode.Parse(json.Replace("$id", Id.ToString(), StringComparison.Ordinal))!;

    private static T Read<T>(string json, Func<JsonObject, T> read, params string[] included) => FieldJson.Read(new Level(included), Json(json), read);

    private const string Stub = """{ "by": { "id": "$id", "type": "person", "sys": { "title": "Kari", "url": "/kari", "locale": "en" } } }""";
    private const string Whole = """{ "by": { "id": "$id", "type": "person", "locale": "en", "fields": { "name": "Kari" }, "sys": { "title": "Kari", "url": "/kari" } } }""";

    [Fact]
    public void A_reference_carries_its_title_and_url_and_its_entry_when_included()
    {
        var stub = Read(Stub, f => FieldJson.ToRef<Person>(f, "by"))!;
        Assert.Equal((Id, "Kari", "/kari", "en"), (stub.Id, stub.Title, stub.Url, stub.UrlLocale));
        var missing = Assert.Throws<NotIncludedException>(() => stub.Entry);
        Assert.Equal("Include by.", missing.Message);
        Assert.Equal(["by"], missing.Path);

        var whole = Read(Whole, f => FieldJson.ToRef<Person>(f, "by"), "by")!;
        Assert.Equal((new Person("Kari"), "Kari", "/kari", "en"), (whole.Entry, whole.Title, whole.Url, whole.UrlLocale));
        // Included, and not there: null, never an error.
        Assert.Null(Read(Stub, f => FieldJson.ToRef<Person>(f, "by"), "by")!.Entry);
        Assert.Null(Read("""{ "by": null }""", f => FieldJson.ToRef<Person>(f, "by"), "by"));
        // In a list, each reference knows the same.
        var list = Read("""{ "by": [ { "id": "$id", "type": "person", "sys": { "title": "Kari" } } ] }""", f => FieldJson.ToRefs<Person>(f, "by"));
        Assert.Equal("Kari", Assert.Single(list).Title);
        Assert.Throws<NotIncludedException>(() => list[0].Entry);
    }

    [Fact]
    public void Nothing_a_read_resolved_is_in_equality_hash_codes_or_what_is_written()
    {
        var read = Read(Whole, f => FieldJson.ToRef<Person>(f, "by"), "by")!;
        Ref<Person> authored = Id;
        Assert.Equal(authored, read);
        Assert.Equal(authored.GetHashCode(), read.GetHashCode());
        Assert.Equal((Refs<Person>)[authored], [read]);
        AssertWrites($$"""{ "id": "{{Id}}" }""", FieldJson.FromRef(read));

        var image = Read("""{ "i": { "id": "$id", "url": "/b/x.jpg", "mediaType": "image/jpeg", "width": 3, "height": 2, "alt": "A", "decorative": true, "focalPoint": { "x": 0.2, "y": 0.4 } } }""", f => FieldJson.ToAsset<Image>(f, "i"))!;
        Assert.Equal(new AssetFile { Url = "/b/x.jpg", MediaType = "image/jpeg", Width = 3, Height = 2, Alt = "A", Decorative = true, FocalPoint = new FocalPoint(0.2, 0.4) }, image.File);
        Assert.Equal((null, null), (image.File!.Duration, image.File.CreatedAt));
        var clip = Read("""{ "i": { "id": "$id", "url": "/b/x.mp4", "mediaType": "video/mp4", "width": 4, "height": 3, "duration": 12.5, "createdAt": "2027-03-01T09:30:00Z" } }""", f => FieldJson.ToAsset<Video>(f, "i"))!;
        Assert.Equal(new AssetFile { Url = "/b/x.mp4", MediaType = "video/mp4", Width = 4, Height = 3, Duration = 12.5, CreatedAt = DateTimeOffset.Parse("2027-03-01T09:30:00Z", System.Globalization.CultureInfo.InvariantCulture) }, clip.File);
        Assert.False(Read("""{ "i": { "id": "$id", "url": "/b/x.jpg" } }""", f => FieldJson.ToAsset<Image>(f, "i"))!.File!.Decorative);
        Assert.Equal(new Asset<Image>(Id), image);
        Assert.Equal(new Asset<Image>(Id).GetHashCode(), image.GetHashCode());
        AssertWrites($$"""{ "id": "{{Id}}" }""", FieldJson.FromAsset(image));

        var link = Read("""{ "l": { "kind": "internal", "ref": { "id": "$id", "type": "person", "sys": { "title": "Kari" } }, "anchor": "top", "query": "a=1", "url": "/kari?a=1#top", "locale": "en" } }""", f => FieldJson.ToLink(f, "l"))!;
        Assert.Equal(("/kari?a=1#top", "Kari", "en"), (link.Url, link.Title, link.UrlLocale));
        var plain = Link.Internal(Id, "top", "a=1");
        Assert.Equal(plain, link);
        Assert.Equal(plain.GetHashCode(), link.GetHashCode());
        AssertWrites(FieldJson.FromLink(plain)!.ToJsonString(), FieldJson.FromLink(link));
        Assert.NotEqual(Link.Internal(Id, "bottom", "a=1"), link);

        var external = Read("""{ "l": { "kind": "external", "href": "https://example.com", "url": "https://example.com" } }""", f => FieldJson.ToLink(f, "l"))!;
        Assert.Equal(("https://example.com", null), (external.Url, external.Title));
        Assert.Equal(Link.External("https://example.com"), external);
    }

    private static void AssertWrites(string json, JsonNode? written) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), written), written?.ToJsonString());

    private static Component<IPart>? ToNote(JsonObject fields) => FieldJson.ToComponent<IPart>(
        fields, "part", (_, f) => new Note(FieldJson.ToRequiredString(f, "text"), FieldJson.ToRef<Person>(f, "by")), _ => typeof(Note));

    private static JsonNode? FromNote(Component<IPart>? value) => FieldJson.FromComponent(
        value, v => new("note", new JsonObject { ["text"] = ((Note)v).Text }), _ => "note");

    [Fact]
    public void A_shared_component_keeps_its_fields_as_read_and_stays_a_reference_when_written()
    {
        const string Part = """{ "part": { "key": "k1", "type": "note", "sys": { "ref": "$id" }, "fields": { "text": "Hi", "by": { "id": "$id", "type": "person", "fields": { "name": "Kari" } } } } }""";
        var read = Read(Part, ToNote, "part(note)/by")!;
        Assert.True(read.IsShared);
        Assert.Equal(("Hi", "Kari"), (((Note)read.Value!).Text, ((Note)read.Value).By!.Entry!.Name));
        Assert.Same(read.Value, ((IComponentValue)read).Instance);
        // The level is the component's own: what it didn't include is named from there.
        Assert.Equal("Include part(note)/by.", Assert.Throws<NotIncludedException>(() => ((Note)Read(Part, ToNote)!.Value!).By!.Entry).Message);

        var authored = Component<IPart>.Shared<Note>(Id, "k1");
        Assert.Null(authored.Value);
        Assert.Equal(authored, read);
        Assert.Equal(authored.GetHashCode(), read.GetHashCode());
        AssertWrites(FromNote(authored)!.ToJsonString(), FromNote(read));
        Assert.DoesNotContain("Hi", FromNote(read)!.ToJsonString(), StringComparison.Ordinal);
        // Embedded components still compare by what they hold.
        Assert.NotEqual(new Component<IPart>(new Note("a", null), "k"), new Component<IPart>(new Note("b", null), "k"));
    }

    [Fact]
    public void Outside_a_read_everything_resolved_is_empty_and_nothing_throws()
    {
        var authored = new Ref<Person>(Id);
        Assert.Equal((null, null, null, null), (authored.Title, authored.Url, authored.UrlLocale, authored.Entry));
        Assert.Null(new Asset<Image>(Id).File);
        Assert.Equal((null, null), (Link.Internal(Id).Url, Link.External("https://example.com").Url));

        // A migration, an event's document, the EF Core bridge: the same reader without a read's selection.
        var stored = FieldJson.ToRef<Person>(Json(Whole), "by")!;
        Assert.Equal((null, null), (stored.Title, stored.Entry));
        // The level ends with the read, also when that fails.
        Assert.Throws<FormatException>(() => Read<int>("{}", _ => throw new FormatException()));
        Assert.Null(FieldJson.ToRef<Person>(Json(Stub), "by")!.Title);
    }

    [Fact]
    public void A_required_field_without_a_value_is_empty_in_a_read_and_an_error_elsewhere()
    {
        Assert.Equal("", Read("{}", f => FieldJson.ToRequiredString(f, "x")));
        Assert.Equal(0, Read("{}", f => FieldJson.Required(FieldJson.ToInt32(f, "x"), "x")));
        var included = Read("{}", f => FieldJson.RequiredReference(FieldJson.ToRef<Person>(f, "x"), "x"), "x");
        Assert.Equal((Guid.Empty, null, null), (included.Id, included.Title, included.Entry));
        Assert.Throws<NotIncludedException>(() => Read("{}", f => FieldJson.RequiredReference(FieldJson.ToRef<Person>(f, "x"), "x")).Entry);
        Assert.Null(Read("{}", f => FieldJson.RequiredReference(FieldJson.ToAsset<Image>(f, "x"), "x")).File);
        Assert.Null(Read("{}", f => FieldJson.RequiredReference(FieldJson.ToLink(f, "x"), "x")).Url);
        Assert.Equal(RichText.Empty.ToString(), Read("{}", f => FieldJson.RequiredReference((RichText?)null, "x")).ToString());
        var component = Read("{}", f => FieldJson.RequiredReference(ToNote(f), "part"));
        Assert.Equal((null, null, false), (component.Value, component.Key, component.IsShared));
        Assert.Equal(new Person(""), Read("{}", f => FieldJson.ToRequiredObject(f, "x", o => new Person(FieldJson.ToRequiredString(o, "name")))));
        Assert.Equal("", Read("{}", f => FieldJson.RequiredReference(FieldJson.ToBlob(f, "x"), "x")).Sha256);

        Assert.Throws<JsonException>(() => FieldJson.ToRequiredString([], "x"));
        Assert.Throws<JsonException>(() => FieldJson.RequiredReference(FieldJson.ToRef<Person>([], "x"), "x"));
        Assert.Throws<JsonException>(() => FieldJson.RequiredReference(FieldJson.ToLink([], "x"), "x"));
        Assert.Throws<JsonException>(() => FieldJson.RequiredReference(ToNote([]), "part"));
        Assert.Throws<JsonException>(() => FieldJson.ToRequiredObject([], "x", _ => new Person("")));
        Assert.Throws<JsonException>(() => FieldJson.RequiredReference(FieldJson.ToBlob([], "x"), "x"));
        using (FieldJson.Lenient())
        {
            Assert.Null(FieldJson.RequiredReference(FieldJson.ToRef<Person>([], "x"), "x"));
        }
    }

    private enum RemovedStatus
    {
        Draft,
        Live,
    }

    [Fact]
    public void A_check_reads_a_removed_list_member_as_the_default_while_computed_values_leave_it_out()
    {
        static RemovedStatus Parse(JsonNode node) => node.GetValue<string>() switch
        {
            "draft" => RemovedStatus.Draft,
            "live" => RemovedStatus.Live,
            _ => throw new JsonException(),
        };
        var fields = new JsonObject { ["history"] = new JsonArray("gone", "draft") };
        using (FieldJson.Lenient(removedMembers: true, defaultRemovedInLists: true))
        {
            Assert.Equal([RemovedStatus.Draft, RemovedStatus.Draft], FieldJson.ToList(fields, "history", Parse));
        }
        using (FieldJson.Lenient(removedMembers: true))
        {
            Assert.Equal([RemovedStatus.Draft], FieldJson.ToList(fields, "history", Parse));
        }
    }
}
