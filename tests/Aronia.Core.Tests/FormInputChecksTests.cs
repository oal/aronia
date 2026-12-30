using System.Reflection;
using Aronia.Forms;

namespace Aronia.Core.Tests;

/// <summary>
/// The answer checks of the built-in form inputs (docs/spec/10-platform.md#forms): required text, the longest
/// lengths, emails and phone numbers as people write them, invariant numbers and dates, and choice keys.
/// </summary>
public sealed class FormInputChecksTests
{
    private static readonly FormMessagesRegistry Registry = new();

    private static FormCheckContext Context(string locale = "en", FormMessages? messages = null) =>
        new(locale, messages ?? Registry.For(locale));

    private static Components<FormOption> Options(params (string Key, string Label)[] options) =>
        [.. options.Select(o => new Component<FormOption>(new FormOption { Label = o.Label }, o.Key))];

    [Fact]
    public void Form_answer_holds_zero_one_or_several_values()
    {
        var none = new FormAnswer();
        Assert.True(none.IsEmpty);
        Assert.Null(none.Text);
        Assert.Empty(none.Values);

        var blanks = FormAnswer.FromValues(" ", "\t");
        Assert.True(blanks.IsEmpty);
        Assert.Null(blanks.Text);
        Assert.Equal(2, blanks.Values.Count);

        var blank = FormAnswer.FromText("   ");
        Assert.True(blank.IsEmpty);
        Assert.Equal("   ", blank.Text);
        Assert.Equal(["   "], blank.Values);

        var one = new FormAnswer("Ada");
        Assert.False(one.IsEmpty);
        Assert.Equal("Ada", one.Text);
        Assert.Equal(["Ada"], one.Values);

        var several = FormAnswer.FromValues("Ada", "Lovelace");
        Assert.False(several.IsEmpty);
        Assert.Null(several.Text);
        Assert.Equal(["Ada", "Lovelace"], several.Values);

        var fromList = new FormAnswer(["Ada", "Lovelace"]);
        Assert.Equal(["Ada", "Lovelace"], fromList.Values);
    }

    [Fact]
    public void A_required_input_refuses_an_empty_or_whitespace_answer()
    {
        var input = new ShortTextInput { Label = "Name", Required = true };
        var context = Context();
        Assert.NotNull(input.Check(FormAnswer.FromText(null), context));
        Assert.NotNull(input.Check(FormAnswer.FromText(""), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("   "), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("\t\r\n"), context));
        Assert.Null(input.Check(FormAnswer.FromText("Ada"), context));

        var optional = new ShortTextInput { Label = "Name" };
        Assert.Null(optional.Check(FormAnswer.FromText(null), context));
        Assert.Null(optional.Check(FormAnswer.FromText("   "), context));
    }

    [Fact]
    public void Short_and_long_text_use_the_editors_limits_or_the_built_in_defaults()
    {
        var context = Context();
        var shortText = new ShortTextInput { Label = "Name", MinLength = 3, MaxLength = 5 };
        Assert.NotNull(shortText.Check(FormAnswer.FromText("ab"), context));
        Assert.Null(shortText.Check(FormAnswer.FromText("abc"), context));
        Assert.Null(shortText.Check(FormAnswer.FromText("abcde"), context));
        Assert.NotNull(shortText.Check(FormAnswer.FromText("abcdef"), context));
        Assert.NotNull(shortText.Check(FormAnswer.FromValues("a", "b"), context));

        var defaultShort = new ShortTextInput { Label = "Name" };
        Assert.Null(defaultShort.Check(FormAnswer.FromText(new string('a', FormLimits.ShortTextMaxLength)), context));
        Assert.NotNull(defaultShort.Check(FormAnswer.FromText(new string('a', FormLimits.ShortTextMaxLength + 1)), context));

        var defaultLong = new LongTextInput { Label = "Message" };
        Assert.Null(defaultLong.Check(FormAnswer.FromText(new string('a', FormLimits.LongTextMaxLength)), context));
        Assert.NotNull(defaultLong.Check(FormAnswer.FromText(new string('a', FormLimits.LongTextMaxLength + 1)), context));

        // An explicit limit above the default is the editor's choice.
        var longer = new LongTextInput { Label = "Message", MaxLength = FormLimits.LongTextMaxLength + 100 };
        Assert.Null(longer.Check(FormAnswer.FromText(new string('a', FormLimits.LongTextMaxLength + 100)), context));
        Assert.NotNull(longer.Check(FormAnswer.FromText(new string('a', FormLimits.LongTextMaxLength + 101)), context));

        // Length counts text elements, not UTF-16 code units.
        var two = new ShortTextInput { Label = "Name", MaxLength = 2 };
        Assert.Null(two.Check(FormAnswer.FromText("😀😀"), context));
        Assert.NotNull(two.Check(FormAnswer.FromText("😀😀😀"), context));
    }

