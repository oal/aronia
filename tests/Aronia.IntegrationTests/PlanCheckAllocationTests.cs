using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using Aronia.Plans;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>Allocation-measuring tests run alone, so no other test's allocations land on the same thread or process.</summary>
[CollectionDefinition("PlanCheckAllocation", DisableParallelization = true)]
public sealed class PlanCheckAllocationCollection;

/// <summary>
/// plans.check's cost, by bytes allocated (issue 507): invalid locales make no per-locale snapshots and sets on a large
/// entry copy only the field they change, with copied work bounded by Aronia:Plans:CheckCopyLimit.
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

    [Fact]
    public async Task Too_many_copied_nodes_refuse_with_too_complex()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Plans:CheckCopyLimit"] = "5000" });
        var plan = LargeNoteWithSets(200, 200, changeLargeField: true);
        var reply = await host.Authoring.PostJson("plans/check", new JsonObject { ["plan"] = plan.DeepClone() });
        reply.Expect(HttpStatusCode.BadRequest);
        Assert.Equal("usage", (string?)reply.Json["code"]);
        Assert.Equal("tooComplex", (string?)reply.Json["reason"]);
        Assert.Contains("CheckCopyLimit", reply.Json.ToJsonString(), StringComparison.Ordinal);
    }
}
