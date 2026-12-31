using System.Text.Json;
using System.Text.Json.Nodes;

namespace Aronia.Statistics;

/// <summary>
/// Takes counts of how a site is read (docs/spec/10-platform.md#statistics). It never throws and never waits: a page is never
/// late because of a count. Registered by the statistics module (<c>AddStatistics()</c>); where there is none, the host counts
/// nothing.
/// </summary>
public interface IStatisticsCollector
{
    void Add(StatisticsEvent e);
}

/// <summary>What a <see cref="StatisticsEvent"/> counts.</summary>
public enum StatisticsEventType
{
    /// <summary>A person's browser showed a published page.</summary>
    View,

    /// <summary>A term somebody settled on in the site's own search.</summary>
    Search,

    /// <summary>The first result opened after a search was counted.</summary>
    SearchClick,

    /// <summary>An address the site answered with its not-found page, reported by the browser.</summary>
    Missing,

    /// <summary>A request for a page by a client that identifies as a bot.</summary>
    Fetch,
}

/// <summary>
/// One thing to count, as the site's server sends it (docs/spec/10-platform.md#statistics). Its texts are typed by strangers:
/// they are cleaned where they are counted, and never logged. Nothing in it says who the reader was; a
/// <see cref="UserAgent"/> is only ever a bot's, and only its name is kept.
/// </summary>
public sealed record StatisticsEvent
{
    public required StatisticsEventType Type { get; init; }

    /// <summary>The site the front end chose for the request; null to go by <see cref="Host"/>.</summary>
    public string? Site { get; init; }

    /// <summary>The request's public host, with its port when it has one.</summary>
    public string? Host { get; init; }

    /// <summary>The page viewed or fetched, or the result opened (<see cref="StatisticsEventType.SearchClick"/>).</summary>
    public Guid? Entry { get; init; }

    /// <summary>The locale of the page, or of the search.</summary>
    public string? Locale { get; init; }

    /// <summary>For a view: whether it is the first of a page load that came from somewhere else.</summary>
    public bool Entrance { get; init; }

    /// <summary>For an entrance: the host it came from; null when the browser didn't say.</summary>
    public string? Referrer { get; init; }

    /// <summary>For an entrance: the address's <c>utm_source</c>, which counts only when it names an AI assistant.</summary>
    public string? Source { get; init; }

    public string? Term { get; init; }

    /// <summary>For a search: how many results it gave.</summary>
    public int Results { get; init; }

    /// <summary>For a search: the result opened before it settled.</summary>
    public Guid? Click { get; init; }

    /// <summary>For a missing page, and a bot's request for one: the address's path.</summary>
    public string? Path { get; init; }

    /// <summary>For a fetch: what the client calls itself.</summary>
    public string? UserAgent { get; init; }
}

/// <summary>
/// The wire form of a <see cref="StatisticsEvent"/> (docs/spec/07-frontend.md#statistics, docs/spec/10-platform.md#statistics), read and written in one place:
/// the browser's body, which knows no site, host or fetch, and the site's, which has them.
/// </summary>
public static class StatisticsEventJson
{
    public const int MaxLocale = 35;
    public const int MaxReferrer = 253;
    public const int MaxSource = 100;
    public const int MaxTerm = 200;
    public const int MaxResults = 1_000_000;
    public const int MaxPath = 1024;
    public const int MaxHost = 260;
    public const int MaxUserAgent = 512;

    /// <summary>The events one request to the CMS may carry.</summary>
    public const int MaxEvents = 100;

    /// <summary>The bytes one request to the CMS may carry.</summary>
    public const int MaxBytes = 262_144;

    /// <summary>The bytes a browser may post to its site.</summary>
    public const int MaxBrowserBytes = 4_096;

    /// <summary>
    /// The event an object describes, or what is wrong with it. What is wrong names the property and never repeats what
    /// was sent. <paramref name="browser"/>: only what a browser may say, so neither a site, a host nor a fetch.
    /// </summary>
    public static StatisticsEvent? Read(JsonNode? node, bool browser, out string? problem)
    {
        problem = null;
        if (node is not JsonObject obj)
        {
            problem = "an event is a JSON object";
            return null;
        }
        var reader = new Reader(obj, browser);
        var read = reader.Read();
        problem = reader.Problem;
        return problem is null ? read : null;
    }

