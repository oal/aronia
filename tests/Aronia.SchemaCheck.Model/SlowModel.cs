using Aronia;

namespace Aronia.SchemaCheck.Model;

/// <summary>The model with one entry whose computed getter can be made slow, for a check's cancellation and overlap tests.</summary>
public sealed partial class SlowModel : IContentModel;

[Site("main", "en")]
public sealed partial class MainSite : ISite;

[Entry("item")]
public sealed partial record Item : IEntry
{
    [Title]
    public required string Name { get; init; }

    /// <summary>The test host sets <c>ARONIA_TEST_SLOW_GETTER_MS</c> to sleep per entry and writes <c>ARONIA_TEST_SLOW_MARKER</c> when it starts.</summary>
    [Computed]
    public int Slow
    {
        get
        {
            if (int.TryParse(Environment.GetEnvironmentVariable("ARONIA_TEST_SLOW_GETTER_MS"), out var ms) && ms > 0)
            {
                if (Environment.GetEnvironmentVariable("ARONIA_TEST_SLOW_MARKER") is { Length: > 0 } marker && !File.Exists(marker))
                {
                    try
                    {
                        File.WriteAllText(marker, "computing");
                    }
                    catch (IOException)
                    {
                    }
                }
                Thread.Sleep(ms);
            }
            return 1;
        }
    }
}
