namespace Aronia.PropertyTests;

/// <summary>
/// A property's programs, shared between lanes that run beside each other. Only for a property that starts a host and a
/// database of its own for every program, so that no program sees another's: as many programs run as one after another, drawn
/// the same way. A seed replays in one lane, as before. A lane that fails shrinks its program with what is left of its own
/// share only: replay the seed it printed to shrink further.
/// </summary>
internal static class Lanes
{
    private const int Count = 4;

    public static Task RunAsync(long programs, Func<long, Task> lane)
    {
        var lanes = Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED") is null ? (int)Math.Clamp(programs, 1, Count) : 1;
        return Task.WhenAll(Enumerable.Range(0, lanes).Select(n => Task.Run(() => lane((programs / lanes) + (n < programs % lanes ? 1 : 0)))));
    }
}
