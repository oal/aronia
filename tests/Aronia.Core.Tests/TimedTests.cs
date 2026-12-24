namespace Aronia.Core.Tests;

/// <summary>
/// Tests that compare how long two sizes of input take. They run with nothing beside them: a test that allocates much at the same time
/// slows the larger of the two more than the smaller.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public static class TimedTests
{
    public const string Name = "Timed";
}
