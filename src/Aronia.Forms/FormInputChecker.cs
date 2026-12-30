using System.Globalization;
using System.Text;
using Aronia.Content;
using Aronia.Email;

namespace Aronia.Forms;

/// <summary>
/// The one entry point for checking a visitor's answer to a form input: it checks a required input's answer first,
/// enforces the hard size limits, refuses NUL and unpaired surrogates, then calls the input's own
/// <see cref="IFormInput.Check"/>, and gives the finished message in the visitor's language or null when the answer is
/// acceptable.
/// </summary>
public sealed class FormInputChecker
{
    private readonly FormMessagesRegistry _messages;

    internal FormInputChecker(FormMessagesRegistry messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        _messages = messages;
    }

    /// <summary>The checker with English and Norwegian messages only.</summary>
    internal FormInputChecker() : this(new FormMessagesRegistry(new FormsOptions()))
    {
    }

    /// <summary>The messages by language, for building a context of its own.</summary>
    internal FormMessagesRegistry Messages => _messages;

    /// <summary>The visitor's locale and the messages in it.</summary>
    public FormCheckContext Context(string? locale) => _messages.Context(locale);

    /// <summary>Checks an answer in a locale's messages. Null when the answer is acceptable.</summary>
    public string? Check(IFormInput input, FormAnswer answer, string? locale) => Check(input, answer, Context(locale));

