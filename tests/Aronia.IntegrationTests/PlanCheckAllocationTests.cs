using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using Aronia.Plans;
using Aronia.Problems;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>Allocation-measuring tests run alone, so no other test's allocations land on the same thread or process.</summary>
[CollectionDefinition("PlanCheckAllocation", DisableParallelization = true)]
public sealed class PlanCheckAllocationCollection;

/// <summary>
/// plans.check's cost, by bytes allocated (issue 507): invalid locales make no per-locale snapshots; a simple field's set
/// copies only that field; structural sets walk and copy the part's components, all charged to the plan-relative budget
/// (1,000,000 nodes plus 20 times the plan's own nodes) and stopped with tooComplex.
/// </summary>
[Collection("PlanCheckAllocation")]
public sealed class PlanCheckAllocationTests
{
    private static readonly Guid Seed = new("4b0d6f2e-8c3a-4e1f-9d7b-2a5c6e8f1b30");

    private static JsonObject LargeNoteWithSets(int components, int steps, Func<int, string>? locale = null, bool changeLargeField = false)
    {
        var sections = new JsonArray();
        for (var i = 0; i < components; i++)
        {
            sections.Add(new JsonObject { ["type"] = "hero", ["key"] = $"s{i}", ["fields"] = new JsonObject { ["headline"] = "v" + i } });
        }
        var all = new JsonArray
        {
            new JsonObject
            {
                ["create"] = "note", ["key"] = "large", ["locale"] = "en",
                ["fields"] = new JsonObject { ["heading"] = "H", ["sections"] = sections },
            },
        };
        for (var i = 0; i < steps; i++)
        {
            var fields = changeLargeField
                ? new JsonObject { [$"sections[k:s{i % components}].headline"] = "x" + i }
                : new JsonObject { ["heading"] = "h" + i };
            var step = new JsonObject { ["set"] = new JsonObject { ["$key"] = "large" }, ["fields"] = fields };
            if (locale is not null)
            {
                step["locale"] = locale(i);
            }
            else
            {
                step["locale"] = "en";
            }
            all.Add(step);
        }
        return JsonNode.Parse($$"""{ "version": 1, "namespace": "{{Seed}}", "steps": {{all.ToJsonString()}} }""")!.AsObject();
    }

    private static JsonArray HeroComponents(int count, string prefix = "s")
    {
        var array = new JsonArray();
        for (var i = 0; i < count; i++)
        {
            array.Add(new JsonObject { ["type"] = "hero", ["key"] = $"{prefix}{i}", ["fields"] = new JsonObject { ["headline"] = "v" + i } });
        }
        return array;
    }

    private static JsonObject BlocksPlan(int sections, int steps, bool changed)
    {
        var blocks = new JsonArray(new JsonObject { ["type"] = "hero", ["key"] = "b", ["fields"] = new JsonObject { ["headline"] = "h0" } });
        var all = new JsonArray
        {
            new JsonObject
            {
                ["create"] = "note", ["key"] = "large", ["locale"] = "en",
                ["fields"] = new JsonObject { ["heading"] = "H", ["sections"] = HeroComponents(sections), ["blocks"] = blocks.DeepClone() },
            },
        };
        for (var i = 1; i < steps; i++)
        {
            var value = new JsonArray(new JsonObject { ["type"] = "hero", ["key"] = "b", ["fields"] = new JsonObject { ["headline"] = changed ? "h" + i : "h0" } });
            all.Add(new JsonObject { ["set"] = new JsonObject { ["$key"] = "large" }, ["locale"] = "en", ["fields"] = new JsonObject { ["blocks"] = value } });
        }
        return JsonNode.Parse($$"""{ "version": 1, "namespace": "{{Seed}}", "steps": {{all.ToJsonString()}} }""")!.AsObject();
    }

    private static JsonObject BodyPlan(int components, int steps, bool changed)
    {
        var all = new JsonArray
        {
            new JsonObject
            {
                ["create"] = "landingPage", ["key"] = "root", ["site"] = "main",
                ["fields"] = new JsonObject { ["slug"] = "root", ["heading"] = "Root", ["publishedOn"] = "2027-03-01" },
            },
            new JsonObject { ["create"] = "author", ["key"] = "author", ["fields"] = new JsonObject { ["name"] = "Author" } },
            new JsonObject
            {
                ["create"] = "article", ["key"] = "article", ["site"] = "main", ["parent"] = new JsonObject { ["$key"] = "root" },
                ["fields"] = new JsonObject
                {
                    ["slug"] = "article", ["heading"] = "H", ["publishedOn"] = "2027-03-01",
                    ["author"] = new JsonObject { ["$key"] = "author" },
                    ["sections"] = HeroComponents(components),
                    ["body"] = new JsonObject { ["$markdown"] = "p" },
                },
            },
        };
        for (var i = 1; i < steps - 2; i++)
        {
            all.Add(new JsonObject
            {
                ["set"] = new JsonObject { ["$key"] = "article" }, ["locale"] = "en",
                ["fields"] = new JsonObject { ["body"] = new JsonObject { ["$markdown"] = changed ? "p" + i : "p" } },
            });
        }
        return JsonNode.Parse($$"""{ "version": 1, "namespace": "{{Seed}}", "steps": {{all.ToJsonString()}} }""")!.AsObject();
    }

