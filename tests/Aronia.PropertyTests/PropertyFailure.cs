namespace Aronia.PropertyTests;

/// <summary>A property that doesn't hold, with the step and what differed.</summary>
public sealed class PropertyFailure(string message, Exception? inner = null) : Exception(message, inner);
