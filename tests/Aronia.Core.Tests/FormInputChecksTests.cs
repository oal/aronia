using Aronia.Forms;

namespace Aronia.Core.Tests;

/// <summary>
/// The checks of the built-in form inputs (docs/spec/10-platform.md#forms): required text, the longest lengths,
/// emails and phone numbers as people write them, invariant numbers and dates, and choice keys.
/// </summary>
public sealed class FormInputChecksTests
{
    private static Components<FormOption> Options(params (string Key, string Label)[] options) =>
        [.. options.Select(o => new Component<FormOption>(new FormOption { Label = o.Label }, o.Key))];

    [Fact]
    public void A_required_input_refuses_an_empty_or_whitespace_answer()
    {
        var input = new ShortTextInput { Label = "Name", Required = true };
        Assert.NotNull(input.Check(null));
        Assert.NotNull(input.Check(""));
        Assert.NotNull(input.Check("   "));
        Assert.NotNull(input.Check("\t\r\n"));
        Assert.Null(input.Check("Ada"));

        var optional = new ShortTextInput { Label = "Name" };
        Assert.Null(optional.Check(null));
        Assert.Null(optional.Check("   "));
    }

    [Fact]
    public void Short_and_long_text_use_the_editors_limits_or_the_built_in_defaults()
    {
        var shortText = new ShortTextInput { Label = "Name", MinLength = 3, MaxLength = 5 };
        Assert.NotNull(shortText.Check("ab"));
        Assert.Null(shortText.Check("abc"));
        Assert.Null(shortText.Check("abcde"));
        Assert.NotNull(shortText.Check("abcdef"));

        var defaultShort = new ShortTextInput { Label = "Name" };
        Assert.Null(defaultShort.Check(new string('a', FormLimits.ShortTextMaxLength)));
        Assert.NotNull(defaultShort.Check(new string('a', FormLimits.ShortTextMaxLength + 1)));

        var defaultLong = new LongTextInput { Label = "Message" };
        Assert.Null(defaultLong.Check(new string('a', FormLimits.LongTextMaxLength)));
        Assert.NotNull(defaultLong.Check(new string('a', FormLimits.LongTextMaxLength + 1)));

        // An explicit limit above the default is the editor's choice.
        var longer = new LongTextInput { Label = "Message", MaxLength = FormLimits.LongTextMaxLength + 100 };
        Assert.Null(longer.Check(new string('a', FormLimits.LongTextMaxLength + 100)));
        Assert.NotNull(longer.Check(new string('a', FormLimits.LongTextMaxLength + 101)));

        // Length counts text elements, not UTF-16 code units.
        var two = new ShortTextInput { Label = "Name", MaxLength = 2 };
        Assert.Null(two.Check("😀😀"));
        Assert.NotNull(two.Check("😀😀😀"));
    }

    [Fact]
    public void Email_input_accepts_addresses_as_people_write_them_and_refuses_line_breaks()
    {
        var input = new EmailInput { Label = "Email", Required = true };
        Assert.Null(input.Check("kari@example.no"));
        Assert.Null(input.Check(" Kari.Olsen+news@Example.co.uk "));
        Assert.Null(input.Check("first.last@sub.example.com"));
        Assert.NotNull(input.Check("kari@example"));
        Assert.NotNull(input.Check("kari@@example.no"));
        Assert.NotNull(input.Check("kari @example.no"));
        Assert.NotNull(input.Check("@example.no"));
        Assert.NotNull(input.Check("kari@example.no."));
        Assert.NotNull(input.Check("not an email"));
        Assert.NotNull(input.Check("kari@example.no\nBcc: other@example.com"));
        Assert.NotNull(input.Check("kari@example.no\r\n"));
        Assert.NotNull(input.Check("   "));

        var optional = new EmailInput { Label = "Email" };
        Assert.Null(optional.Check(" "));
    }

