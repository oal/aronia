using System.Net;
using System.Text.Json.Nodes;
using Aronia.Reading;
using Aronia.Schema;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests.Reading;

/// <summary>
/// An entry type with an overridden and a redeclared field round-trips through the API and typed reads, and its
/// manifest defaults agree with a new C# instance (issue #859).
/// </summary>
public sealed class InheritedFieldsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<ReadingModel>(cms => cms.AddSite<ReadingSite>());

    [Fact]
    public void The_manifest_defaults_agree_with_a_new_instance()
    {
        var type = ContentSchema.From(ReadingModel.Model).FindType("inheritedFields")!;
        var fresh = new InheritedFields { Name = "Fresh" };
        Assert.Equal(fresh.On, (bool)type.FindField("on")!.Manifest.Default!);
        Assert.Equal(fresh.Auto, (bool)type.FindField("auto")!.Manifest.Default!);
        Assert.Equal(fresh.Note, (string)type.FindField("note")!.Manifest.Default!);
        Assert.Equal(fresh.NewNote, (string)type.FindField("newNote")!.Manifest.Default!);
        Assert.Equal((true, false, "overridden", "own"), (fresh.On, fresh.Auto, fresh.Note, fresh.NewNote));
        var contact = type.FindField("contact")!.Manifest;
        Assert.Equal(["signedIn"], contact.Visibility);
        Assert.True(contact.PersonalData);
    }

    [Fact]
    public async Task An_entry_with_overridden_and_redeclared_fields_round_trips_through_the_api_and_typed_reads()
    {
        await using var host = await StartAsync();
        var info = ReadingModel.Model.Find<InheritedFields>()!;

        var sent = new JsonObject
        {
            ["name"] = "Sent",
            ["on"] = false,
            ["auto"] = true,
            ["note"] = "sent note",
            ["newNote"] = "sent new note",
            ["contact"] = "person@example.com",
        };
        var id = (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "inheritedFields",
            ["site"] = "main",
            ["locale"] = "en",
            ["fields"] = sent.DeepClone(),
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);

        var read = (await host.Authoring.GetJson($"entries/{id}")).Expect(HttpStatusCode.OK).Json["fields"]!.AsObject();
        Assert.Equal((false, true, "sent note", "sent new note", "person@example.com"),
            ((bool)read["on"]!, (bool)read["auto"]!, (string)read["note"]!, (string)read["newNote"]!, (string)read["contact"]!));
        var storedTyped = info.FromFields(read);
        Assert.Equal((false, true, "sent note", "sent new note", "person@example.com"),
            (storedTyped.On, storedTyped.Auto, storedTyped.Note, storedTyped.NewNote, storedTyped.Contact));
        var areas = read.DeepClone().AsObject();
        areas.Remove("noteLength");
        Assert.True(JsonNode.DeepEquals(areas, info.ToFields(storedTyped)), $"{areas.ToJsonString()}\n{info.ToFields(storedTyped).ToJsonString()}");

        var readers = host.Services.GetRequiredService<SiteReaders>();
        var reader = await readers.OpenAsync(new ReadRequest { Site = "main", Locale = "en", VisitorGroups = [] }, cancellationToken: Ct);
        var entry = Assert.Single(await reader.Query<InheritedFields>().Where("id", Guid.Parse(id)).ToListAsync(Ct)).Entry;
        Assert.Equal((false, true, "sent note", "sent new note", "person@example.com"),
            (entry.On, entry.Auto, entry.Note, entry.NewNote, entry.Contact));
        Assert.Equal("sent note".Length + 1, entry.NoteLength);

        // A new entry's omitted fields take the manifest's defaults, which are what a new instance holds.
        var fresh = new InheritedFields { Name = "Fresh" };
        var defaultsId = (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "inheritedFields",
            ["site"] = "main",
            ["locale"] = "en",
            ["fields"] = new JsonObject { ["name"] = "Defaults" },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        (await host.Authoring.PostJson($"entries/{defaultsId}/publish")).Expect(HttpStatusCode.OK);
        var defaults = (await host.Authoring.GetJson($"entries/{defaultsId}")).Expect(HttpStatusCode.OK).Json["fields"]!.AsObject();
        Assert.Equal((fresh.On, fresh.Auto, fresh.Note, fresh.NewNote),
            ((bool)defaults["on"]!, (bool)defaults["auto"]!, (string)defaults["note"]!, (string)defaults["newNote"]!));
        Assert.Null(defaults["contact"]);
        var defaultsTyped = Assert.Single(await reader.Query<InheritedFields>().Where("id", Guid.Parse(defaultsId)).ToListAsync(Ct)).Entry;
        Assert.Equal((fresh.On, fresh.Auto, fresh.Note, fresh.NewNote, (string?)null),
            (defaultsTyped.On, defaultsTyped.Auto, defaultsTyped.Note, defaultsTyped.NewNote, defaultsTyped.Contact));
    }
}
