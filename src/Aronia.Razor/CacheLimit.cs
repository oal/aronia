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

    /// <summary>
    /// A limit in whole seconds, rounded down and capped at the largest a <c>Cache-Control</c> takes. Zero, a negative one and
    /// less than a second are 0, which keeps the page out of caches: a limit computed from "until the next event" gets there.
    /// </summary>
    public static int Seconds(TimeSpan limit) => limit < TimeSpan.FromSeconds(1) ? 0 : (int)Math.Min(limit.Ticks / TimeSpan.TicksPerSecond, int.MaxValue);

    /// <summary>
    /// <paramref name="cacheControl"/> with the limit applied: <c>max-age</c> and <c>s-maxage</c> are no longer than it (with
    /// neither, <c>s-maxage</c> is added), and <c>stale-while-revalidate</c> and <c>stale-if-error</c> don't reach past it.
    /// <c>private</c> and <c>no-store</c> win over it. A limit of 0 is <c>no-store</c> (<c>private, no-store</c> where it
    /// was private). A value the limit doesn't shorten comes back as it is.
    /// </summary>
    public static string Apply(string cacheControl, int limit)
    {
        var directives = cacheControl.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Directive.Parse).ToList();
        if (directives.Any(d => d.Name == "no-store"))
        {
            return cacheControl;
        }
        // A private that names headers keeps only those from shared caches.
        var oneVisitors = directives.Any(d => d is { Name: "private", HasValue: false });
        if (limit == 0)
        {
            return oneVisitors ? "private, no-store" : "no-store";
        }
        if (oneVisitors)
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
            if (directives[i] is { Name: "stale-while-revalidate" or "stale-if-error", Value: { } value } directive && value > left)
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
    // Components that resume after an await may run at once, on other threads.
    private readonly Lock _lock = new();
    private readonly List<string> _setBy = [];
    private int? _seconds;

    /// <summary>The shortest limit set so far, in seconds; null when none was.</summary>
    public int? Seconds
    {
        get
        {
            lock (_lock)
            {
                return _seconds;
            }
        }
    }

    /// <summary>Whether the response's headers are written, so no limit can change them.</summary>
    public bool Closed { get; set; }

    public void Add(int seconds, string by)
    {
        lock (_lock)
        {
            if (_seconds is null || seconds < _seconds)
            {
                _seconds = seconds;
                _setBy.Clear();
            }
            if (seconds == _seconds && !_setBy.Contains(by))
            {
                _setBy.Add(by);
            }
        }
    }

    /// <summary>What the development header shows, in the printable ASCII a header takes.</summary>
    public string Describe()
    {
        lock (_lock)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{_seconds}; set by {string.Join(", ", _setBy.Select(n => new string([.. n.Select(c => c is >= ' ' and <= '~' ? c : '?')])))}");
        }
    }
}