    [Fact]
    public void Email_input_uses_the_length_limits()
    {
        var input = new EmailInput { Label = "Email" };
        var longest = "a@" + new string('b', FormLimits.EmailMaxLength - 5) + ".no";
        Assert.Equal(FormLimits.EmailMaxLength, longest.Length);
        Assert.Null(input.Check(longest + " "));
        Assert.NotNull(input.Check("a@" + new string('b', FormLimits.EmailMaxLength - 4) + ".no"));

        var limited = new EmailInput { Label = "Email", MaxLength = 10 };
        Assert.Null(limited.Check("a@b.no"));
        Assert.NotNull(limited.Check("a@b.example"));
    }

    [Fact]
    public void Phone_input_accepts_numbers_as_people_write_them()
    {
        var input = new PhoneInput { Label = "Phone", Required = true };
        Assert.Null(input.Check("+47 123 45 678"));
        Assert.Null(input.Check(" +47 12 34 56 78 "));
        Assert.Null(input.Check("+1 (555) 123-4567"));
        Assert.Null(input.Check("(555) 123-4567"));
        Assert.Null(input.Check("0047.123.456.78"));
        Assert.Null(input.Check("12345"));
        Assert.NotNull(input.Check("1234"));
        Assert.NotNull(input.Check("abc 12345"));
        Assert.NotNull(input.Check("++47 12345678"));
        Assert.NotNull(input.Check("+47 123 45 678\n"));
        Assert.NotNull(input.Check("1234567890123456"));
        Assert.NotNull(input.Check("   "));

        var optional = new PhoneInput { Label = "Phone" };
        Assert.Null(optional.Check(" "));
    }

    [Fact]
    public void Number_input_reads_invariant_numbers_and_checks_its_limits()
    {
        var input = new NumberInput { Label = "Count", Required = true, Min = 1, Max = 10 };
        Assert.Null(input.Check("1"));
        Assert.Null(input.Check("10"));
        Assert.Null(input.Check(" 7.5 "));
        Assert.Null(new NumberInput { Label = "Count" }.Check("-3.25"));
        var rangeOnly = new NumberInput { Label = "Count", Min = 1, Max = 10 };
        Assert.NotNull(rangeOnly.Check("0.9"));
        Assert.NotNull(rangeOnly.Check("10.1"));
        Assert.NotNull(rangeOnly.Check("1,5"));
        Assert.NotNull(rangeOnly.Check("1 234"));
        Assert.NotNull(rangeOnly.Check("1.2.3"));
        Assert.NotNull(rangeOnly.Check("NaN"));
        Assert.NotNull(rangeOnly.Check("Infinity"));
        Assert.NotNull(rangeOnly.Check("abc"));
        Assert.NotNull(input.Check("   "));
    }

    [Fact]
    public void Date_input_reads_iso_dates_only_and_checks_its_limits()
    {
        var input = new DateInput { Label = "When", Required = true, Min = new DateOnly(2026, 1, 1), Max = new DateOnly(2026, 12, 31) };
        Assert.Null(input.Check("2026-01-01"));
        Assert.Null(input.Check("2026-12-31"));
        Assert.Null(input.Check(" 2026-06-15 "));
        Assert.NotNull(input.Check("2025-12-31"));
        Assert.NotNull(input.Check("2027-01-01"));
        Assert.NotNull(input.Check("30.12.2026"));
        Assert.NotNull(input.Check("12/30/2026"));
        Assert.NotNull(input.Check("2026-13-01"));
        Assert.NotNull(input.Check("2026-02-30"));
        Assert.NotNull(input.Check("2026-12-30T00:00:00"));
        Assert.NotNull(input.Check("   "));
    }

    [Fact]
    public void Choice_input_takes_only_an_option_key_from_its_options()
    {
        var input = new ChoiceInput
        {
            Label = "Pick one",
            Required = true,
            Options = Options(("opt-a", "A label"), ("opt-b", "B label")),
        };
        Assert.Null(input.Check("opt-a"));
        Assert.Null(input.Check("opt-b"));
        Assert.NotNull(input.Check("opt-c"));
        Assert.NotNull(input.Check("A label"));
        Assert.NotNull(input.Check(""));
        Assert.NotNull(input.Check("   "));

        var optional = new ChoiceInput { Label = "Pick one", Options = Options(("opt-a", "A label")) };
        Assert.Null(optional.Check(" "));
        Assert.NotNull(optional.Check("nope"));
    }

