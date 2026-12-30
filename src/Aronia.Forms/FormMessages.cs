using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Aronia.Operations.Users;
using Aronia.Schema;
using Aronia.Webhooks;

namespace Aronia.Forms;

/// <summary>
/// The visitor's messages one form uses. English and Norwegian are built in as <see cref="English"/> and
/// <see cref="Norwegian"/>; a site adds another language through <see cref="FormsOptions.AddMessages"/>.
/// Properties with limits take <c>{0}</c> and <c>{1}</c> as format placeholders.
/// </summary>
public sealed record FormMessages
{
    public const string EnglishLocale = UiLanguages.English;

    public const string NorwegianLocale = UiLanguages.NorwegianBokmal;

    public string Required { get; init; } = "This field is required.";

    public string OneValue { get; init; } = "Only one answer is allowed.";

    public string TooShort { get; init; } = "Use at least {0} characters.";

    public string TooLong { get; init; } = "Use at most {0} characters.";

    public string Email { get; init; } = "Enter a valid email address.";

    public string Phone { get; init; } = "Enter a valid phone number.";

    public string Number { get; init; } = "Enter a number.";

    public string NumberRange { get; init; } = "Enter a number from {0} to {1}.";

    public string NumberMin { get; init; } = "Enter a number of at least {0}.";

    public string NumberMax { get; init; } = "Enter a number of at most {0}.";

    public string Date { get; init; } = "Enter a date as YYYY-MM-DD.";

    public string DateRange { get; init; } = "Enter a date from {0} to {1}.";

    public string DateMin { get; init; } = "Enter a date on or after {0}.";

    public string DateMax { get; init; } = "Enter a date on or before {0}.";

    public string Choice { get; init; } = "Choose one of the options.";

    public string Choices { get; init; } = "Choose only from the options.";

    public string TooFewChoices { get; init; } = "Choose at least {0}.";

    public string TooManyChoices { get; init; } = "Choose at most {0}.";

    public string Checkbox { get; init; } = "You must tick this box.";

    /// <summary>The built-in English messages.</summary>
    public static FormMessages English { get; } = new();

    /// <summary>The built-in Norwegian Bokmal messages.</summary>
    public static FormMessages Norwegian { get; } = new()
    {
        Required = "Dette feltet er obligatorisk.",
        OneValue = "Bare ett svar er tillatt.",
        TooShort = "Bruk minst {0} tegn.",
        TooLong = "Bruk høyst {0} tegn.",
        Email = "Skriv inn en gyldig e-postadresse.",
        Phone = "Skriv inn et gyldig telefonnummer.",
        Number = "Skriv inn et tall.",
        NumberRange = "Skriv inn et tall fra {0} til {1}.",
        NumberMin = "Skriv inn et tall som er minst {0}.",
        NumberMax = "Skriv inn et tall som høyst {0}.",
        Date = "Skriv inn en dato som ÅÅÅÅ-MM-DD.",
        DateRange = "Skriv inn en dato fra {0} til {1}.",
        DateMin = "Skriv inn en dato fra og med {0}.",
        DateMax = "Skriv inn en dato til og med {0}.",
        Choice = "Velg ett av alternativene.",
        Choices = "Velg bare blant alternativene.",
        TooFewChoices = "Velg minst {0}.",
        TooManyChoices = "Velg høyst {0}.",
        Checkbox = "Du må krysse av dette feltet.",
    };

    internal static string Format(string template, params object?[] args) =>
        args.Length == 0 ? template : string.Format(CultureInfo.InvariantCulture, template, args);
}

/// <summary>
/// The options of <c>cms.AddForms</c> (<c>Aronia:Forms</c> or the configure delegate): the languages a site adds
/// messages for, with English and Norwegian built in, and how long submissions are kept.
/// </summary>
public sealed class FormsOptions
{
    /// <summary>The configuration section: <c>Aronia:Forms</c>.</summary>
    public const string Section = "Aronia:Forms";

    /// <summary>The days a submission is kept when the form does not choose its own (default 30).</summary>
    public int DefaultRetentionDays { get; set; } = 30;

    /// <summary>The most days a form may keep its submissions (default 365): a form asking for more gets this.</summary>
    public int MaxRetentionDays { get; set; } = 365;

    /// <summary>How long suspected spam is kept, unless the form's own time is shorter.</summary>
    public const int SpamRetentionDays = 7;

    /// <summary>
    /// How many days a submission of a form is kept: the form's own days, at most <see cref="MaxRetentionDays"/>, or
    /// <see cref="DefaultRetentionDays"/> when it names none. Suspected spam is kept for
    /// <see cref="SpamRetentionDays"/> at most.
    /// </summary>
    public int RetentionDaysFor(int? formDays, bool spam = false)
    {
        var max = Math.Max(1, MaxRetentionDays);
        var chosen = formDays is { } days ? Math.Clamp(days, 1, max) : Math.Clamp(DefaultRetentionDays, 1, max);
        return spam ? Math.Min(SpamRetentionDays, chosen) : chosen;
    }

