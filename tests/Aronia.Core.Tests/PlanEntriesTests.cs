using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations;
using Aronia.Plans;
using Aronia.Storage;

namespace Aronia.Core.Tests;

public sealed class PlanEntriesTests
{
    /// <summary>What a title is read from is cut out of documents read whole, which stay as they are.</summary>
    [Fact]
    public void Cutting_inputs_keeps_only_the_named_values_and_leaves_the_documents_alone()
    {
        var (id, now, by) = (Guid.CreateVersion7(), DateTimeOffset.UnixEpoch, Actor.System.ToRef());
        JsonObject Data() => new() { ["title"] = new JsonObject { ["text"] = "Title" }, ["none"] = null, ["body"] = "Long" };
        VersionRow Version(int number) => new(Guid.CreateVersion7(), id, "en", number, VersionRow.Published, Data(), null, "sha256:test", [], null, by, now);
        var inputs = new EntryInputs(new EntryRow(id, "article", "main", "active", now, by, 1), [],
            [new DraftRow(id, "en", null, 3, Data(), null, ["title"], [], [], by, now)], [Version(1)], [Version(2)], null, []);

        var cut = PlanEntries.Cut(inputs, new HashSet<string> { "title", "none", "absent" });

        JsonObject[] documents = [cut.Drafts[0].Data, cut.Versions[0].Data, cut.LastVersions[0].Data];
        Assert.All(documents, d => Assert.Equal("""{"title":{"text":"Title"},"none":null}""", d.ToJsonString()));
        documents[0]["title"]!["text"] = "Changed";
        Assert.True(JsonNode.DeepEquals(Data(), inputs.Drafts[0].Data));
        Assert.Equal((3, 2), (cut.Drafts[0].Revision, cut.LastVersions[0].Number));
        Assert.Same(inputs.Entry, cut.Entry);
    }
}