    [Fact]
    public void Multiple_choice_input_checks_every_key_and_the_number_of_choices()
    {
        var input = new MultipleChoiceInput
        {
            Label = "Pick some",
            Required = true,
            Options = Options(("a", "A"), ("b", "B"), ("c", "C")),
            MinChoices = 2,
            MaxChoices = 2,
        };
        Assert.Null(input.Check("a,b"));
        Assert.Null(input.Check(" b, a "));
        Assert.Null(input.CheckChoices(["a", "c"]));
        Assert.NotNull(input.Check("a"));
        Assert.NotNull(input.Check("a,b,c"));
        Assert.NotNull(input.Check("a,z"));
        Assert.NotNull(input.Check("z"));
        Assert.NotNull(input.CheckChoices(["a", "z"]));
        Assert.NotNull(input.Check(""));
        Assert.NotNull(input.Check("   "));

        var optional = new MultipleChoiceInput { Label = "Pick some", Options = Options(("a", "A")) };
        Assert.Null(optional.Check(" "));
    }

    [Fact]
    public void Checkbox_input_requires_a_tick_only_when_it_is_required()
    {
        var required = new CheckboxInput { Label = "I agree", Required = true };
        Assert.NotNull(required.Check(null));
        Assert.NotNull(required.Check(""));
        Assert.NotNull(required.Check("   "));
        Assert.NotNull(required.Check("false"));
        Assert.NotNull(required.Check("0"));
        Assert.NotNull(required.Check("off"));
        Assert.Null(required.Check("true"));
        Assert.Null(required.Check("on"));
        Assert.Null(required.Check("1"));
        Assert.Null(required.Check("I agree"));

        var optional = new CheckboxInput { Label = "I agree" };
        Assert.Null(optional.Check(null));
        Assert.Null(optional.Check("false"));
    }

    [Fact]
    public void Rich_text_input_asks_for_no_answer()
    {
        var input = new RichTextInput { Text = RichText.Empty };
        Assert.Null(input.Check(null));
        Assert.Null(input.Check("anything"));
        Assert.Null(input.CheckChoices(["a"]));
    }

    [Fact]
    public void Messages_are_chosen_for_the_visitors_language()
    {
        var message = new LocalizedText("Fill in this field.", "Fyll ut dette feltet.");
        Assert.Equal("Fyll ut dette feltet.", FormMessages.InLanguage(message, "nb"));
        Assert.Equal("Fyll ut dette feltet.", FormMessages.InLanguage(message, "nb-NO"));
        Assert.Equal("Fyll ut dette feltet.", FormMessages.InLanguage(message, "no"));
        Assert.Equal("Fyll ut dette feltet.", FormMessages.InLanguage(message, "nn"));
        Assert.Equal("Fill in this field.", FormMessages.InLanguage(message, "en"));
        Assert.Equal("Fill in this field.", FormMessages.InLanguage(message, "de"));
        Assert.Equal("Fill in this field.", FormMessages.InLanguage(message, null));
        Assert.Null(FormMessages.InLanguage(null, "nb"));
    }

    [Fact]
    public void A_sites_own_check_runs_after_the_inputs_own_check()
    {
        var input = new SiteInput();
        var checker = new FormInputChecker([new SiteInputCheck()]);
        Assert.Equal("This field is required.", checker.Check(input, " ")?.En);
        Assert.Equal("The code must start with AB.", checker.Check(input, "CD")?.En);
        Assert.Null(checker.Check(input, "AB-1"));
    }

    private sealed record SiteInput : IFormInput
    {
        public string Label { get; init; } = "Code";
        public bool Required { get; init; } = true;
    }

    private sealed class SiteInputCheck : IFormInputCheck
    {
        public LocalizedText? Check(IFormInput input, string? answer) =>
            input is SiteInput && answer is { Length: > 0 } && !answer.StartsWith("AB", StringComparison.Ordinal)
                ? new LocalizedText("The code must start with AB.", "Koden må starte med AB.")
                : null;
    }
}
