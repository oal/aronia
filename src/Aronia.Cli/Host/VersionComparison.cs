using System.Globalization;

namespace Aronia.Cli.Host;

/// <summary>
/// Semantic version order for the CLI and host versions (docs/spec/08-agents.md#cli): build metadata after + is ignored,
/// numeric prerelease identifiers compare as numbers, and an unreadable version returns null so a command still runs.
/// </summary>
internal static class VersionComparison
{
    /// <summary>Compares two semantic versions: negative when the left is older, positive when newer, zero when equal, null when either can't be read.</summary>
    public static int? Compare(string? left, string? right)
    {
        if (TryParse(left) is not { } a || TryParse(right) is not { } b)
        {
            return null;
        }
        var core = a.Major.CompareTo(b.Major);
        if (core == 0)
        {
            core = a.Minor.CompareTo(b.Minor);
        }
        if (core == 0)
        {
            core = a.Patch.CompareTo(b.Patch);
        }
        if (core != 0)
        {
            return core;
        }
        if (a.Pre.Length == 0 || b.Pre.Length == 0)
        {
            return a.Pre.Length == b.Pre.Length ? 0 : a.Pre.Length == 0 ? 1 : -1;
        }
        for (var i = 0; i < Math.Min(a.Pre.Length, b.Pre.Length); i++)
        {
            var leftPart = a.Pre[i];
            var rightPart = b.Pre[i];
            if (leftPart == rightPart)
            {
                continue;
            }
            var leftNumeric = IsNumeric(leftPart);
            var rightNumeric = IsNumeric(rightPart);
            if (leftNumeric && rightNumeric)
            {
                return leftPart.Length != rightPart.Length
                    ? leftPart.Length.CompareTo(rightPart.Length)
                    : string.CompareOrdinal(leftPart, rightPart);
            }
            if (leftNumeric != rightNumeric)
            {
                return leftNumeric ? -1 : 1;
            }
            return string.CompareOrdinal(leftPart, rightPart);
        }
        return a.Pre.Length.CompareTo(b.Pre.Length);
    }

    /// <summary>A version without the build metadata that follows +.</summary>
    public static string StripBuildMetadata(string version)
    {
        var trimmed = version.Trim();
        var plus = trimmed.IndexOf('+');
        return plus < 0 ? trimmed : trimmed[..plus];
    }

    private readonly record struct Parsed(ulong Major, ulong Minor, ulong Patch, string[] Pre);

    private static Parsed? TryParse(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return null;
        }
        var core = StripBuildMetadata(version);
        var dash = core.IndexOf('-');
        var numeric = dash < 0 ? core : core[..dash];
        var prerelease = dash < 0 ? null : core[(dash + 1)..];
        var parts = numeric.Split('.');
        if (parts.Length != 3
            || !TryNumber(parts[0], out var major)
            || !TryNumber(parts[1], out var minor)
            || !TryNumber(parts[2], out var patch))
        {
            return null;
        }
        var pre = Array.Empty<string>();
        if (prerelease is not null)
        {
            pre = prerelease.Split('.');
            if (pre.Length == 0)
            {
                return null;
            }
            foreach (var part in pre)
            {
                if (part.Length == 0 || !part.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
                {
                    return null;
                }
                if (IsNumeric(part) && part.Length > 1 && part[0] == '0')
                {
                    return null;
                }
            }
        }
        return new Parsed(major, minor, patch, pre);
    }

    private static bool TryNumber(string text, out ulong value)
    {
        value = 0;
        return text.Length > 0
            && (text.Length == 1 || text[0] != '0')
            && text.All(char.IsAsciiDigit)
            && ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static bool IsNumeric(string text) => text.Length > 0 && text.All(char.IsAsciiDigit);
}
