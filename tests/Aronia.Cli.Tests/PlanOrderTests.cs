using System.Text.Json.Nodes;
using Aronia.Cli.Plans;

namespace Aronia.Cli.Tests;

/// <summary><c>export --into</c>'s step order without a host: sequence building, sibling swaps, shells and image set moves.</summary>
public sealed class PlanOrderTests
{
    private static JsonObject Step(string label) => new() { ["label"] = label };

    private static JsonObject Create(string label, string id) => new() { ["create"] = id, ["label"] = label };

    private static JsonObject Set(string label, string target) => new() { ["set"] = target, ["label"] = label };

    private static JsonObject Maker(string label, string asset) => new() { ["makes"] = asset, ["label"] = label };

    private static IEnumerable<string> Labels(IEnumerable<object> items) =>
        items.Select(item => item is string id ? "id:" + id : (string?)((JsonObject)item)["label"] ?? "?");

    private static string? EntryOf(JsonObject step) =>
        (string?)step["create"] ?? (step["set"] is JsonValue value && value.TryGetValue<string>(out var id) ? id : null);

    private static PlanShells.Unit Unit(string id, params string[] synthetics) => new()
    {
        Id = id,
        Entry = null!,
        Key = null,
        Before = null,
        HostCreateStep = new JsonObject(),
        CreateStep = new JsonObject(),
        CreateFields = new JsonObject(),
        CreateHadFields = false,
        Types = null!,
        CreateLocale = "en",
        HostCreateLocale = "en",
        HostCreateFields = new JsonObject(),
        HostValues = [],
        HasVariants = false,
        LocaleChanged = false,
        PlannedVisibility = false,
        CreateWriter = null!,
        OriginalSets = [],
        Synthetics = [.. synthetics.Select(label => new PlanShells.SyntheticShell(Step(label), new JsonObject(), null!))],
    };

    private static Func<object, string, Task<bool>> Makes =>
        (item, asset) => Task.FromResult((item is string id && string.Equals(id, asset, StringComparison.OrdinalIgnoreCase))
            || (item is JsonObject step && string.Equals((string?)step["makes"], asset, StringComparison.Ordinal)));

    private static string? ImageOf(JsonObject step) =>
        step["set"] is JsonValue value && value.TryGetValue<string>(out var asset) ? asset : null;

