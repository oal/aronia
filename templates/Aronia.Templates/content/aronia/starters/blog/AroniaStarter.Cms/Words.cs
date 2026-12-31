namespace AroniaStarter.Cms;

/// <summary>
/// The words the site writes itself, by locale.
/// To add a language, copy <see cref="English"/>, translate it, and add it to <see cref="All"/> with its locale code.
/// A locale without a block uses English.
/// </summary>
public sealed record Words
{
    public required string Blog { get; init; }
    public required string Posts { get; init; }
    public required string Main { get; init; }
    public required string Search { get; init; }
    /// <summary>The last part of the search page's address. Lower case: a to z, digits and hyphens, as in a slug.</summary>
    public required string SearchPath { get; init; }
    public required string SearchLink { get; init; }
    public required string Feed { get; init; }
    public required Func<string, string> MadeWith { get; init; }
    public required string ReadNext { get; init; }
    public required Func<int, string> Minutes { get; init; }
    public required Func<string, string> PhotoCredit { get; init; }
    public required string Tagged { get; init; }
    public required string Tags { get; init; }
    public required Func<string, string> PostsTagged { get; init; }
    public required Func<int, string> TagCount { get; init; }
    public required string NothingHere { get; init; }
    public required string Pages { get; init; }
    public required string Previous { get; init; }
    public required string Next { get; init; }
    public required Func<string, int, string> PageTitle { get; init; }
    public required string SearchPosts { get; init; }
    public required Func<int, string> SearchBestMatches { get; init; }
    public required Func<int, string> SearchFound { get; init; }
    public required string PageNotFound { get; init; }
    public required string NotFoundLead { get; init; }
    public required string NewestPosts { get; init; }
    public required string NotFoundOr { get; init; }
    public required string ErrorTitle { get; init; }
    public required string ErrorText { get; init; }

    public static readonly Words English = new()
    {
        Blog = "Blog",
        Posts = "Posts",
        Main = "Main",
        Search = "Search",
        SearchPath = "search",
        SearchLink = "search",
        Feed = "Feed",
        MadeWith = name => $"{name} is made with Aronia.",
        ReadNext = "Read next",
        Minutes = count => $"{count} min read",
        PhotoCredit = credit => $"Photo: {credit}",
        Tagged = "Tagged",
        Tags = "Tags",
        PostsTagged = label => $"Posts tagged {label}.",
        TagCount = count => count == 1 ? "1 post" : $"{count} posts",
        NothingHere = "Nothing here yet.",
        Pages = "Pages",
        Previous = "Previous",
        Next = "Next",
        PageTitle = (title, page) => $"{title}, page {page}",
        SearchPosts = "Search posts",
        SearchBestMatches = count => $"The {count} best matches.",
        SearchFound = count => count switch { 0 => "Nothing matches that. Try another word, or a tag.", 1 => "1 post found.", _ => $"{count} posts found." },
        PageNotFound = "Page not found",
        NotFoundLead = "Nothing is published at this address. Try the ",
        NewestPosts = "newest posts",
        NotFoundOr = " or a ",
        ErrorTitle = "Something went wrong",
        ErrorText = "The page couldn't be loaded. Please try again later.",
    };

    private static readonly Dictionary<string, Words> All = new(StringComparer.OrdinalIgnoreCase)
    {
        ["en"] = English,
    };

    /// <summary>The distinct search addresses' last parts, for a router that maps them up front.</summary>
    public static IEnumerable<string> SearchPaths => All.Values.Select(words => words.SearchPath).Distinct(StringComparer.Ordinal);

    public static Words Of(string locale)
    {
        if (All.TryGetValue(locale, out var words))
        {
            return words;
        }
        var language = locale.Split('-')[0];
        return All.TryGetValue(language, out words) ? words : English;
    }
}
