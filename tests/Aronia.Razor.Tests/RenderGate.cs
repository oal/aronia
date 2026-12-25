using Microsoft.AspNetCore.Http;

namespace Aronia.Razor.Tests;

/// <summary>Counts the renders of plain pages, and holds those a test asks it to.</summary>
public sealed class RenderGate
{
    private int _renders;

    public int Renders => Volatile.Read(ref _renders);

    /// <summary>What a render waits for, by its number from 1.</summary>
    public Func<int, HttpContext, Task> Hold { get; set; } = (_, _) => Task.CompletedTask;

    public Task PassAsync(HttpContext context) => Hold(Interlocked.Increment(ref _renders), context);
}
