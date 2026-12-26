using Xunit.Sdk;
using Xunit.v3;

[assembly: TestCollectionOrderer(typeof(Aronia.IntegrationTests.SlowestFirst))]

namespace Aronia.IntegrationTests;

/// <summary>
/// Starts the classes that take longest first. A class's tests run one after another, so a long class that starts late
/// keeps the suite waiting on one thread while the others are done. The order is all this changes; a name that no longer
/// matches a class only loses its head start. Refresh the list from a run's TRX (the sum of each class's durations).
/// </summary>
public sealed class SlowestFirst : ITestCollectionOrderer
{
    private static readonly string[] First =
    [
        nameof(ScheduledMoveTests), nameof(ManyEntryLocksTests), nameof(DeepTreeTests), nameof(SyncTests), nameof(RemoteMcpTests),
        nameof(VectorSearchTests), nameof(RetiredFieldRulesTests), nameof(QueryApiTests), nameof(PlanCheckTests),
        nameof(DerivedDraftRouteTests), nameof(Reading.TypedReadTests), nameof(SearchSnippetTests), nameof(WebhookDocumentTests),
    ];

    public IReadOnlyCollection<TTestCollection> OrderTestCollections<TTestCollection>(IReadOnlyCollection<TTestCollection> testCollections)
        where TTestCollection : ITestCollection =>
        [.. testCollections.OrderBy(c => Rank(c.TestCollectionDisplayName)).ThenBy(c => c.TestCollectionDisplayName, StringComparer.Ordinal)];

    private static int Rank(string collection)
    {
        // "Test collection for Aronia.IntegrationTests.SyncTests (id: …)"
        for (var i = 0; i < First.Length; i++)
        {
            if (collection.Contains($".{First[i]} ", StringComparison.Ordinal))
            {
                return i;
            }
        }
        return First.Length;
    }
}
