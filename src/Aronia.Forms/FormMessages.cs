using System.Globalization;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Aronia.Hosting;
using Aronia.Operations.Users;
using Aronia.Schema;
using Aronia.Storage;
using Aronia.Webhooks;

namespace Aronia.Forms;

/// <summary>
/// The visitor's messages one form uses. English and Norwegian are built in as <see cref="English"/> and
/// <see cref="Norwegian"/>; a site adds another language through <see cref="FormsOptions.AddMessages"/>.
/// Properties with limits take <c>{0}</c> and <c>{1}</c> as placeholders, and only those literal placeholders are
/// replaced.
/// </summary>
public sealed record FormMessages
{
    public const string EnglishLocale = UiLanguages.English;

    public const string NorwegianLocale = UiLanguages.NorwegianBokmal;

    public string Required { get; init; } = "This field is required.";

    public string OneValue { get; init; } = "Only one answer is allowed.";

    public string TooManyValues { get; init; } = "You can send at most {0} values.";

    public string TooShort { get; init; } = "Use at least {0} characters.";

    public string TooLong { get; init; } = "Use at most {0} characters.";

    public string Email { get; init; } = "Enter a valid email address.";

    public string Phone { get; init; } = "Enter a valid phone number.";

    public string Number { get; init; } = "Enter a number, such as 3.5.";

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

    /// <summary>The visitor's message after a submission was sent, used when no page after sending is live.</summary>
    public string Sent { get; init; } = "Thank you. Your answers have been sent.";

    /// <summary>The message for a text with NUL or an unpaired surrogate.</summary>
    public string InvalidCharacters { get; init; } = "This text has characters that can't be used.";

    /// <summary>The subject of the email to a form's recipients; <c>{0}</c> is the form's title.</summary>
    public string EmailSubject { get; init; } = "New submission: {0}";

    /// <summary>The first line of the email to a form's recipients; <c>{0}</c> is the form's title.</summary>
    public string EmailIntro { get; init; } = "Someone has sent the form \"{0}\".";

    /// <summary>The line with the time it was sent; <c>{0}</c> is the date and time.</summary>
    public string EmailSent { get; init; } = "Sent: {0}";

    /// <summary>The line with the link to the inbox; <c>{0}</c> is the link.</summary>
    public string EmailLink { get; init; } = "Open it in the admin: {0}";

    /// <summary>The value written for a ticked checkbox in the email to a form's recipients.</summary>
    public string EmailCheckboxYes { get; init; } = "Yes";
    /// <summary>The heading of the summary of problems above a form.</summary>
    public string ErrorSummary { get; init; } = "There are problems with your answers.";

    /// <summary>The message when the form is too busy or couldn't be sent, with the answers kept.</summary>
    public string TryAgain { get; init; } = "Something went wrong. Your answers are still here. Please try again.";

    /// <summary>The note a preview shows beside a form: everything is checked, nothing is sent or stored.</summary>
    public string Preview { get; init; } = "Preview: nothing is sent or stored.";

    /// <summary>The short text after the label of a required input, beside the required attribute.</summary>
    public string RequiredIndicator { get; init; } = "Required";

    /// <summary>The message when the form can't be sent (a malformed post, an unavailable form or one too large).</summary>
    public string CannotSend { get; init; } = "The form could not be sent. Please check the page and try again.";

    /// <summary>The built-in English messages.</summary>
    public static FormMessages English { get; } = new();

    /// <summary>The built-in Norwegian Bokmal messages.</summary>
    public static FormMessages Norwegian { get; } = new()
    {
        Required = "Dette feltet er obligatorisk.",
        OneValue = "Bare ett svar er tillatt.",
        TooManyValues = "Du kan sende høyst {0} verdier.",
        TooShort = "Bruk minst {0} tegn.",
        TooLong = "Bruk høyst {0} tegn.",
        Email = "Skriv inn en gyldig e-postadresse.",
        Phone = "Skriv inn et gyldig telefonnummer.",
        Number = "Skriv inn et tall, for eksempel 3.5.",
        NumberRange = "Skriv inn et tall fra {0} til {1}.",
        NumberMin = "Skriv inn et tall som er minst {0}.",
        NumberMax = "Skriv inn et tall som er høyst {0}.",
        Date = "Skriv inn en dato som ÅÅÅÅ-MM-DD.",
        DateRange = "Skriv inn en dato fra {0} til {1}.",
        DateMin = "Skriv inn en dato fra og med {0}.",
        DateMax = "Skriv inn en dato til og med {0}.",
        Choice = "Velg ett av alternativene.",
        Choices = "Velg bare blant alternativene.",
        TooFewChoices = "Velg minst {0}.",
        TooManyChoices = "Velg høyst {0}.",
        Checkbox = "Du må krysse av dette feltet.",
        Sent = "Takk. Svarene dine er sendt.",
        InvalidCharacters = "Denne teksten har tegn som ikke kan brukes.",
        ErrorSummary = "Det er feil i svarene dine.",
        TryAgain = "Noe gikk galt. Svarene dine er fortsatt her. Prøv igjen.",
        Preview = "Forhåndsvisning: ingenting sendes eller lagres.",
        RequiredIndicator = "Må fylles ut",
        CannotSend = "Skjemaet kunne ikke sendes. Sjekk siden og prøv igjen.",
        EmailSubject = "Ny innsending: {0}",
        EmailIntro = "Noen har sendt inn skjemaet «{0}».",
        EmailSent = "Sendt: {0}",
        EmailLink = "Åpne den i administrasjonen: {0}",
        EmailCheckboxYes = "Ja",
    };

