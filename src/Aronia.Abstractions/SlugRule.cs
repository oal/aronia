namespace Aronia;

/// <summary>
/// What a slug may be: lowercase letters and digits, with hyphens and underscores inside, starting and ending with a
/// lowercase letter or digit. A route pattern's literal segment follows the same rule. One definition for
/// <see cref="Slug"/>, field validation and the generator's checks of placeholders and literals.
/// </summary>
internal static class SlugRule
{
    /// <summary>What a slug may hold, as a sentence without its example.</summary>
    public const string Description = "lowercase letters and digits, with '-' and '_' inside, starting and ending with a letter or digit";

    /// <summary>What a slug may hold, with two examples: one the generator suggests and one an old site may have had.</summary>
    public const string Message = Description + ", such as 'hello-world' or '2023_q4'";

    /// <summary>Whether a text is a slug, or a route pattern's literal segment.</summary>
    public static bool IsValid(string? value)
    {
        if (value is null || value.Length == 0 || !IsAlphanumeric(value[0]) || !IsAlphanumeric(value[value.Length - 1]))
        {
            return false;
        }
        for (var i = 1; i < value.Length - 1; i++)
        {
            var c = value[i];
            if (!IsAlphanumeric(c) && c is not ('-' or '_'))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsAlphanumeric(char c) => c is (>= 'a' and <= 'z') or (>= '0' and <= '9');
}
