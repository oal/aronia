using Aronia.Problems;

namespace Aronia.Operations;

/// <summary>The sizes an operation's input can be declared with (<see cref="OperationAttribute.MaxInputBytes"/>), in bytes of JSON.</summary>
public static class InputSizes
{
    /// <summary>What an operation takes that declares nothing: more than any input of names, ids and settings.</summary>
    public const int Default = 1024 * 1024;

    /// <summary>An operation that takes an entry's content, or many documents.</summary>
    public const int Content = 16 * 1024 * 1024;

    /// <summary>An operation that takes many entries at once: a plan, a page of another environment's changes.</summary>
    public const int Bulk = 30_000_000;
}

/// <summary>
/// How large each operation's input may be: what its definition declares, or the setting the definition names where a host has it
/// (<see cref="OperationAttribute.MaxInputBytesSetting"/>). Every surface asks before it parses an input, or as soon as it has one.
/// </summary>
public sealed class OperationLimits(Func<string, int?>? setting = null)
{
    public int MaxInputBytes(OperationDescriptor operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        var m = operation.Metadata;
        return m.MaxInputBytesSetting is { } name && setting?.Invoke(name) is { } configured ? configured : m.MaxInputBytes;
    }

    /// <summary>Refuses an input that a surface got already parsed, or in a message of its own (a tool call's arguments).</summary>
    public void Check(OperationDescriptor operation, long bytes)
    {
        if (bytes > MaxInputBytes(operation))
        {
            throw TooLarge(MaxInputBytes(operation), operation.Metadata.MaxInputBytesSetting);
        }
    }

    public static ProblemException TooLarge(int bytes, string? setting) =>
        Fail.Usage(UsageReason.TooComplex, $"The request body is larger than {bytes} bytes{(setting is null ? "" : $" ({setting})")}.", "Send a smaller request.");
}