    private readonly Dictionary<string, FormMessages> _messages = new(StringComparer.OrdinalIgnoreCase)
    {
        [FormMessages.EnglishLocale] = FormMessages.English,
        [FormMessages.NorwegianLocale] = FormMessages.Norwegian,
    };

    /// <summary>The messages by language: English and Norwegian, and those a site added.</summary>
    public IReadOnlyDictionary<string, FormMessages> Messages => _messages;

    /// <summary>
    /// Adds the messages for a language, such as <c>sv</c> or <c>pt-BR</c>. An unknown language falls back to
    /// English. A language added here wins over the built-in English and Norwegian.
    /// </summary>
    public FormsOptions AddMessages(string locale, FormMessages messages)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(locale);
        ArgumentNullException.ThrowIfNull(messages);
        _messages[locale.Trim()] = messages;
        return this;
    }
}

/// <summary>Checks the retention settings of <see cref="FormsOptions"/>.</summary>
internal sealed class FormsOptionsValidator : IValidateOptions<FormsOptions>
{
    public ValidateOptionsResult Validate(string? name, FormsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        if (options.DefaultRetentionDays < 1)
        {
            failures.Add($"{FormsOptions.Section}:DefaultRetentionDays is {options.DefaultRetentionDays}; use 1 or more.");
        }
        if (options.MaxRetentionDays < 1)
        {
            failures.Add($"{FormsOptions.Section}:MaxRetentionDays is {options.MaxRetentionDays}; use 1 or more.");
        }
        if (options.DefaultRetentionDays > options.MaxRetentionDays)
        {
            failures.Add($"{FormsOptions.Section}:DefaultRetentionDays ({options.DefaultRetentionDays}) is above MaxRetentionDays ({options.MaxRetentionDays}).");
        }
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

/// <summary>
/// Finds the messages for a visitor's locale. English and Norwegian are built in; Norwegian follows the core's UI
/// language rule (<c>nb</c>, <c>no</c> and <c>nn</c>). A language a site added matches exactly or by its primary
/// subtag, and any unknown language falls back to English.
/// </summary>
public sealed class FormMessagesRegistry
{
    private readonly Dictionary<string, FormMessages> _messages;

    public FormMessagesRegistry() : this(new FormsOptions())
    {
    }

    public FormMessagesRegistry(FormsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _messages = new Dictionary<string, FormMessages>(options.Messages, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The languages that have messages.</summary>
    public IReadOnlyCollection<string> Languages => [.. _messages.Keys.Order(StringComparer.Ordinal)];

    /// <summary>Whether a locale resolves to messages of its own, rather than the English fallback.</summary>
    public bool Has(string? locale) => Find(locale) is not null;

    /// <summary>The messages for a locale, or English when it is unknown.</summary>
    public FormMessages For(string? locale) => Find(locale) ?? FormMessages.English;

    /// <summary>The messages for a locale, or null when only the English fallback would answer.</summary>
    public FormMessages? Find(string? locale)
    {
        if (string.IsNullOrWhiteSpace(locale))
        {
            return null;
        }
        var tag = locale.Trim();
        if (_messages.TryGetValue(tag, out var exact))
        {
            return exact;
        }
        var primary = tag.Split('-', '_')[0];
        if (_messages.TryGetValue(primary, out var byPrimary))
        {
            return byPrimary;
        }
        // The core's UI language rule maps no and nn to nb; English is handled above and an unknown tag is no match.
        var core = UiLanguages.Negotiate(null, tag);
        return core != FormMessages.EnglishLocale && _messages.TryGetValue(core, out var byCore) ? byCore : null;
    }

    /// <summary>The locale of the visitor, with the messages in it.</summary>
    public FormCheckContext Context(string? locale) => new(locale, For(locale));
}

/// <summary>
/// Warns at startup for each locale of the host's sites that has no messages, so a site knows its visitors get
/// English instead.
/// </summary>
internal sealed partial class FormMessagesStartup(FormMessagesRegistry messages, SchemaRegistry schema, ILogger<FormMessagesStartup> logger) : IAroniaStartupTask
{
    public Task RunAsync(CancellationToken cancellationToken)
    {
        Warn();
        return Task.CompletedTask;
    }

    public Task RunSiteOnlyAsync(CancellationToken cancellationToken)
    {
        Warn();
        return Task.CompletedTask;
    }

    private void Warn()
    {
        var locales = schema.ServedSites.SelectMany(site => site.Locales).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        foreach (var locale in locales)
        {
            if (!messages.Has(locale))
            {
                LogMissing(logger, locale);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The forms package has no messages for the site locale '{Locale}': visitors in that language see English. Add them with AddMessages on AddForms.")]
    private static partial void LogMissing(ILogger logger, string locale);
}
