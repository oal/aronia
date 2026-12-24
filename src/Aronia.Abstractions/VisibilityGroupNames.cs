namespace Aronia;

/// <summary>
/// What a visibility group can be called (docs/spec/04-schema.md#visibility-groups-m20): a group an operation or the
/// Query API takes is 1 to 64 ASCII characters without spaces, '|', '&amp;' or ',' (public and signedIn are implied);
/// a model declares groups by a stricter rule (ARN0036): a lowercase letter, then ASCII letters, digits and hyphens.
/// Shared by the core and the generator; the client's visitorHeader and the visibility fixture hold the same rule.
/// </summary>
public static class VisibilityGroupNames
{
    public const int MaxLength = 64;

    /// <summary>The rule a read token's group and a visitor's group follow, as a hint says it.</summary>
    public const string Rule = "1 to 64 ASCII characters without spaces, '|', '&' or ','; public and signedIn are implied";

    /// <summary>Whether <paramref name="name"/> is a group name a read token or a visibility may take.</summary>
    public static bool IsName(string? name)
    {
        if (name is not { Length: > 0 } || name.Length > MaxLength || name is "public" or "signedIn")
        {
            return false;
        }
        foreach (var c in name)
        {
            if (c < '\x21' || c > '\x7e' || c is '|' or '&' or ',')
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Whether <paramref name="name"/> can be declared by <c>[assembly: VisibilityGroup]</c> (ARN0036).</summary>
    public static bool IsDeclaredName(string? name)
    {
        if (name is null || !IsName(name) || name == "nobody" || name[0] < 'a' || name[0] > 'z')
        {
            return false;
        }
        for (var i = 1; i < name.Length; i++)
        {
            var c = name[i];
            if (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-')
            {
                continue;
            }
            return false;
        }
        return true;
    }
}
