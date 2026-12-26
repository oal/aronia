namespace Aronia.Hosting;

/// <summary>
/// Marks the exception a database provider throws while parsing a connection string from configuration, so a host can report
/// that as the connection string's fault without taking every <see cref="ArgumentException"/> for one.
/// </summary>
public static class ConnectionStringFailure
{
    private const string Key = "Aronia.ConnectionStringFailure";

    /// <summary>Marks <paramref name="exception"/> and returns it, to rethrow.</summary>
    public static T Mark<T>(T exception) where T : Exception
    {
        ArgumentNullException.ThrowIfNull(exception);
        exception.Data[Key] = true;
        return exception;
    }

    /// <summary>Whether this exception, or one it wraps, came from parsing a connection string.</summary>
    public static bool Is(Exception exception)
    {
        for (var at = exception; at is not null; at = at.InnerException)
        {
            if (at.Data.Contains(Key))
            {
                return true;
            }
        }
        return false;
    }
}