    [Fact]
    public void Email_input_accepts_addresses_as_people_write_them_and_refuses_line_breaks()
    {
        var input = new EmailInput { Label = "Email", Required = true };
        var context = Context();
        Assert.Null(input.Check(FormAnswer.FromText("kari@example.no"), context));
        Assert.Null(input.Check(FormAnswer.FromText(" Kari.Olsen+news@Example.co.uk "), context));
        Assert.Null(input.Check(FormAnswer.FromText("first.last@sub.example.com"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("kari@example"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("kari@@example.no"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("kari @example.no"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("@example.no"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("kari@example.no."), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("not an email"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("kari@example.no\nBcc: other@example.com"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("kari@example.no\r\n"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("   "), context));

        var optional = new EmailInput { Label = "Email" };
        Assert.Null(optional.Check(FormAnswer.FromText(" "), context));
    }

    [Fact]
    public void Email_input_uses_the_length_limits()
    {
        var input = new EmailInput { Label = "Email" };
        var context = Context();
        var longest = "a@" + new string('b', FormLimits.EmailMaxLength - 5) + ".no";
        Assert.Equal(FormLimits.EmailMaxLength, longest.Length);
        Assert.Null(input.Check(FormAnswer.FromText(longest + " "), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("a@" + new string('b', FormLimits.EmailMaxLength - 4) + ".no"), context));

        var limited = new EmailInput { Label = "Email", MaxLength = 10 };
        Assert.Null(limited.Check(FormAnswer.FromText("a@b.no"), context));
        Assert.NotNull(limited.Check(FormAnswer.FromText("a@b.example"), context));
    }

    [Fact]
    public void Phone_input_accepts_numbers_as_people_write_them()
    {
        var input = new PhoneInput { Label = "Phone", Required = true };
        var context = Context();
        Assert.Null(input.Check(FormAnswer.FromText("+47 123 45 678"), context));
        Assert.Null(input.Check(FormAnswer.FromText(" +47 12 34 56 78 "), context));
        Assert.Null(input.Check(FormAnswer.FromText("+1 (555) 123-4567"), context));
        Assert.Null(input.Check(FormAnswer.FromText("(555) 123-4567"), context));
        Assert.Null(input.Check(FormAnswer.FromText("0047.123.456.78"), context));
        Assert.Null(input.Check(FormAnswer.FromText("12345"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("1234"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("abc 12345"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("++47 12345678"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("+47 123 45 678\n"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("1234567890123456"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("   "), context));

        var optional = new PhoneInput { Label = "Phone" };
        Assert.Null(optional.Check(FormAnswer.FromText(" "), context));
    }

    [Fact]
    public void Number_input_reads_invariant_numbers_and_checks_its_limits()
    {
        var context = Context();
        var input = new NumberInput { Label = "Count", Required = true, Min = 1, Max = 10 };
        Assert.Null(input.Check(FormAnswer.FromText("1"), context));
        Assert.Null(input.Check(FormAnswer.FromText("10"), context));
        Assert.Null(input.Check(FormAnswer.FromText(" 7.5 "), context));
        Assert.Null(new NumberInput { Label = "Count" }.Check(FormAnswer.FromText("-3.25"), context));
        var rangeOnly = new NumberInput { Label = "Count", Min = 1, Max = 10 };
        Assert.Null(rangeOnly.Check(FormAnswer.FromText("1.5"), context));
        Assert.NotNull(rangeOnly.Check(FormAnswer.FromText("0.9"), context));
        Assert.NotNull(rangeOnly.Check(FormAnswer.FromText("10.1"), context));
        Assert.NotNull(rangeOnly.Check(FormAnswer.FromText("1,5"), context));
        Assert.NotNull(rangeOnly.Check(FormAnswer.FromText("1 234"), context));
        Assert.NotNull(rangeOnly.Check(FormAnswer.FromText("1.2.3"), context));
        Assert.NotNull(rangeOnly.Check(FormAnswer.FromText("NaN"), context));
        Assert.NotNull(rangeOnly.Check(FormAnswer.FromText("Infinity"), context));
        Assert.NotNull(rangeOnly.Check(FormAnswer.FromText("abc"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("   "), context));

        var onlyMin = new NumberInput { Label = "Count", Min = 5 };
        Assert.NotNull(onlyMin.Check(FormAnswer.FromText("4"), context));
        Assert.Null(onlyMin.Check(FormAnswer.FromText("5"), context));
        var onlyMax = new NumberInput { Label = "Count", Max = 5 };
        Assert.NotNull(onlyMax.Check(FormAnswer.FromText("6"), context));
        Assert.Null(onlyMax.Check(FormAnswer.FromText("5"), context));
    }

    [Fact]
    public void Date_input_reads_iso_dates_only_and_checks_its_limits()
    {
        var context = Context();
        var input = new DateInput { Label = "When", Required = true, Min = new DateOnly(2026, 1, 1), Max = new DateOnly(2026, 12, 31) };
        Assert.Null(input.Check(FormAnswer.FromText("2026-01-01"), context));
        Assert.Null(input.Check(FormAnswer.FromText("2026-12-31"), context));
        Assert.Null(input.Check(FormAnswer.FromText(" 2026-06-15 "), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("2025-12-31"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("2027-01-01"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("30.12.2026"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("12/30/2026"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("2026-13-01"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("2026-02-30"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("2026-12-30T00:00:00"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("   "), context));
    }

    [Fact]
    public void Choice_input_takes_only_an_option_key_from_its_options()
    {
        var context = Context();
        var input = new ChoiceInput
        {
            Label = "Pick one",
            Required = true,
            Options = Options(("opt-a", "A label"), ("opt-b", "B label")),
        };
        Assert.Null(input.Check(FormAnswer.FromText("opt-a"), context));
        Assert.Null(input.Check(FormAnswer.FromText("opt-b"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("opt-c"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("A label"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText(""), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("   "), context));
        // One choice that gets several values is a problem.
        Assert.NotNull(input.Check(FormAnswer.FromValues("opt-a", "opt-b"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("opt-a,opt-b"), context));

        var optional = new ChoiceInput { Label = "Pick one", Options = Options(("opt-a", "A label")) };
        Assert.Null(optional.Check(FormAnswer.FromText(" "), context));
        Assert.NotNull(optional.Check(FormAnswer.FromText("nope"), context));
    }

    [Fact]
    public void Multiple_choice_input_checks_every_value_and_the_number_of_choices()
    {
        var context = Context();
        var input = new MultipleChoiceInput
        {
            Label = "Pick some",
            Required = true,
            Options = Options(("a", "A"), ("b", "B"), ("c", "C")),
            MinChoices = 2,
            MaxChoices = 2,
        };
        Assert.Null(input.Check(FormAnswer.FromValues("a", "b"), context));
        Assert.Null(input.Check(FormAnswer.FromValues(" b ", "a"), context));
        // The old comma-separated string is one value and is not an option key.
        Assert.NotNull(input.Check(FormAnswer.FromText("a,b"), context));
        Assert.NotNull(input.Check(FormAnswer.FromValues("a"), context));
        Assert.NotNull(input.Check(FormAnswer.FromValues("a", "b", "c"), context));
        Assert.NotNull(input.Check(FormAnswer.FromValues("a", "z"), context));
        Assert.NotNull(input.Check(FormAnswer.FromValues("z"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText(""), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("   "), context));

        var optional = new MultipleChoiceInput { Label = "Pick some", Options = Options(("a", "A")) };
        Assert.Null(optional.Check(FormAnswer.FromText(" "), context));
    }

    [Fact]
    public void Checkbox_input_requires_a_tick_only_when_it_is_required()
    {
        var context = Context();
        var required = new CheckboxInput { Label = "I agree", Required = true };
        Assert.NotNull(required.Check(FormAnswer.FromText(null), context));
        Assert.NotNull(required.Check(FormAnswer.FromText(""), context));
        Assert.NotNull(required.Check(FormAnswer.FromText("   "), context));
        Assert.NotNull(required.Check(FormAnswer.FromText("false"), context));
        Assert.NotNull(required.Check(FormAnswer.FromText("0"), context));
        Assert.NotNull(required.Check(FormAnswer.FromText("off"), context));
        Assert.Null(required.Check(FormAnswer.FromText("true"), context));
        Assert.Null(required.Check(FormAnswer.FromText("on"), context));
        Assert.Null(required.Check(FormAnswer.FromText("1"), context));
        Assert.Null(required.Check(FormAnswer.FromText("I agree"), context));

        var optional = new CheckboxInput { Label = "I agree" };
        Assert.Null(optional.Check(FormAnswer.FromText(null), context));
        Assert.Null(optional.Check(FormAnswer.FromText("false"), context));
    }

    [Fact]
    public void Rich_text_input_asks_for_no_answer()
    {
        var input = new RichTextInput { Text = RichText.Empty };
        var context = Context();
        Assert.Null(input.Check(FormAnswer.FromText(null), context));
        Assert.Null(input.Check(FormAnswer.FromText("anything"), context));
        Assert.Null(input.Check(FormAnswer.FromValues("a", "b"), context));
    }

    [Fact]
    public void Form_messages_have_english_and_norwegian_for_every_property()
    {
        foreach (var property in typeof(FormMessages).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.PropertyType == typeof(string)))
        {
            var en = (string?)property.GetValue(FormMessages.English);
            var nb = (string?)property.GetValue(FormMessages.Norwegian);
            Assert.False(string.IsNullOrWhiteSpace(en), property.Name);
            Assert.False(string.IsNullOrWhiteSpace(nb), property.Name);
            Assert.NotEqual(en, nb);
        }
        var tooLong = new ShortTextInput { Label = "Name", MaxLength = 2 };
        Assert.Equal("Use at most 2 characters.", tooLong.Check(FormAnswer.FromText("abc"), Context("en")));
        Assert.Equal("Bruk høyst 2 tegn.", tooLong.Check(FormAnswer.FromText("abc"), Context("nb")));
        Assert.Equal("Max 2!", tooLong.Check(FormAnswer.FromText("abc"), Context("sv", new FormMessages { TooLong = "Max {0}!" })));
    }

    [Fact]
    public void Messages_registry_uses_core_norwegian_rule_and_added_languages()
    {
        var options = new FormsOptions();
        options.AddMessages("sv", new FormMessages { Required = "Fältet är obligatoriskt." });
        var registry = new FormMessagesRegistry(options);
        Assert.Equal("This field is required.", registry.For("en").Required);
        Assert.Equal("This field is required.", registry.For("en-GB").Required);
        Assert.Equal("Dette feltet er obligatorisk.", registry.For("nb").Required);
        Assert.Equal("Dette feltet er obligatorisk.", registry.For("nb-NO").Required);
        Assert.Equal("Dette feltet er obligatorisk.", registry.For("no").Required);
        Assert.Equal("Dette feltet er obligatorisk.", registry.For("nn").Required);
        Assert.Equal("Dette feltet er obligatorisk.", registry.For("nn-NO").Required);
        Assert.Equal("Fältet är obligatoriskt.", registry.For("sv").Required);
        Assert.Equal("Fältet är obligatoriskt.", registry.For("sv-SE").Required);
        Assert.Equal("This field is required.", registry.For("de").Required);
        Assert.Equal("This field is required.", registry.For(null).Required);
        Assert.True(registry.Has("sv"));
        Assert.True(registry.Has("sv-SE"));
        Assert.True(registry.Has("nb-NO"));
        Assert.True(registry.Has("no"));
        Assert.False(registry.Has("de"));
        Assert.Contains("sv", registry.Languages);
        Assert.Contains("en", registry.Languages);
        Assert.Contains("nb", registry.Languages);
    }

    [Fact]
    public void Form_input_checker_checks_required_first_and_then_calls_the_inputs_check()
    {
        var checker = new FormInputChecker();
        var input = new SiteInput();
        Assert.Equal("This field is required.", checker.Check(input, FormAnswer.FromText(" "), "en"));
        Assert.Equal("Dette feltet er obligatorisk.", checker.Check(input, FormAnswer.FromText(""), "nb"));
        Assert.Equal("SITE:CD:en", checker.Check(input, FormAnswer.FromText("CD"), "en"));
        Assert.Equal("SITE:CD:sv", checker.Check(input, FormAnswer.FromText("CD"), "sv"));
    }

    private sealed record SiteInput : IFormInput
    {
        public bool Required { get; init; } = true;

        public string? Check(FormAnswer answer, FormCheckContext context) =>
            answer.Text is { Length: > 0 } text ? $"SITE:{text}:{context.Locale}" : null;
    }
}