    /// <summary>The event as the CMS's collect endpoint takes it.</summary>
    public static JsonObject Write(StatisticsEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        var obj = new JsonObject { ["type"] = NameOf(e.Type), ["site"] = e.Site, ["host"] = e.Host ?? "" };
        switch (e.Type)
        {
            case StatisticsEventType.View:
                obj["entry"] = e.Entry?.ToString();
                obj["locale"] = e.Locale;
                obj["entrance"] = e.Entrance;
                obj["referrer"] = e.Entrance ? e.Referrer : null;
                obj["source"] = e.Entrance ? e.Source : null;
                break;
            case StatisticsEventType.Search:
                obj["term"] = e.Term;
                obj["locale"] = e.Locale;
                obj["results"] = e.Results;
                obj["click"] = e.Click?.ToString();
                break;
            case StatisticsEventType.SearchClick:
                obj["term"] = e.Term;
                obj["locale"] = e.Locale;
                obj["entry"] = e.Entry?.ToString();
                break;
            case StatisticsEventType.Missing:
                obj["path"] = e.Path;
                break;
            case StatisticsEventType.Fetch:
                obj["userAgent"] = Cut(e.UserAgent, MaxUserAgent);
                if (e.Entry is { } entry)
                {
                    obj["entry"] = entry.ToString();
                    obj["locale"] = e.Locale;
                }
                else
                {
                    obj["path"] = e.Path;
                }
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(e));
        }
        return obj;
    }

    public static string NameOf(StatisticsEventType type) => type switch
    {
        StatisticsEventType.View => "view",
        StatisticsEventType.Search => "search",
        StatisticsEventType.SearchClick => "searchClick",
        StatisticsEventType.Missing => "missing",
        _ => "fetch",
    };

    /// <summary>The text's first <paramref name="length"/> characters, without half a surrogate pair at the end.</summary>
    internal static string? Cut(string? text, int length) =>
        text is null || text.Length <= length ? text : text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];

    /// <summary>
    /// A browser's event has every field, null where it may be, and no empty text: anybody can post one, and what our own scripts
    /// send always has them (docs/spec/07-frontend.md#statistics; <c>browserEvent</c> in <c>@aronia-cms/client/collector</c>).
    /// </summary>
    private sealed class Reader(JsonObject obj, bool browser)
    {
        private readonly HashSet<string> _known = new(StringComparer.Ordinal) { "type" };

        public string? Problem { get; private set; }

        public StatisticsEvent? Read()
        {
            var type = Text("type", 20) switch
            {
                "view" => StatisticsEventType.View,
                "search" => StatisticsEventType.Search,
                "searchClick" => StatisticsEventType.SearchClick,
                "missing" => StatisticsEventType.Missing,
                "fetch" when !browser => StatisticsEventType.Fetch,
                _ => (StatisticsEventType?)null,
            };
            if (type is null)
            {
                Problem = "'type' isn't one that is counted here";
                return null;
            }
            var read = new StatisticsEvent
            {
                Type = type.Value,
                Site = browser ? null : Optional("site", 100),
                Host = browser ? null : Text("host", MaxHost),
            };
            read = type.Value switch
            {
                StatisticsEventType.View => read with
                {
                    Entry = Id("entry"),
                    Locale = LocaleOf(),
                    Entrance = Bool("entrance"),
                    Referrer = Optional("referrer", MaxReferrer),
                    Source = Optional("source", MaxSource),
                },
                StatisticsEventType.Search => read with
                {
                    Term = Text("term", MaxTerm),
                    Locale = LocaleOf(),
                    Results = Number("results"),
                    Click = OptionalId("click"),
                },
                StatisticsEventType.SearchClick => read with { Term = Text("term", MaxTerm), Locale = LocaleOf(), Entry = Id("entry") },
                StatisticsEventType.Missing => read with { Path = PathOf() },
                _ => Fetch(read),
            };
            foreach (var (name, _) in obj)
            {
                if (!_known.Contains(name))
                {
                    Problem ??= $"it has a property that a '{NameOf(type.Value)}' doesn't have";
                }
            }
            return read;
        }

        private StatisticsEvent Fetch(StatisticsEvent read)
        {
            // Longer than what is kept is no mistake: user agents have no limit of their own.
            _known.Add("userAgent");
            var userAgent = Value("userAgent") is { } agent ? Cut(agent, MaxUserAgent) : Fail("userAgent", "is a text");
            read = read with { UserAgent = userAgent };
            if (obj.ContainsKey("entry") == obj.ContainsKey("path"))
            {
                Problem ??= "a 'fetch' has an 'entry' and its 'locale', or a 'path'";
                return read;
            }
            return obj.ContainsKey("entry") ? read with { Entry = Id("entry"), Locale = LocaleOf() } : read with { Path = PathOf() };
        }

        private string? Fail(string name, string expected)
        {
            Problem ??= $"'{name}' {expected}";
            return null;
        }

        private string? Value(string name) =>
            obj[name] is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

        private string? Text(string name, int max)
        {
            _known.Add(name);
            return Value(name) is { } text && text.Length <= max && !(browser && text.Length == 0) ? text : Fail(name, $"is a text of at most {max} characters");
        }

        private string? LocaleOf() => Text("locale", MaxLocale) is { } locale && (!browser || locale.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) ? locale : Fail("locale", "is a locale");

        private string? Optional(string name, int max) => Absent(name) ? null : Text(name, max);

        private bool Absent(string name)
        {
            _known.Add(name);
            if (browser && !obj.ContainsKey(name))
            {
                Fail(name, "is there, null when there is none");
            }
            return obj[name] is null;
        }

        private Guid? Id(string name)
        {
            _known.Add(name);
            if (Guid.TryParseExact(Value(name), "D", out var id))
            {
                return id;
            }
            Fail(name, "is an entry's id");
            return null;
        }

        private Guid? OptionalId(string name) => Absent(name) ? null : Id(name);

        private bool Bool(string name)
        {
            _known.Add(name);
            if (obj[name] is JsonValue value && value.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
            {
                return obj[name]!.GetValueKind() == JsonValueKind.True;
            }
            Fail(name, "is true or false");
            return false;
        }

        private int Number(string name)
        {
            _known.Add(name);
            if (obj[name] is JsonValue value && value.GetValueKind() == JsonValueKind.Number && value.TryGetValue<int>(out var number) && number is >= 0 and <= MaxResults)
            {
                return number;
            }
            Fail(name, $"is a whole number from 0 to {MaxResults}");
            return 0;
        }

        private string? PathOf() => Text("path", MaxPath) is { } path && path.StartsWith('/') ? path : Fail("path", $"starts with '/' and has at most {MaxPath} characters");
    }
}