    [Fact]
    public void BuildSequence_keeps_step_places_and_adds_new_entries_with_their_synthetic_steps()
    {
        var builtA = Step("built-a");
        var setA = Set("set-a", "a");
        var createA = Create("create-a", "a");
        var duplicateCreateA = Create("duplicate-create-a", "a");
        var orphanSetA = Set("orphan-set-a", "a");
        var dropped = Step("dropped");
        var moveX = new JsonObject { ["move"] = "x", ["label"] = "move-x" };
        var goneCreate = Create("gone", "gone");
        var keep = Create("keep", "keep");
        var synthA = Step("synth-a");
        var synthNew = Step("synth-new");
        var originals = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase) { ["a"] = createA };
        var units = new Dictionary<string, PlanShells.Unit>(StringComparer.OrdinalIgnoreCase)
        {
            ["a"] = Unit("a", "synth-a"),
            ["new"] = Unit("new", "synth-new"),
        };
        var sequence = PlanOrder.BuildSequence(
            [setA, createA, duplicateCreateA, orphanSetA, dropped, moveX, goneCreate, keep],
            new HashSet<JsonObject> { dropped },
            new HashSet<string>(StringComparer.Ordinal) { "a" },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "gone" },
            originals,
            units,
            new Dictionary<JsonObject, JsonObject> { [setA] = builtA },
            ["a", "new"],
            EntryOf);

        Assert.Equal(["built-a", "id:a", "synth-a", "move-x", "keep", "id:new", "synth-new"], Labels(sequence));
    }

    [Fact]
    public void SwapSiblings_swaps_only_the_members_create_step_slots()
    {
        var between = Step("between");
        var sequence = new List<object> { "a", between, "b", "c" };

        PlanOrder.SwapSiblings(sequence, ["a", "b"], ["b", "a"]);

        Assert.Equal(["id:b", "between", "id:a", "id:c"], Labels(sequence));
        Assert.Same(between, sequence[1]);
    }

    [Fact]
    public void PositionSynthetics_puts_each_units_synthetic_steps_right_after_its_create_step()
    {
        var a = Unit("a", "synth-a1", "synth-a2");
        var b = Unit("b", "synth-b");
        var sequence = new List<object> { a.Synthetics[0].Step, "A", Step("other"), "b", a.Synthetics[1].Step, b.Synthetics[0].Step };

        PlanOrder.PositionSynthetics(sequence, [a, b]);

        Assert.Equal(["id:A", "synth-a1", "synth-a2", "other", "id:b", "synth-b"], Labels(sequence));
    }

    [Fact]
    public async Task MoveEarlyImageSets_moves_sets_before_the_first_maker_after_it_and_leaves_an_original_images_sets()
    {
        var one = Set("set-one", "img");
        var two = Set("set-two", "img");
        var owned = Set("set-owned", "owned");
        var ownedMaker = Maker("maker-owned", "owned");
        var maker = Maker("maker", "img");
        var sequence = new List<object> { one, two, owned, ownedMaker, maker };
        var originals = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase) { ["owned"] = Step("orig-owned") };

        await PlanOrder.MoveEarlyImageSetsAsync(sequence, originals, ImageOf, Makes);

        Assert.Equal(["set-owned", "maker-owned", "maker", "set-one", "set-two"], Labels(sequence));
    }

    [Fact]
    public async Task RemoveOrMoveImageSets_removes_unnamed_sets_and_moves_named_ones_while_keeping_original_sets_and_order()
    {
        var earlyOne = Set("set-early-one", "img");
        var earlyTwo = Set("set-early-two", "img");
        var owned = Set("set-owned", "owned");
        var maker = Maker("maker", "img");
        var gone = Set("set-gone", "gone");
        var sequence = new List<object> { earlyOne, earlyTwo, owned, maker, gone };
        var originals = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase) { ["owned"] = Step("orig-owned") };

        var removed = await PlanOrder.RemoveOrMoveImageSetsAsync(
            sequence,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "img", "owned" },
            originals,
            ImageOf,
            Makes);

        Assert.Equal(["set-owned", "maker", "set-early-one", "set-early-two"], Labels(sequence));
        Assert.Equal(["gone"], removed.Select(r => r.Asset));
    }

    [Fact]
    public async Task MoveEarlyImageSets_leaves_a_set_without_a_maker_and_one_already_after_its_maker()
    {
        var noMaker = Set("set-no-maker", "img");
        var other = Step("other");
        var noMakerSequence = new List<object> { noMaker, other };
        var originals = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);

        await PlanOrder.MoveEarlyImageSetsAsync(noMakerSequence, originals, ImageOf, Makes);

        Assert.Equal(["set-no-maker", "other"], Labels(noMakerSequence));

        var maker = Maker("maker", "img");
        var late = Set("set-late", "img");
        var lateSequence = new List<object> { maker, late };

        await PlanOrder.MoveEarlyImageSetsAsync(lateSequence, originals, ImageOf, Makes);

        Assert.Equal(["maker", "set-late"], Labels(lateSequence));
    }

    [Fact]
    public async Task MoveEarlyImageSets_leaves_a_non_image_set_step_in_place()
    {
        var note = Set("set-note", "note");
        var image = Set("set-image", "img");
        var maker = Maker("maker", "img");
        var sequence = new List<object> { note, image, maker };
        static string? ImageOnly(JsonObject step) =>
            step["set"] is JsonValue value && value.TryGetValue<string>(out var asset) && asset == "img" ? asset : null;

        await PlanOrder.MoveEarlyImageSetsAsync(sequence, new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase), ImageOnly, Makes);

        Assert.Equal(["set-note", "maker", "set-image"], Labels(sequence));
    }

    [Fact]
    public async Task RemoveOrMoveImageSets_leaves_a_named_set_already_after_its_maker()
    {
        var maker = Maker("maker", "img");
        var late = Set("set-late", "img");
        var other = Step("other");
        var sequence = new List<object> { maker, late, other };

        var removed = await PlanOrder.RemoveOrMoveImageSetsAsync(
            sequence,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "img" },
            new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase),
            ImageOf,
            Makes);

        Assert.Equal(["maker", "set-late", "other"], Labels(sequence));
        Assert.Empty(removed);
    }
}