    /// <summary>Replaces only the literal <c>{0}</c> and <c>{1}</c> placeholders, leaving other braces and extra placeholders alone.</summary>
    internal static string Format(string template, params object?[] args)
    {
        if (args.Length == 0 || string.IsNullOrEmpty(template))
        {
            return template;
        }
        var result = new StringBuilder(template.Length + 8);
        for (var i = 0; i < template.Length; i++)
        {
            if (template[i] == '{' && i + 2 < template.Length && template[i + 2] == '}' && template[i + 1] is >= '0' and <= '9')
            {
                var index = template[i + 1] - '0';
                if (index < args.Length)
                {
                    result.Append(Convert.ToString(args[index], CultureInfo.InvariantCulture));
                    i += 2;
                    continue;
                }
            }
            result.Append(template[i]);
        }
        return result.ToString();
    }

    /// <summary>Every message property with its text and how many placeholders it accepts.</summary>
    internal IEnumerable<(string Name, string? Text, int Placeholders)> Fields()
    {
        yield return (nameof(Required), Required, 0);
        yield return (nameof(OneValue), OneValue, 0);
        yield return (nameof(TooManyValues), TooManyValues, 1);
        yield return (nameof(TooShort), TooShort, 1);
        yield return (nameof(TooLong), TooLong, 1);
        yield return (nameof(Email), Email, 0);
        yield return (nameof(Phone), Phone, 0);
        yield return (nameof(Number), Number, 0);
        yield return (nameof(NumberRange), NumberRange, 2);
        yield return (nameof(NumberMin), NumberMin, 1);
        yield return (nameof(NumberMax), NumberMax, 1);
        yield return (nameof(Date), Date, 0);
        yield return (nameof(DateRange), DateRange, 2);
        yield return (nameof(DateMin), DateMin, 1);
        yield return (nameof(DateMax), DateMax, 1);
        yield return (nameof(Choice), Choice, 0);
        yield return (nameof(Choices), Choices, 0);
        yield return (nameof(TooFewChoices), TooFewChoices, 1);
        yield return (nameof(TooManyChoices), TooManyChoices, 1);
        yield return (nameof(Checkbox), Checkbox, 0);
        yield return (nameof(Sent), Sent, 0);
        yield return (nameof(InvalidCharacters), InvalidCharacters, 0);
        yield return (nameof(ErrorSummary), ErrorSummary, 0);
        yield return (nameof(TryAgain), TryAgain, 0);
        yield return (nameof(Preview), Preview, 0);
        yield return (nameof(RequiredIndicator), RequiredIndicator, 0);
        yield return (nameof(CannotSend), CannotSend, 0);
        yield return (nameof(EmailSubject), EmailSubject, 1);
        yield return (nameof(EmailIntro), EmailIntro, 1);
        yield return (nameof(EmailSent), EmailSent, 1);
        yield return (nameof(EmailLink), EmailLink, 1);
        yield return (nameof(EmailCheckboxYes), EmailCheckboxYes, 0);
    }

    /// <summary>The first placeholder in a template that the message doesn't accept, or null.</summary>
    internal static string? PlaceholderProblem(string text, int placeholders)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '{')
            {
                continue;
            }
            var end = text.IndexOf('}', i + 1);
            if (end < 0)
            {
                return text[i..];
            }
            var token = text[i..(end + 1)];
            var allowed = token.Length == 3 && token[0] == '{' && token[2] == '}'
                && token[1] is >= '0' and <= '9' && token[1] - '0' < placeholders;
            if (!allowed)
            {
                return token;
            }
            i = end;
        }
        return null;
    }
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

    /// <summary>The most days a form may keep its submissions (default 365, at most 3650): a form asking for more gets this.</summary>
    public int MaxRetentionDays { get; set; } = 365;

    /// <summary>
    /// Send only a link to the inbox, with no answers and no reply-to, so answers never leave the CMS by email
    /// (default false). Needs <c>Aronia:Admin:Origin</c>; the host doesn't start without it.
    /// </summary>
    public bool EmailLinkOnly { get; set; }

    /// <summary>
    /// How long one attempt of the email job may spend sending before it stops and retries or records a
    /// timeout (default 5 minutes, well under the job's own 15 minute timeout).
    /// </summary>
    public TimeSpan EmailAttemptLimit { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How long suspected spam is kept, unless the form's own time is shorter.</summary>
    public const int SpamRetentionDays = FormSubmissionRetention.SpamDays;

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
    /// English. A language added here wins over the built-in English and Norwegian. A message that is null or blank,
    /// or a placeholder the message doesn't have, is refused.
    /// </summary>
    public FormsOptions AddMessages(string locale, FormMessages messages)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(locale);
        ArgumentNullException.ThrowIfNull(messages);
        var language = locale.Trim();
        foreach (var (name, text, placeholders) in messages.Fields())
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                throw new ArgumentException($"The form messages for '{language}' have no text for the message {name}.", nameof(messages));
            }
            if (FormMessages.PlaceholderProblem(text, placeholders) is { } token)
            {
                throw new ArgumentException(
                    $"The form messages for '{language}' use the placeholder '{token}' in the message {name} (\"{text}\"), which it doesn't have.",
                    nameof(messages));
            }
        }
        _messages[language] = messages;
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
        else if (options.MaxRetentionDays > 3650)
        {
            failures.Add($"{FormsOptions.Section}:MaxRetentionDays is {options.MaxRetentionDays}; use at most 3650.");
        }
        if (options.DefaultRetentionDays > options.MaxRetentionDays)
        {
            failures.Add($"{FormsOptions.Section}:DefaultRetentionDays ({options.DefaultRetentionDays}) is above MaxRetentionDays ({options.MaxRetentionDays}).");
        }
        if (options.EmailAttemptLimit <= TimeSpan.Zero)
        {
            failures.Add($"{FormsOptions.Section}:EmailAttemptLimit is {options.EmailAttemptLimit}; use a positive time.");
        }
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