    /// <summary>Checks an answer in the messages of a context. Null when the answer is acceptable.</summary>
    public string? Check(IFormInput input, FormAnswer answer, FormCheckContext context)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(answer);
        ArgumentNullException.ThrowIfNull(context);
        if (input is not CheckboxInput && input.Required && answer.IsEmpty)
        {
            return context.Messages.Required;
        }
        if (HardLimitProblem(answer, context) is { } hardLimit)
        {
            return hardLimit;
        }
        if (HasUnusableCharacters(answer.Values))
        {
            return context.Messages.InvalidCharacters;
        }
        return input.Check(answer, context);
    }

    /// <summary>The hard limits every answer meets: 200 values, each at most 20 000 UTF-16 code units.</summary>
    private static string? HardLimitProblem(FormAnswer answer, FormCheckContext context)
    {
        if (answer.Values.Count > FormLimits.MaxValues)
        {
            return FormMessages.Format(context.Messages.TooManyValues, FormLimits.MaxValues);
        }
        if (answer.Values.Any(value => value is not null && value.Length > FormLimits.MaxValueLength))
        {
            return FormMessages.Format(context.Messages.TooLong, FormLimits.MaxValueLength);
        }
        return null;
    }

    /// <summary>Whether any value holds NUL (U+0000) or an unpaired UTF-16 surrogate.</summary>
    internal static bool HasUnusableCharacters(IReadOnlyList<string> values)
    {
        foreach (var value in values)
        {
            if (string.IsNullOrEmpty(value))
            {
                continue;
            }
            for (var i = 0; i < value.Length; i++)
            {
                var c = value[i];
                if (c == '\0')
                {
                    return true;
                }
                if (char.IsHighSurrogate(c))
                {
                    if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                    {
                        return true;
                    }
                    i++;
                }
                else if (char.IsLowSurrogate(c))
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>Whether a character is a Unicode direction mark, embedding, override or isolate.</summary>
    internal static bool IsDirectionMark(char c) =>
        c is '\u061C' or >= '\u200E' and <= '\u200F' or >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069';
}

/// <summary>The built-in limits of the form inputs.</summary>
public static class FormLimits
{
    /// <summary>The most UTF-16 code units one answer value may hold.</summary>
    public const int MaxValueLength = 20_000;

    /// <summary>The most values one answer may hold.</summary>
    public const int MaxValues = 200;

    /// <summary>The longest number answer, in characters.</summary>
    public const int NumberMaxLength = 64;

    /// <summary>The longest answer a short text input takes when the editor sets no limit.</summary>
    public const int ShortTextMaxLength = 500;

    /// <summary>The longest answer a long text input takes when the editor sets no limit.</summary>
    public const int LongTextMaxLength = 10_000;

    /// <summary>The longest email address a submission takes.</summary>
    public const int EmailMaxLength = 254;

    /// <summary>The longest phone number text a submission takes.</summary>
    public const int PhoneMaxLength = 32;

    /// <summary>The fewest digits a phone number needs.</summary>
    public const int PhoneMinDigits = 5;

    /// <summary>The most digits a phone number may have (E.164's limit).</summary>
    public const int PhoneMaxDigits = 15;
}

/// <summary>The checks the built-in inputs carry themselves, called from their <see cref="IFormInput.Check"/>.</summary>
internal static class FormInputRules
{
    internal static string? CheckText(ShortTextInput input, FormAnswer answer, FormCheckContext context) =>
        CheckText(input.Required, input.MinLength, input.MaxLength, FormLimits.ShortTextMaxLength, singleLine: true, answer, context);

    internal static string? CheckText(LongTextInput input, FormAnswer answer, FormCheckContext context) =>
        CheckText(input.Required, input.MinLength, input.MaxLength, FormLimits.LongTextMaxLength, singleLine: false, answer, context);

    private static string? CheckText(bool required, int? min, int? max, int defaultMax, bool singleLine, FormAnswer answer, FormCheckContext context)
    {
        if (answer.Values.Count > 1)
        {
            return context.Messages.OneValue;
        }
        var value = answer.Text;
        if (value is not null && (singleLine ? value.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029') : value.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n'))))
        {
            return context.Messages.InvalidCharacters;
        }
        if (string.IsNullOrWhiteSpace(value))
        {
            return required ? context.Messages.Required : null;
        }
        var length = new StringInfo(value).LengthInTextElements;
        var limit = max is > 0 ? max.Value : defaultMax;
        if (length > limit)
        {
            return FormMessages.Format(context.Messages.TooLong, limit);
        }
        if (min is > 0 && length < min.Value)
        {
            return FormMessages.Format(context.Messages.TooShort, min.Value);
        }
        return null;
    }

    internal static string? CheckEmail(EmailInput input, FormAnswer answer, FormCheckContext context)
    {
        if (answer.Values.Count > 1)
        {
            return context.Messages.OneValue;
        }
        var raw = answer.Text;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return input.Required ? context.Messages.Required : null;
        }
        if (raw.Any(char.IsControl))
        {
            return context.Messages.Email;
        }
        var text = raw.Trim();
        if (text.Length > FormLimits.EmailMaxLength)
        {
            return FormMessages.Format(context.Messages.TooLong, FormLimits.EmailMaxLength);
        }
        if (text.Any(c => c is ',' or ';' or '<' or '>' or '"' || FormInputChecker.IsDirectionMark(c)))
        {
            return context.Messages.Email;
        }
        // The answer becomes a reply-to address as well as an address the site shows, so both rules apply.
        if (FieldValues.FormatProblem(TextFormats.Email, text) is not null || !EmailMessage.IsValidReplyTo(text))
        {
            return context.Messages.Email;
        }
        return null;
    }

    internal static string? CheckPhone(PhoneInput input, FormAnswer answer, FormCheckContext context)
    {
        if (answer.Values.Count > 1)
        {
            return context.Messages.OneValue;
        }
        var raw = answer.Text;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return input.Required ? context.Messages.Required : null;
        }
        if (raw.Any(char.IsControl))
        {
            return context.Messages.Phone;
        }
        // Direction marks are ignored: they are not part of what a person wrote.
        var text = string.Concat(raw.Where(c => !FormInputChecker.IsDirectionMark(c))).Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            return input.Required ? context.Messages.Required : null;
        }
        if (text.Length > FormLimits.PhoneMaxLength)
        {
            return FormMessages.Format(context.Messages.TooLong, FormLimits.PhoneMaxLength);
        }
        return IsPhoneNumber(text) ? null : context.Messages.Phone;
    }

    internal static string? CheckNumber(NumberInput input, FormAnswer answer, FormCheckContext context)
    {
        if (answer.Values.Count > 1)
        {
            return context.Messages.OneValue;
        }
        var raw = answer.Text;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return input.Required ? context.Messages.Required : null;
        }
        var text = raw.Trim();
        if (raw.Any(char.IsControl) || text.Length > FormLimits.NumberMaxLength)
        {
            return text.Length > FormLimits.NumberMaxLength
                ? FormMessages.Format(context.Messages.TooLong, FormLimits.NumberMaxLength)
                : context.Messages.Number;
        }
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number))
        {
            return context.Messages.Number;
        }
        if (input.Min is { } min && input.Max is { } max && (number < min || number > max))
        {
            return FormMessages.Format(context.Messages.NumberRange, Invariant(min), Invariant(max));
        }
        if (input.Min is { } onlyMin && number < onlyMin)
        {
            return FormMessages.Format(context.Messages.NumberMin, Invariant(onlyMin));
        }
        if (input.Max is { } onlyMax && number > onlyMax)
        {
            return FormMessages.Format(context.Messages.NumberMax, Invariant(onlyMax));
        }
        return null;
    }

    internal static string? CheckDate(DateInput input, FormAnswer answer, FormCheckContext context)
    {
        if (answer.Values.Count > 1)
        {
            return context.Messages.OneValue;
        }
        var raw = answer.Text;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return input.Required ? context.Messages.Required : null;
        }
        var text = raw.Trim();
        if (raw.Any(char.IsControl) || !DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            return context.Messages.Date;
        }
        if (input.Min is { } min && input.Max is { } max && (date < min || date > max))
        {
            return FormMessages.Format(context.Messages.DateRange, InvariantDate(min), InvariantDate(max));
        }
        if (input.Min is { } onlyMin && date < onlyMin)
        {
            return FormMessages.Format(context.Messages.DateMin, InvariantDate(onlyMin));
        }
        if (input.Max is { } onlyMax && date > onlyMax)
        {
            return FormMessages.Format(context.Messages.DateMax, InvariantDate(onlyMax));
        }
        return null;
    }

    internal static string? CheckChoice(ChoiceInput input, FormAnswer answer, FormCheckContext context)
    {
        if (answer.Values.Count > 1)
        {
            return context.Messages.OneValue;
        }
        var value = answer.Text;
        if (string.IsNullOrWhiteSpace(value))
        {
            return input.Required ? context.Messages.Required : null;
        }
        var chosen = value.Trim();
        return OptionKeys(input.Options).Contains(chosen) ? null : context.Messages.Choice;
    }

    internal static string? CheckMultipleChoice(MultipleChoiceInput input, FormAnswer answer, FormCheckContext context)
    {
        var keys = answer.Values.Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value.Trim()).Distinct(StringComparer.Ordinal).ToArray();
        if (keys.Length == 0)
        {
            return input.Required ? context.Messages.Required : null;
        }
        var allowed = OptionKeys(input.Options);
        if (keys.Any(key => !allowed.Contains(key)))
        {
            return context.Messages.Choices;
        }
        if (input.MinChoices is { } min && keys.Length < min)
        {
            return FormMessages.Format(context.Messages.TooFewChoices, min.ToString(CultureInfo.InvariantCulture));
        }
        if (input.MaxChoices is { } max && keys.Length > max)
        {
            return FormMessages.Format(context.Messages.TooManyChoices, max.ToString(CultureInfo.InvariantCulture));
        }
        return null;
    }

    internal static string? CheckCheckbox(CheckboxInput input, FormAnswer answer, FormCheckContext context)
    {
        if (answer.IsChecked is not { } ticked)
        {
            return context.Messages.Checkbox;
        }
        return input.Required && !ticked ? context.Messages.Checkbox : null;
    }

    private static HashSet<string> OptionKeys(Components<FormOption> options)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var option in options)
        {
            if (!string.IsNullOrEmpty(option.Key))
            {
                keys.Add(option.Key);
            }
        }
        return keys;
    }

    private static bool IsPhoneNumber(string text)
    {
        var digits = 0;
        var sawPlus = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsAsciiDigit(c))
            {
                digits++;
            }
            else if (c == '+')
            {
                if (sawPlus || digits > 0)
                {
                    return false;
                }
                sawPlus = true;
            }
            else if (char.IsWhiteSpace(c) || c is '/' or '.' or '(' or ')' or '-' || c is >= '\u2010' and <= '\u2013')
            {
                continue;
            }
            else
            {
                return false;
            }
        }
        return digits is >= FormLimits.PhoneMinDigits and <= FormLimits.PhoneMaxDigits;
    }

    private static string Invariant(double value) => value.ToString(CultureInfo.InvariantCulture);

    private static string InvariantDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
