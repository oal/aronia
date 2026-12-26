using System.Globalization;

namespace Aronia.Razor;

/// <summary>
/// The page cache limit's rule (docs/spec/07-frontend.md#cache-limits), which <c>@aronia-cms/client</c> has in TypeScript
/// too (<c>cacheLimit.ts</c>): both run tests/fixtures/cache/cases.json.
/// </summary>
internal static class CacheLimitRules
{
    /// <summary>The response header a development answer carries when a page or component limited its cache.</summary>
    public const string Header = "X-Aronia-Cache-Limit";

    /// <summary>A limit in whole seconds, rounded down and capped at the largest a <c>Cache-Control</c> takes; less than one second is refused.</summary>
    public static int Seconds(TimeSpan limit) => limit >= TimeSpan.FromSeconds(1)
        ? (int)Math.Min(limit.Ticks / TimeSpan.TicksPerSecond, int.MaxValue)
        : throw new ArgumentOutOfRangeException(nameof(limit), limit, "CacheAtMost takes at least one second. Use Cache-Control: no-store to keep a page out of caches.");

    /// <summary>
    /// <paramref name="cacheControl"/> with the limit applied: <c>max-age</c> and <c>s-maxage</c> are no longer than it (with
    /// neither, <c>s-maxage</c> is added), and <c>stale-while-revalidate</c> doesn't reach past it. <c>private</c> and
    /// <c>no-store</c> win over it. A value the limit doesn't shorten comes back as it is.
    /// </summary>
    public static string Apply(string cacheControl, int limit)
    {
        var directives = cacheControl.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Directive.Parse).ToList();
        // A private that names headers keeps only those from shared caches.
        if (directives.Any(d => d.Name == "no-store" || d is { Name: "private", HasValue: false }))
        {
            return cacheControl;
        }
        var changed = false;
        long? shared = null, fallback = null;
        for (var i = 0; i < directives.Count; i++)
        {
            var directive = directives[i];
            if (directive.Name is not ("max-age" or "s-maxage") || directive.Value is not { } value)
            {
                continue;
            }
            var capped = Math.Min(value, limit);
            if (capped != value)
            {
                directives[i] = directive.With(capped);
                changed = true;
            }
            if (directive.Name == "s-maxage")
            {
                shared = capped;
            }
            else
            {
                fallback = capped;
            }
        }
        if (shared is null && fallback is null)
        {
            directives.Add(new("s-maxage", true, limit, string.Create(CultureInfo.InvariantCulture, $"s-maxage={limit}")));
            shared = limit;
            changed = true;
        }
        var left = Math.Max(0, limit - (shared ?? fallback ?? 0));
        for (var i = 0; i < directives.Count; i++)
        {
            if (directives[i] is { Name: "stale-while-revalidate", Value: { } value } directive && value > left)
            {
                directives[i] = directive.With(left);
                changed = true;
            }
        }
        return changed ? string.Join(", ", directives.Select(d => d.Text)) : cacheControl;
    }

    private readonly record struct Directive(string Name, bool HasValue, long? Value, string Text)
    {
#pragma warning disable CA1308 // Directive names are compared in lower case.
        public static Directive Parse(string text)
        {
            var equals = text.IndexOf('=', StringComparison.Ordinal);
            if (equals < 0)
            {
                return new(text.ToLowerInvariant(), false, null, text);
            }
            var value = text.AsSpan(equals + 1).Trim();
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            {
                value = value[1..^1];
            }
            // Digits only; more than a long holds is as large as it gets.
            long? seconds = value.Length == 0 || value.ContainsAnyExceptInRange('0', '9') ? null
                : long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : long.MaxValue;
            return new(text[..equals].Trim().ToLowerInvariant(), true, seconds, text);
        }
#pragma warning restore CA1308

        public Directive With(long seconds) =>
            this with { Value = seconds, Text = string.Create(CultureInfo.InvariantCulture, $"{Text[..Text.IndexOf('=', StringComparison.Ordinal)].Trim()}={seconds}") };
    }
}

/// <summary>A page's limits while it is rendered: the shortest wins, and who set it is kept for development.</summary>
internal sealed class CacheLimit
{
    private readonly List<string> _setBy = [];

    /// <summary>The shortest limit set so far, in seconds; null when none was.</summary>
    public int? Seconds { get; private set; }

    /// <summary>Whether the response's headers are written, so no limit can change them.</summary>
    public bool Closed { get; set; }

    public void Add(int seconds, string by)
    {
        if (Seconds is null || seconds < Seconds)
        {
            Seconds = seconds;
            _setBy.Clear();
        }
        if (seconds == Seconds && !_setBy.Contains(by))
        {
            _setBy.Add(by);
        }
    }

    /// <summary>What the development header shows, in the printable ASCII a header takes.</summary>
    public string Describe() => string.Create(CultureInfo.InvariantCulture, $"{Seconds}; set by {string.Join(", ", _setBy.Select(n => new string([.. n.Select(c => c is >= ' ' and <= '~' ? c : '?')])))}");
}
