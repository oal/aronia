using System.Globalization;
using System.Text;
using Aronia.Content;

namespace Aronia.Forms;

/// <summary>
/// The one entry point for checking a visitor's answer to a form input: it checks a required input's answer first,
/// refuses NUL and unpaired surrogates, then calls the input's own <see cref="IFormInput.Check"/>, and gives the
/// finished message in the visitor's language or null when the answer is acceptable.
/// </summary>
public sealed class FormInputChecker
{
    private readonly FormMessagesRegistry _messages;

    public FormInputChecker(FormMessagesRegistry messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        _messages = messages;
    }

    /// <summary>The checker with English and Norwegian messages only.</summary>
    public FormInputChecker() : this(new FormMessagesRegistry(new FormsOptions()))
    {
    }

    /// <summary>The messages by language, for building a context of its own.</summary>
    public FormMessagesRegistry Messages => _messages;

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
        if (input.Required && answer.IsEmpty)
        {
            return context.Messages.Required;
        }
        if (HasUnusableCharacters(answer.Values))
        {
            return context.Messages.InvalidCharacters;
        }
        return input.Check(answer, context);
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
}

/// <summary>The built-in limits of the form inputs.</summary>
public static class FormLimits
{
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
        CheckText(input.Required, input.MinLength, input.MaxLength, FormLimits.ShortTextMaxLength, answer, context);

    internal static string? CheckText(LongTextInput input, FormAnswer answer, FormCheckContext context) =>
        CheckText(input.Required, input.MinLength, input.MaxLength, FormLimits.LongTextMaxLength, answer, context);

    private static string? CheckText(bool required, int? min, int? max, int defaultMax, FormAnswer answer, FormCheckContext context)
    {
        if (answer.Values.Count > 1)
        {
            return context.Messages.OneValue;
        }
        var value = answer.Text;
        if (string.IsNullOrWhiteSpace(value))
        {
            return required ? context.Messages.Required : null;
        }
        var length = new StringInfo(value!).LengthInTextElements;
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
        if (MaxLengthProblem(input.MaxLength, FormLimits.EmailMaxLength, text, context) is { } tooLong)
        {
            return tooLong;
        }
        if (MinLengthProblem(input.MinLength, text, context) is { } tooShort)
        {
            return tooShort;
        }
        return FieldValues.FormatProblem(TextFormats.Email, text) is null ? null : context.Messages.Email;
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
        var text = raw.Trim();
        if (MaxLengthProblem(input.MaxLength, FormLimits.PhoneMaxLength, text, context) is { } tooLong)
        {
            return tooLong;
        }
        if (MinLengthProblem(input.MinLength, text, context) is { } tooShort)
        {
            return tooShort;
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
        if (raw.Any(char.IsControl) || !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number))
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
        if (answer.Values.Count > 1)
        {
            return context.Messages.OneValue;
        }
        if (!input.Required)
        {
            return null;
        }
        var text = answer.Text?.Trim().ToLowerInvariant() ?? "";
        return text.Length == 0 || text is "false" or "0" or "off" or "no" or "unchecked" ? context.Messages.Checkbox : null;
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

    private static string? MinLengthProblem(int? min, string text, FormCheckContext context) =>
        min is > 0 && new StringInfo(text).LengthInTextElements < min.Value
            ? FormMessages.Format(context.Messages.TooShort, min.Value)
            : null;

    private static string? MaxLengthProblem(int? max, int hardMax, string text, FormCheckContext context)
    {
        var limit = Math.Min(max is > 0 ? max.Value : hardMax, hardMax);
        return new StringInfo(text).LengthInTextElements > limit
            ? FormMessages.Format(context.Messages.TooLong, limit)
            : null;
    }

    private static bool IsPhoneNumber(string text)
    {
        var digits = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsAsciiDigit(c))
            {
                digits++;
            }
            else if (c == '+' && i == 0 && text.IndexOf('+', 1) < 0)
            {
                continue;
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
