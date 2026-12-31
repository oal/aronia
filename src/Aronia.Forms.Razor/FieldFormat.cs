using System.Globalization;

namespace Aronia.Forms.Razor;

/// <summary>Formats the low and high values of number and date inputs in the invariant form HTML expects.</summary>
internal static class FieldFormat
{
    public static string? Number(double? value) => value?.ToString(CultureInfo.InvariantCulture);

    public static string? Date(DateOnly? value) => value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
