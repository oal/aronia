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
    public void Form_answer_holds_zero_one_or_several_values_and_compares_by_value()
    {
        var none = new FormAnswer([]);
        Assert.True(none.IsEmpty);
        Assert.Null(none.Text);
        Assert.Empty(none.Values);

        var blanks = new FormAnswer([" ", "\t"]);
        Assert.True(blanks.IsEmpty);
        Assert.Null(blanks.Text);
        Assert.Equal(2, blanks.Values.Count);

        var blank = FormAnswer.FromText("   ");
        Assert.True(blank.IsEmpty);
        Assert.Equal("   ", blank.Text);
        Assert.Equal(["   "], blank.Values);

        var one = FormAnswer.FromText("Ada");
        Assert.False(one.IsEmpty);
        Assert.Equal("Ada", one.Text);
        Assert.Equal(["Ada"], one.Values);
        Assert.True(one.Equals(new FormAnswer(["Ada"])));
        Assert.False(one.Equals(new FormAnswer(["Lovelace"])));
        Assert.False(one.Equals("Ada"));

        var several = new FormAnswer(["Ada", "Lovelace"]);
        Assert.False(several.IsEmpty);
        Assert.Null(several.Text);
        Assert.Equal(["Ada", "Lovelace"], several.Values);
        Assert.Equal(new FormAnswer(["Ada", "Lovelace"]), new FormAnswer(["Ada", "Lovelace"]));
        Assert.Equal(new FormAnswer(["Ada", "Lovelace"]).GetHashCode(), new FormAnswer(["Ada", "Lovelace"]).GetHashCode());
        Assert.NotEqual(new FormAnswer(["Ada", "Lovelace"]), new FormAnswer(["Lovelace", "Ada"]));
    }

    [Fact]
    public void Form_answer_tells_whether_a_checkbox_is_ticked()
    {
        Assert.False(new FormAnswer([]).IsChecked);
        Assert.False(FormAnswer.FromText("").IsChecked);
        Assert.False(FormAnswer.FromText("   ").IsChecked);
        Assert.True(FormAnswer.FromText("true").IsChecked);
        Assert.True(FormAnswer.FromText("on").IsChecked);
        Assert.Null(FormAnswer.FromText("yes").IsChecked);
        Assert.Null(FormAnswer.FromText("1").IsChecked);
        Assert.Null(FormAnswer.FromText("false").IsChecked);
        Assert.Null(FormAnswer.FromText("TRUE").IsChecked);
        Assert.Null(new FormAnswer(["true", "on"]).IsChecked);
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
        Assert.NotNull(shortText.Check(new FormAnswer(["a", "b"]), context));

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
    public void Short_text_refuses_control_characters_and_long_text_allows_tab_and_line_breaks()
    {
        var context = Context();
        var shortText = new ShortTextInput { Label = "Name" };
        foreach (var value in new[] { "a\tb", "a\nb", "a\rb", "a\u0007b", "a\u000Bb", "\t", "\n" })
        {
            Assert.Equal(FormMessages.English.InvalidCharacters, shortText.Check(FormAnswer.FromText(value), context));
        }
        Assert.Null(shortText.Check(FormAnswer.FromText("a b"), context));

        var longText = new LongTextInput { Label = "Message" };
        Assert.Null(longText.Check(FormAnswer.FromText("a\tb\r\nc"), context));
        Assert.Null(longText.Check(FormAnswer.FromText("\t\r\n"), context));
        Assert.Equal(FormMessages.English.InvalidCharacters, longText.Check(FormAnswer.FromText("a\u0007b"), context));
        Assert.Equal(FormMessages.English.InvalidCharacters, longText.Check(FormAnswer.FromText("a\u000Bb"), context));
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

        // The answer can become a reply-to address: no separators, angle brackets, quotes or direction marks.
        foreach (var value in new[]
        {
            "a,b@example.no", "a;b@example.no", "a<b@example.no", "a>b@example.no", "\"a\"@example.no",
            "a@example.no\u200E", "\u200Fa@example.no", "a@exam\u202Eple.no", "\u2066a@example.no\u2069", "\u061Ca@example.no",
        })
        {
            Assert.NotNull(input.Check(FormAnswer.FromText(value), context));
        }

        var optional = new EmailInput { Label = "Email" };
        Assert.Null(optional.Check(FormAnswer.FromText(" "), context));
    }

    [Fact]
    public void Email_input_counts_utf16_units_up_to_254()
    {
        var input = new EmailInput { Label = "Email" };
        var context = Context();
        var longest = "a@" + new string('b', FormLimits.EmailMaxLength - 5) + ".no";
        Assert.Equal(FormLimits.EmailMaxLength, longest.Length);
        Assert.Null(input.Check(FormAnswer.FromText(longest + " "), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("a@" + new string('b', FormLimits.EmailMaxLength - 4) + ".no"), context));

        // A surrogate pair counts as two UTF-16 units, though it is one text element.
        var withPair = "a@" + new string('b', FormLimits.EmailMaxLength - 7) + "𐐨.no";
        Assert.Equal(FormLimits.EmailMaxLength, withPair.Length);
        Assert.Null(input.Check(FormAnswer.FromText(withPair), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("a@" + new string('b', FormLimits.EmailMaxLength - 6) + "𐐨.no"), context));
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
        Assert.Null(input.Check(FormAnswer.FromText("(+47) 22 33 44 55"), context));
        Assert.Null(input.Check(FormAnswer.FromText("0047.123.456.78"), context));
        Assert.Null(input.Check(FormAnswer.FromText("+47\u00A0123\u00A045\u00A0678"), context));
        Assert.Null(input.Check(FormAnswer.FromText("+47\u202F123\u202F45\u202F678"), context));
        Assert.Null(input.Check(FormAnswer.FromText("123/456/789"), context));
        Assert.Null(input.Check(FormAnswer.FromText("123\u2010456\u2010456\u20104567"), context));
        Assert.Null(input.Check(FormAnswer.FromText("123\u2011456\u2011456\u20114567"), context));
        Assert.Null(input.Check(FormAnswer.FromText("123\u2012456\u2012456\u20124567"), context));
        Assert.Null(input.Check(FormAnswer.FromText("123\u2013456\u2013456\u20134567"), context));
        // Direction marks are ignored when checking.
        Assert.Null(input.Check(FormAnswer.FromText("\u200E+47 22 33 44 55\u200F"), context));
        Assert.Null(input.Check(FormAnswer.FromText("\u2066(+47) 22 33 44 55\u2069"), context));
        Assert.Null(input.Check(FormAnswer.FromText("12345"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("1234"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("abc 12345"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("++47 12345678"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("+47+12345678"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("+47 123 45 678\n"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("+47\t123\t45\t678"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("1234567890123456"), context));
        Assert.NotNull(input.Check(FormAnswer.FromText("   "), context));

        var optional = new PhoneInput { Label = "Phone" };
        Assert.Null(optional.Check(FormAnswer.FromText(" "), context));
    }

    [Fact]
    public void Phone_input_counts_utf16_units_up_to_32()
    {
        var input = new PhoneInput { Label = "Phone" };
        var context = Context();
        var longest = "1" + new string('.', FormLimits.PhoneMaxLength - 8) + "2345678";
        Assert.Equal(FormLimits.PhoneMaxLength, longest.Length);
        Assert.Null(input.Check(FormAnswer.FromText(longest), context));
        Assert.Equal(FormMessages.English.TooLong.Replace("{0}", FormLimits.PhoneMaxLength.ToString()),
            input.Check(FormAnswer.FromText(longest + "."), context));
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

        // A number is at most 64 characters.
        Assert.Null(new NumberInput { Label = "Count" }.Check(FormAnswer.FromText(new string('1', FormLimits.NumberMaxLength)), context));
        Assert.NotNull(new NumberInput { Label = "Count" }.Check(FormAnswer.FromText(new string('1', FormLimits.NumberMaxLength + 1)), context));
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
        Assert.Equal(FormMessages.English.OneValue, input.Check(new FormAnswer(["opt-a", "opt-b"]), context));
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
        Assert.Null(input.Check(new FormAnswer(["a", "b"]), context));
        Assert.Null(input.Check(new FormAnswer([" b ", "a"]), context));
        // The old comma-separated string is one value and is not an option key.
        Assert.NotNull(input.Check(FormAnswer.FromText("a,b"), context));
        Assert.NotNull(input.Check(new FormAnswer(["a"]), context));
        Assert.NotNull(input.Check(new FormAnswer(["a", "b", "c"]), context));
        Assert.NotNull(input.Check(new FormAnswer(["a", "z"]), context));
        Assert.NotNull(input.Check(new FormAnswer(["z"]), context));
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
        Assert.Equal(FormMessages.English.Checkbox, required.Check(new FormAnswer([]), context));
        Assert.Equal(FormMessages.English.Checkbox, required.Check(FormAnswer.FromText(""), context));
        Assert.Equal(FormMessages.English.Checkbox, required.Check(FormAnswer.FromText("   "), context));
        Assert.Equal(FormMessages.English.Checkbox, required.Check(FormAnswer.FromText("false"), context));
        Assert.Equal(FormMessages.English.Checkbox, required.Check(FormAnswer.FromText("0"), context));
        Assert.Equal(FormMessages.English.Checkbox, required.Check(FormAnswer.FromText("off"), context));
        Assert.Equal(FormMessages.English.Checkbox, required.Check(FormAnswer.FromText("yes"), context));
        Assert.Null(required.Check(FormAnswer.FromText("true"), context));
        Assert.Null(required.Check(FormAnswer.FromText("on"), context));

        var optional = new CheckboxInput { Label = "I agree" };
        Assert.Null(optional.Check(FormAnswer.FromText(null), context));
        Assert.Equal(FormMessages.English.Checkbox, optional.Check(FormAnswer.FromText("false"), context));
        Assert.Equal(FormMessages.English.Checkbox, optional.Check(FormAnswer.FromText("yes"), context));
    }

    [Fact]
    public void Rich_text_input_asks_for_no_answer()
    {
        var input = new RichTextInput { Text = RichText.Empty };
        var context = Context();
        Assert.Null(input.Check(FormAnswer.FromText(null), context));
        Assert.Null(input.Check(FormAnswer.FromText("anything"), context));
        Assert.Null(input.Check(new FormAnswer(["a", "b"]), context));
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
        Assert.Equal("Enter a number, such as 3.5.", FormMessages.English.Number);
        Assert.Equal("Skriv inn et tall, for eksempel 3.5.", FormMessages.Norwegian.Number);
        Assert.Equal("Skriv inn et tall som er høyst {0}.", FormMessages.Norwegian.NumberMax);
        Assert.Equal("Thank you. Your answers have been sent.", FormMessages.English.Sent);
        Assert.Equal("Takk. Svarene dine er sendt.", FormMessages.Norwegian.Sent);

        var tooLong = new ShortTextInput { Label = "Name", MaxLength = 2 };
        Assert.Equal("Use at most 2 characters.", tooLong.Check(FormAnswer.FromText("abc"), Context("en")));
        Assert.Equal("Bruk høyst 2 tegn.", tooLong.Check(FormAnswer.FromText("abc"), Context("nb")));
        Assert.Equal("Max 2!", tooLong.Check(FormAnswer.FromText("abc"), Context("sv", new FormMessages { TooLong = "Max {0}!" })));
    }

    [Fact]
    public void Form_messages_replace_only_literal_placeholders_and_never_throw()
    {
        Assert.Equal("Max {max}!", FormMessages.Format("Max {max}!", 2));
        Assert.Equal("{1}", FormMessages.Format("{1}", 2));
        Assert.Equal("2 and 3", FormMessages.Format("{0} and {1}", 2, 3));
        Assert.Equal("2", FormMessages.Format("{0}", 2));
        Assert.Equal("Count {1}", FormMessages.Format("Count {0}", "{1}"));
        var input = new ShortTextInput { Label = "Name", MaxLength = 2 };
        Assert.Equal("Max {max}!", input.Check(FormAnswer.FromText("abc"), Context("sv", new FormMessages { TooLong = "Max {max}!" })));
        Assert.Equal("{1}!", input.Check(FormAnswer.FromText("abc"), Context("sv", new FormMessages { TooLong = "{1}!" })));
        Assert.Equal("Max 2!", input.Check(FormAnswer.FromText("abc"), Context("sv", new FormMessages { TooLong = "Max {0}!" })));
    }

    [Fact]
    public void Add_messages_refuses_null_blank_and_unavailable_placeholders()
    {
        var options = new FormsOptions();
        Assert.Throws<ArgumentNullException>(() => options.AddMessages("sv", null!));
        var blank = Assert.Throws<ArgumentException>(() => options.AddMessages("sv", new FormMessages { Required = " " }));
        Assert.Contains("sv", blank.Message, StringComparison.Ordinal);
        Assert.Contains("Required", blank.Message, StringComparison.Ordinal);
        var nullText = Assert.Throws<ArgumentException>(() => options.AddMessages("sv", new FormMessages { Required = null! }));
        Assert.Contains("sv", nullText.Message, StringComparison.Ordinal);
        Assert.Contains("Required", nullText.Message, StringComparison.Ordinal);
        var unknown = Assert.Throws<ArgumentException>(() => options.AddMessages("sv", new FormMessages { TooLong = "Max {max}!" }));
        Assert.Contains("sv", unknown.Message, StringComparison.Ordinal);
        Assert.Contains("TooLong", unknown.Message, StringComparison.Ordinal);
        Assert.Contains("{max}", unknown.Message, StringComparison.Ordinal);
        var tooMany = Assert.Throws<ArgumentException>(() => options.AddMessages("sv", new FormMessages { TooLong = "{1} too long" }));
        Assert.Contains("sv", tooMany.Message, StringComparison.Ordinal);
        Assert.Contains("TooLong", tooMany.Message, StringComparison.Ordinal);
        Assert.Contains("{1}", tooMany.Message, StringComparison.Ordinal);
        var none = Assert.Throws<ArgumentException>(() => options.AddMessages("sv", new FormMessages { Required = "{0}" }));
        Assert.Contains("sv", none.Message, StringComparison.Ordinal);
        Assert.Contains("Required", none.Message, StringComparison.Ordinal);

        var valid = new FormsOptions().AddMessages("sv", new FormMessages { TooLong = "Max {0}!", NumberRange = "{1} to {0}" });
        var registry = new FormMessagesRegistry(valid);
        Assert.Equal("Max {0}!", registry.For("sv").TooLong);
        Assert.Equal("Max 2!", FormMessages.Format(registry.For("sv").TooLong, 2));
        Assert.Equal("10 to 1", FormMessages.Format(registry.For("sv").NumberRange, 1, 10));
    }

    [Fact]
    public void Messages_registry_uses_core_norwegian_rule_and_added_languages()
    {
        var options = new FormsOptions();
        options.AddMessages("sv", new FormMessages { Required = "Fältet är obligatoriskt." });
        options.AddMessages("zh", new FormMessages { Required = "zh" });
        options.AddMessages("zh-Hant", new FormMessages { Required = "zh-Hant" });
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
        Assert.Equal("zh", registry.For("zh").Required);
        Assert.Equal("zh", registry.For("zh-Hans-TW").Required);
        Assert.Equal("zh-Hant", registry.For("zh-Hant").Required);
        Assert.Equal("zh-Hant", registry.For("zh-Hant-TW").Required);
        Assert.Equal("This field is required.", registry.For("de").Required);
        Assert.Equal("This field is required.", registry.For(null).Required);
        Assert.True(registry.Has("sv"));
        Assert.True(registry.Has("sv-SE"));
        Assert.True(registry.Has("zh-Hant-TW"));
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

    [Fact]
    public void Form_input_checker_gives_the_checkbox_message_for_an_unticked_required_box()
    {
        var checker = new FormInputChecker();
        var checkbox = new CheckboxInput { Label = "I agree", Required = true };
        Assert.Equal(FormMessages.English.Checkbox, checker.Check(checkbox, new FormAnswer([]), "en"));
        Assert.Equal(FormMessages.English.Checkbox, checker.Check(checkbox, FormAnswer.FromText("false"), "en"));
        Assert.Equal(FormMessages.Norwegian.Checkbox, checker.Check(checkbox, new FormAnswer([]), "nb"));
        Assert.Null(checker.Check(checkbox, FormAnswer.FromText("true"), "en"));
        Assert.Null(checker.Check(checkbox, FormAnswer.FromText("on"), "en"));
    }

    [Fact]
    public void Invalid_characters_are_refused_for_every_input_before_its_own_check()
    {
        var checker = new FormInputChecker();
        IFormInput[] inputs =
        [
            new ShortTextInput { Label = "Short" },
            new LongTextInput { Label = "Long" },
            new EmailInput { Label = "Email" },
            new PhoneInput { Label = "Phone" },
            new NumberInput { Label = "Number" },
            new DateInput { Label = "Date" },
            new ChoiceInput { Label = "Choice", Options = Options(("a", "A")) },
            new MultipleChoiceInput { Label = "Choices", Options = Options(("a", "A")) },
            new CheckboxInput { Label = "Checkbox" },
            new RichTextInput { Text = RichText.Empty },
            new SiteInput(),
        ];
        foreach (var input in inputs)
        {
            Assert.Equal(FormMessages.English.InvalidCharacters, checker.Check(input, FormAnswer.FromText("a\0b"), "en"));
            Assert.Equal(FormMessages.English.InvalidCharacters, checker.Check(input, FormAnswer.FromText("\uD800"), "en"));
            Assert.Equal(FormMessages.English.InvalidCharacters, checker.Check(input, FormAnswer.FromText("\uDC00"), "en"));
            Assert.Equal(FormMessages.Norwegian.InvalidCharacters, checker.Check(input, new FormAnswer(["ok", "x\0"]), "nb"));
            Assert.Equal(FormMessages.English.InvalidCharacters, checker.Check(input, FormAnswer.FromText("x\uD83D"), "en"));
        }
        // A valid surrogate pair is not unpaired, and the input's own check then runs.
        Assert.Null(checker.Check(new ShortTextInput { Label = "Short" }, FormAnswer.FromText("😀"), "en"));
        Assert.Equal("SITE:x:en", checker.Check(new SiteInput(), FormAnswer.FromText("x"), "en"));
    }

    [Fact]
    public void Hard_limits_apply_to_every_input_before_its_own_check()
    {
        var checker = new FormInputChecker();
        var rich = new RichTextInput { Text = RichText.Empty };
        var context = new FormCheckContext("en", FormMessages.English);
        // 200 values are allowed, 201 are not.
        Assert.Null(checker.Check(rich, new FormAnswer([.. Enumerable.Repeat("a", FormLimits.MaxValues)]), context));
        Assert.Equal(FormMessages.Format(context.Messages.TooManyValues, FormLimits.MaxValues),
            checker.Check(rich, new FormAnswer([.. Enumerable.Repeat("a", FormLimits.MaxValues + 1)]), context));
        // 20 000 UTF-16 units are allowed per value, 20 001 are not.
        Assert.Null(checker.Check(rich, FormAnswer.FromText(new string('a', FormLimits.MaxValueLength)), context));
        Assert.Equal(FormMessages.Format(context.Messages.TooLong, FormLimits.MaxValueLength),
            checker.Check(rich, FormAnswer.FromText(new string('a', FormLimits.MaxValueLength + 1)), context));
        // A letter with 200 000 combining marks is one visible character but over the hard limit.
        var combining = "a" + new string('\u0301', 200_000);
        Assert.Equal(FormMessages.Format(context.Messages.TooLong, FormLimits.MaxValueLength),
            checker.Check(new ShortTextInput { Label = "Short" }, FormAnswer.FromText(combining), context));
        // A number may have at most 64 characters.
        Assert.Null(checker.Check(new NumberInput { Label = "Number" }, FormAnswer.FromText(new string('1', 64)), context));
        Assert.NotNull(checker.Check(new NumberInput { Label = "Number" }, FormAnswer.FromText(new string('1', 65)), context));
        // A site's own input also gets the hard limits before its Check runs.
        Assert.Equal("SITE:x:en", checker.Check(new SiteInput(), FormAnswer.FromText("x"), context));
        Assert.Equal(FormMessages.Format(context.Messages.TooLong, FormLimits.MaxValueLength),
            checker.Check(new SiteInput(), FormAnswer.FromText(new string('x', FormLimits.MaxValueLength + 1)), context));
    }

    private sealed record SiteInput : IFormInput
    {
        public bool Required { get; init; } = true;

        public string? Check(FormAnswer answer, FormCheckContext context) =>
            answer.Text is { Length: > 0 } text ? $"SITE:{text}:{context.Locale}" : null;
    }
}
