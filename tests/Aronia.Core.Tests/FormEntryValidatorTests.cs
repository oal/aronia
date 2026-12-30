using Aronia.Forms;

namespace Aronia.Core.Tests;

/// <summary>The publish checks of a form (docs/spec/10-platform.md#forms), each at its field.</summary>
public sealed class FormEntryValidatorTests
{
    private static readonly FormEntryValidator Validator = new();

    private static FormEntry Form(params IFormInput[] inputs) => new()
    {
        Title = "Contact",
        SubmitText = "Send",
        SuccessMessage = "Thank you.",
        Inputs = [.. inputs.Select((input, i) => new Component<IFormInput>(input, $"i{i}"))],
    };

    private static List<ValidationProblem> Check(FormEntry form, string locale = "en") =>
        [.. Validator.Validate(form, new ValidationContext(Guid.NewGuid(), locale), CancellationToken.None)];


    [Fact]
    public void Each_check_reports_its_pointer_and_both_titles()
    {
        var noInputs = Assert.Single(Check(Form()));
        Assert.Equal(("/fields/inputs", "The form needs at least one input", "Skjemaet trenger minst én inndata"),
            (noInputs.Pointer, noInputs.Title.En, noInputs.Title.Nb));

        var duplicate = Assert.Single(Check(Form(
            new ShortTextInput { Label = "One", Name = "same" },
            new ShortTextInput { Label = "Two", Name = "same" })));
        Assert.Equal(("/fields/inputs/1/fields/name", "Each input's name for integrations must be unique", "Hvert inndatas navn for integrasjoner må være unikt"),
            (duplicate.Pointer, duplicate.Title.En, duplicate.Title.Nb));

        var lengths = Check(Form(new ShortTextInput { Label = "Short", MinLength = 5, MaxLength = 2 }));
        Assert.Contains(lengths, p => p.Pointer == "/fields/inputs/0/fields/minLength" && p.Title.En == "The shortest length is longer than the longest");

        var negative = Check(Form(new ShortTextInput { Label = "Short", MinLength = -1, MaxLength = 0 }));
        Assert.Contains(negative, p => p.Pointer == "/fields/inputs/0/fields/minLength" && p.Title.En == "The shortest length can't be negative");
        Assert.Contains(negative, p => p.Pointer == "/fields/inputs/0/fields/maxLength" && p.Title.En == "The longest length must be at least 1");

        var number = Assert.Single(Check(Form(new NumberInput { Label = "Number", Min = 5, Max = 2 })));
        Assert.Equal(("/fields/inputs/0/fields/min", "The smallest value is above the largest", "Den minste verdien er høyere enn den største"),
            (number.Pointer, number.Title.En, number.Title.Nb));

        var date = Assert.Single(Check(Form(new DateInput { Label = "Date", Min = new DateOnly(2026, 2, 1), Max = new DateOnly(2026, 1, 1) })));
        Assert.Equal(("/fields/inputs/0/fields/min", "The earliest date is after the latest", "Den tidligste datoen er etter den seneste"),
            (date.Pointer, date.Title.En, date.Title.Nb));

        var noOptions = Assert.Single(Check(Form(new ChoiceInput { Label = "Choice" })));
        Assert.Equal(("/fields/inputs/0/fields/options", "A choice needs at least one option", "Et valg trenger minst ett alternativ"),
            (noOptions.Pointer, noOptions.Title.En, noOptions.Title.Nb));

        var multiple = Check(Form(new MultipleChoiceInput
        {
            Label = "Multiple",
            MinChoices = 3,
            MaxChoices = 1,
            Options = [new Component<FormOption>(new FormOption { Label = "A" }, "a"), new Component<FormOption>(new FormOption { Label = "B" }, "b")],
        }));
        Assert.Contains(multiple, p => p.Pointer == "/fields/inputs/0/fields/minChoices" && p.Title.En == "The fewest choices is more than the most");

        var tooMany = Assert.Single(Check(Form(new MultipleChoiceInput
        {
            Label = "Multiple",
            MaxChoices = 3,
            Options = [new Component<FormOption>(new FormOption { Label = "A" }, "a"), new Component<FormOption>(new FormOption { Label = "B" }, "b")],
        })));
        Assert.Equal("/fields/inputs/0/fields/maxChoices", tooMany.Pointer);
        Assert.Equal("The most choices is more than the options", tooMany.Title.En);

        var blankOption = Assert.Single(Check(Form(new ChoiceInput
        {
            Label = "Choice",
            Options = [new Component<FormOption>(new FormOption { Label = "  " }, "a")],
        })));
        Assert.Equal(("/fields/inputs/0/fields/options/0/fields/label", "The option's label is required"),
            (blankOption.Pointer, blankOption.Title.En));

        var retention = Assert.Single(Check(Form(new ShortTextInput { Label = "Name" }) with { RetentionDays = 0 }));
        Assert.Equal(("/fields/retentionDays", "Days to keep submissions must be at least 1"), (retention.Pointer, retention.Title.En));
    }

    [Fact]
    public void Blank_visitor_texts_are_refused_at_their_fields()
    {
        var form = Form(new ShortTextInput { Label = "  " }) with
        {
            Title = " ",
            SubmitText = " ",
            SuccessMessage = " ",
        };
        var problems = Check(form);
        Assert.Equal(["/fields/title", "/fields/submitText", "/fields/successMessage", "/fields/inputs/0/fields/label"],
            problems.Select(p => p.Pointer));
        Assert.All(problems, p => Assert.False(string.IsNullOrWhiteSpace(p.Hint)));
    }
}