    private sealed record Refusal(string Detail, string Hint, long Bytes, double Ms);

    private static async Task<Refusal> MeasureRefusalAsync(AroniaTestHost host, JsonObject plan)
    {
        var document = System.Text.Json.JsonSerializer.Deserialize<PlanDocument>(plan.ToJsonString(), Aronia.Json.AroniaJson.Options)!;
        var before = GC.GetTotalAllocatedBytes(precise: true);
        var watch = Stopwatch.StartNew();
        try
        {
            _ = await host.ExecuteAsync(new CheckPlan { Plan = document });
            throw new InvalidOperationException("The plan was expected to be refused with tooComplex.");
        }
        catch (ProblemException ex)
        {
            watch.Stop();
            var after = GC.GetTotalAllocatedBytes(precise: true);
            Assert.Equal("usage", ex.Problem.Code.WireName());
            Assert.Equal("tooComplex", ex.Problem.Reason);
            return new Refusal(ex.Problem.Detail ?? "", ex.Problem.Hint ?? "", after - before, watch.Elapsed.TotalMilliseconds);
        }
    }

    private static async Task<(long Work, long Bytes, int Problems)> MeasureAllocatedAsync(AroniaTestHost host, JsonObject plan)
    {
        var document = System.Text.Json.JsonSerializer.Deserialize<PlanDocument>(plan.ToJsonString(), Aronia.Json.AroniaJson.Options)!;
        var before = GC.GetTotalAllocatedBytes(precise: true);
        var watch = Stopwatch.StartNew();
        var result = await host.ExecuteAsync(new CheckPlan { Plan = document });
        watch.Stop();
        var after = GC.GetTotalAllocatedBytes(precise: true);
        return (result.Work, after - before, result.ProblemCount);
    }

    [Fact]
    public async Task Invalid_locales_do_not_copy_snapshots_or_drafts()
    {
        await using var host = await Hosts.StartAsync();
        var baseline = await MeasureAllocatedAsync(host, LargeNoteWithSets(1_500, 0, i => $"x{i}"));
        var small = await MeasureAllocatedAsync(host, LargeNoteWithSets(1_500, 2_000, i => $"x{i}"));
        var large = await MeasureAllocatedAsync(host, LargeNoteWithSets(1_500, 8_000, i => $"x{i}"));
        Assert.Equal(8_000, large.Problems);
        // Four times the steps allocate about four times as much beyond the one large entry, not sixteen; the old
        // per-locale snapshot copies made this gigabytes.
        var smallExtra = Math.Max(1, small.Bytes - baseline.Bytes);
        var largeExtra = Math.Max(1, large.Bytes - baseline.Bytes);
        Assert.True(large.Bytes < 500_000_000, $"8,000 invalid-locale sets allocated {large.Bytes:N0} bytes");
        Assert.InRange((double)largeExtra / smallExtra, 3.0, 6.5);
    }

    [Fact]
    public async Task Many_sets_on_a_large_entry_copy_only_the_changed_field()
    {
        await using var host = await Hosts.StartAsync();
        var baseline = await MeasureAllocatedAsync(host, LargeNoteWithSets(2_000, 0));
        var small = await MeasureAllocatedAsync(host, LargeNoteWithSets(2_000, 500));
        var large = await MeasureAllocatedAsync(host, LargeNoteWithSets(2_000, 2_000));
        Assert.Equal(0, large.Problems);
        Assert.True(large.Bytes < 120_000_000, $"2,000 sets on 2,000 components allocated {large.Bytes:N0} bytes");
        var smallExtra = Math.Max(1, small.Bytes - baseline.Bytes);
        var largeExtra = Math.Max(1, large.Bytes - baseline.Bytes);
        Assert.InRange((double)largeExtra / smallExtra, 3.0, 6.5);
    }

    public static TheoryData<string, bool, bool> StructuralCases => new()
    {
        { "note blocks changed", true, true },
        { "note blocks unchanged", true, false },
        { "article body changed", false, true },
        { "article body unchanged", false, false },
    };

    [Theory]
    [MemberData(nameof(StructuralCases))]
    public async Task Structural_sets_on_a_large_entry_stop_at_the_budget_with_bounded_allocation(string name, bool blocks, bool changed)
    {
        await using var host = await Hosts.StartAsync();
        // A full 50,000-step plan: the budget grows by 20 times the plan's own nodes and must still stop the walk.
        var plan = blocks ? BlocksPlan(2_000, 50_000, changed) : BodyPlan(1_000, 50_000, changed);
        var refusal = await MeasureRefusalAsync(host, plan);
        Assert.True(refusal.Detail.Contains("the plan's values", StringComparison.Ordinal), $"{name}: {refusal.Detail}");
        Assert.Contains("Split the plan", refusal.Hint, StringComparison.Ordinal);
        Assert.Contains("aronia apply --dry-run", refusal.Hint, StringComparison.Ordinal);
        Assert.True(refusal.Bytes < 500_000_000, $"{name}: {refusal.Ms:F0} ms, {refusal.Bytes:N0} bytes");
        Assert.True(refusal.Ms < 10_000, $"{name}: took {refusal.Ms:F0} ms");
    }

}
