using Snowball;

namespace Aronia.Sqlite;

/// <summary>
/// The Snowball project's stemmers, which Postgres has too: "riding" and "rides" are both "ride", "biler" and "bilene" both
/// "bil". A text-search configuration is named after its language, as on Postgres; one without a stemmer here (<c>simple</c>)
/// takes words as written.
/// </summary>
internal static class WordForms
{
    private static readonly Dictionary<string, Func<Stemmer>> Stemmers = new(StringComparer.Ordinal)
    {
        ["arabic"] = () => new ArabicStemmer(), ["armenian"] = () => new ArmenianStemmer(), ["basque"] = () => new BasqueStemmer(), ["catalan"] = () => new CatalanStemmer(),
        ["danish"] = () => new DanishStemmer(), ["dutch"] = () => new DutchStemmer(), ["english"] = () => new EnglishStemmer(), ["finnish"] = () => new FinnishStemmer(),
        ["french"] = () => new FrenchStemmer(), ["german"] = () => new GermanStemmer(), ["greek"] = () => new GreekStemmer(), ["hindi"] = () => new HindiStemmer(),
        ["hungarian"] = () => new HungarianStemmer(), ["indonesian"] = () => new IndonesianStemmer(), ["irish"] = () => new IrishStemmer(), ["italian"] = () => new ItalianStemmer(),
        ["lithuanian"] = () => new LithuanianStemmer(), ["nepali"] = () => new NepaliStemmer(), ["norwegian"] = () => new NorwegianStemmer(), ["portuguese"] = () => new PortugueseStemmer(),
        ["romanian"] = () => new RomanianStemmer(), ["russian"] = () => new RussianStemmer(), ["serbian"] = () => new SerbianStemmer(), ["spanish"] = () => new SpanishStemmer(),
        ["swedish"] = () => new SwedishStemmer(), ["tamil"] = () => new TamilStemmer(), ["turkish"] = () => new TurkishStemmer(), ["yiddish"] = () => new YiddishStemmer(),
    };

    /// <summary>The longest word that is stemmed: nothing longer is a word, and some stemmers take long over it.</summary>
    private const int MaxLength = 100;

    // A stemmer keeps the word it works on, so each thread has its own; making one costs about a microsecond.
    [ThreadStatic]
    private static (string Config, Stemmer Stemmer)? _last;

    /// <summary>Which stemmers these are: what is indexed was made with them.</summary>
    public static string Version { get; } = typeof(Stemmer).Assembly.GetName().Version!.ToString();

    /// <summary>Whether the configuration looks words up as something else than they are written.</summary>
    public static bool Has(string config) => Stemmers.ContainsKey(config);

    /// <summary>The stem of a lower-case word; the word itself when the configuration has no stemmer or nothing would be left of it.</summary>
    public static string Stem(string config, string word)
    {
        if (word.Length > MaxLength)
        {
            return word;
        }
        if (_last is not { } last || last.Config != config)
        {
            if (!Stemmers.TryGetValue(config, out var make))
            {
                return word;
            }
            _last = last = (config, make());
        }
        return last.Stemmer.Stem(word) is { Length: > 0 } stem ? stem : word;
    }
}
