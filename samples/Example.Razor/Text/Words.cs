using System.Globalization;
using Example.Model;
using Aronia.Razor;

namespace Example.Razor.Text;

/// <summary>
/// The words the site itself writes, in each of its locales (the content's words come from the CMS). Every word is required,
/// so a locale that misses one doesn't build. A page renders in its locale's culture, so dates are written its way; a site
/// that prefers <c>.resx</c> files has <c>IStringLocalizer</c> instead (docs/spec/07-frontend.md#words-the-site-writes).
/// </summary>
public sealed record Words
{
    public required string LanguageName { get; init; }
    public required string SkipToContent { get; init; }
    public required string MainMenu { get; init; }
    public required string Language { get; init; }
    public required string Breadcrumbs { get; init; }
    public required string By { get; init; }
    public required string FromTheJournal { get; init; }
    public required string AllArticles { get; init; }
    public required string NoArticles { get; init; }
    public required string AboutAuthor { get; init; }
    public required string Tags { get; init; }
    public required string Source { get; init; }
    public required string Story { get; init; }
    public required string Guide { get; init; }
    public required string Opinion { get; init; }
    public required string FooterAbout { get; init; }
    public required string HelpName { get; init; }
    public required string HelpAbout { get; init; }
    public required string FooterDemo { get; init; }
    public required string FooterNav { get; init; }
    public required string NotFoundTitle { get; init; }
    public required string NotFoundText { get; init; }
    public required string GoHome { get; init; }
    public required string UsefulLinks { get; init; }
    public required string InThisSection { get; init; }
    public required string OpeningHours { get; init; }
    public required string Closed { get; init; }
    public required string Until { get; init; }
    public required string ErrorTitle { get; init; }
    public required string ErrorText { get; init; }

    /// <summary>How dates are written, in the page's culture.</summary>
    public required string DateFormat { get; init; }

    public string Kind(ArticleKind kind) => kind switch
    {
        ArticleKind.Guide => Guide,
        ArticleKind.Opinion => Opinion,
        _ => Story,
    };

    public string Date(DateOnly date) => date.ToString(DateFormat, CultureInfo.CurrentCulture);

    /// <summary>A weekday's name as a label ("Monday", "Mandag"), in the page's culture.</summary>
    public static string Weekday(DayOfWeek day)
    {
        var name = CultureInfo.CurrentCulture.DateTimeFormat.GetDayName(day);
        return char.ToUpper(name[0], CultureInfo.CurrentCulture) + name[1..];
    }

    /// <summary>A day's opening hours ("09:00 to 17:00"), or that it is closed.</summary>
    public string Hours(OpeningDay day) => day is { Opens: { } opens, Closes: { } closes }
        ? string.Create(CultureInfo.InvariantCulture, $"{opens:HH:mm} {Until} {closes:HH:mm}")
        : Closed;

    /// <summary>The words of a locale; the default locale's for one the site has none for.</summary>
    public static Words Of(string locale) => locale == "nb" ? s_norwegian : s_english;

    private static readonly Words s_english = new()
    {
        LanguageName = "English",
        SkipToContent = "Skip to content",
        MainMenu = "Main menu",
        Language = "Language",
        Breadcrumbs = "Breadcrumbs",
        By = "by",
        FromTheJournal = "From the journal",
        AllArticles = "All articles",
        NoArticles = "Nothing has been published here yet.",
        AboutAuthor = "About",
        Tags = "Tags",
        Source = "Source",
        Story = "Story",
        Guide = "Guide",
        Opinion = "Opinion",
        FooterAbout = "Clothing and equipment for hiking, trail running and camping, designed by the fjord.",
        HelpName = "Help",
        HelpAbout = "Guides to washing, mending and using Halvard gear, from the people who make it.",
        FooterDemo = "Halvard Outdoor is a made-up company. This site shows what Aronia, an open-source CMS, can do.",
        FooterNav = "Footer",
        NotFoundTitle = "Page not found",
        NotFoundText = "Nothing is published at this address. The trail may have moved.",
        GoHome = "The front page",
        UsefulLinks = "Try one of these instead",
        InThisSection = "In this section",
        OpeningHours = "Opening hours",
        Closed = "Closed",
        Until = "to",
        ErrorTitle = "Something went wrong",
        ErrorText = "The page couldn't be loaded. Please try again in a moment.",
        DateFormat = "d MMMM yyyy",
    };

    private static readonly Words s_norwegian = new()
    {
        LanguageName = "Norsk",
        SkipToContent = "Gå til innholdet",
        MainMenu = "Hovedmeny",
        Language = "Språk",
        Breadcrumbs = "Brødsmuler",
        By = "av",
        FromTheJournal = "Fra journalen",
        AllArticles = "Alle artikler",
        NoArticles = "Ingenting er publisert her ennå.",
        AboutAuthor = "Om",
        Tags = "Emneord",
        Source = "Kilde",
        Story = "Fortelling",
        Guide = "Veiledning",
        Opinion = "Mening",
        FooterAbout = "Klær og utstyr for fotturer, terrengløp og telting, tegnet ved fjorden.",
        HelpName = "Hjelp",
        HelpAbout = "Veiledninger til vask, reparasjon og bruk av utstyret fra Halvard, fra dem som lager det.",
        FooterDemo = "Halvard Outdoor er et oppdiktet firma. Nettstedet viser hva Aronia, et CMS med åpen kildekode, kan gjøre.",
        FooterNav = "Bunntekst",
        NotFoundTitle = "Fant ikke siden",
        NotFoundText = "Ingenting er publisert på denne adressen. Kanskje stien er flyttet.",
        GoHome = "Forsiden",
        UsefulLinks = "Prøv en av disse i stedet",
        InThisSection = "I denne delen",
        OpeningHours = "Åpningstider",
        Closed = "Stengt",
        Until = "til",
        ErrorTitle = "Noe gikk galt",
        ErrorText = "Siden kunne ikke lastes. Prøv igjen om litt.",
        DateFormat = "d. MMMM yyyy",
    };
}

public static class WordsOfRequest
{
    /// <summary>The site's words in the request's locale.</summary>
    public static Words Words(this SiteRequest request) => Text.Words.Of(request.Locale);

    /// <summary>Whether the request is for the help centre (the docs site) rather than the shop's own site.</summary>
    public static bool IsHelp(this SiteRequest request) => request.Site.Scope.Site.Id == "docs";

    /// <summary>Whether the request's site has the journal (articles are allowed in the main site only).</summary>
    public static bool HasJournal(this SiteRequest request) => request.Site.Scope.Site.Id == "main";

    /// <summary>The front page's path in a locale: the default locale's has no prefix.</summary>
    public static string HomeOf(this SiteRequest request, string locale) => locale == request.Site.Scope.Site.DefaultLocale ? "/" : "/" + locale;
}
