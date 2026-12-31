using System.Globalization;
using Aronia.Problems;

namespace Aronia.Operations;

/// <summary>The position cursor of the event lists (<c>entries.events</c> and <c>events.list</c>).</summary>
internal static class CursorPosition
{
    /// <summary>The position a cursor continues before, or null when no cursor was given.</summary>
    public static long? Parse(string? cursor, string operation)
    {
        if (cursor is null)
        {
            return null;
        }
        return long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var position) && position > 0
            ? position
            : throw Fail.Usage(UsageReason.BadCursor, $"'cursor' isn't a cursor {operation} gave out.", "Pass the 'next' of the previous page, unchanged.",
                [new ProblemError("/cursor", "badCursor", $"not a cursor from {operation}")]);
    }
}
