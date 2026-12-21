using System.Diagnostics.Metrics;

namespace Aronia.Statistics;

/// <summary>The module's own metrics. Their tags name kinds of events and what became of them: never a site, a term, a path or a bot.</summary>
public static class StatisticsMetrics
{
    public static readonly Meter Meter = new("Aronia.Statistics");

    internal static class Outcome
    {
        /// <summary>Written.</summary>
        public const string Counted = "counted";

        /// <summary>Sent on by a host that serves the site alone.</summary>
        public const string Forwarded = "forwarded";

        /// <summary>Not something that is counted: no site, a text the privacy rules refuse, a client that is no bot; or lost on the way to the CMS.</summary>
        public const string Dropped = "dropped";

        /// <summary>Switched off.</summary>
        public const string Filtered = "filtered";

        /// <summary>Of an entry that isn't published there.</summary>
        public const string Unpublished = "unpublished";

        /// <summary>More than waits at once.</summary>
        public const string Overflow = "overflow";
    }

    private static readonly Counter<long> Events = Meter.CreateCounter<long>("aronia.statistics.events", description: "What came in to be counted, by type and what became of it");
    internal static readonly Histogram<double> FlushDuration = Meter.CreateHistogram<double>("aronia.statistics.flush.duration", "ms", "How long writing the counts took");
    internal static readonly Counter<long> FlushFailures = Meter.CreateCounter<long>("aronia.statistics.flush.failures", description: "Times the counts couldn't be written and wait for the next try");

    internal static void Record(StatisticsEventType type, string outcome, long count = 1)
    {
        if (count > 0)
        {
            Events.Add(count, new KeyValuePair<string, object?>("type", StatisticsEventJson.NameOf(type)), new KeyValuePair<string, object?>("outcome", outcome));
        }
    }
}