/// <summary>
/// Refuses the link-only setting without an admin origin, since the link to the inbox needs one.
/// </summary>
internal sealed class FormsEmailOptionsValidator(IConfiguration configuration) : IValidateOptions<FormsOptions>
{
    public ValidateOptionsResult Validate(string? name, FormsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.EmailLinkOnly && string.IsNullOrWhiteSpace(configuration["Aronia:Admin:Origin"]))
        {
            return ValidateOptionsResult.Fail(
                $"{FormsOptions.Section}:EmailLinkOnly is on, but Aronia:Admin:Origin isn't set. Set Aronia:Admin:Origin to the origin people open the admin at, such as https://cms.example.com.");
        }
        return ValidateOptionsResult.Success;
    }
}

/// <summary>
/// Finds the messages for a visitor's locale. English and Norwegian are built in; Norwegian follows the core's UI
/// language rule (<c>nb</c>, <c>no</c> and <c>nn</c>). A locale is looked up by removing one subtag at a time
/// (<c>zh-Hant-TW</c>, <c>zh-Hant</c>, <c>zh</c>), and any unknown language falls back to English.
/// </summary>
internal sealed class FormMessagesRegistry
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
        for (var candidate = tag; candidate.Length > 0;)
        {
            if (_messages.TryGetValue(candidate, out var found))
            {
                return found;
            }
            var cut = candidate.LastIndexOfAny(['-', '_']);
            if (cut <= 0)
            {
                break;
            }
            candidate = candidate[..cut];
        }
        // The core's UI language rule maps no and nn to nb; English is handled above and an unknown tag is no match.
        var core = UiLanguages.Negotiate(null, tag);
        return core != FormMessages.EnglishLocale && _messages.TryGetValue(core, out var byCore) ? byCore : null;
    }

    /// <summary>The locale of the visitor, with the messages in it.</summary>
    public FormCheckContext Context(string? locale) => new(locale, For(locale));
}

/// <summary>
/// Checks the forms model at startup and warns for each locale of the host's sites that has no messages.
/// </summary>
internal sealed partial class FormMessagesStartup(FormMessagesRegistry messages, SchemaRegistry schema, ILogger<FormMessagesStartup> logger) : IAroniaStartupTask
{
    public Task RunAsync(CancellationToken cancellationToken)
    {
        Start();
        return Task.CompletedTask;
    }

    public Task RunSiteOnlyAsync(CancellationToken cancellationToken)
    {
        Start();
        return Task.CompletedTask;
    }

    private void Start()
    {
        CheckInputSchema(schema.CodeSchema);
        Warn();
    }

    /// <summary>
    /// A site's own input is an item of a matched list, so its Required and Name are per language unless they are
    /// marked [Invariant]. Refuse to start when the schema has one without it.
    /// </summary>
    internal static void CheckInputSchema(ContentSchema schema)
    {
        var inputs = schema.FindType("form")?.FindField("inputs");
        if (inputs is null)
        {
            return;
        }
        foreach (var key in inputs.Components)
        {
            var type = schema.FindType(key);
            if (type is null)
            {
                continue;
            }
            foreach (var fieldKey in new[] { "required", "name" })
            {
                if (type.FindField(fieldKey) is not { MatchedInvariant: false })
                {
                    continue;
                }
                var property = fieldKey == "required" ? "Required" : "Name";
                throw new AroniaStartupException(
                    $"Aronia.Forms: the input type '{type.Manifest.Name}' (key '{type.Key}') has the property '{property}' ({fieldKey}) without [Invariant]. Add [Invariant] to {type.Manifest.Name}.{property} so it is the same in every language.");
            }
        }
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
