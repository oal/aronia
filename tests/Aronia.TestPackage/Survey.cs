using System.Collections.Generic;
using Aronia;

[assembly: ContentPackage("survey")]

namespace Aronia.TestPackage;

/// <summary>The tone of a survey's questions.</summary>
public enum SurveyTone
{
    Plain = 0,
    Friendly = 1,
}

/// <summary>A survey's extra metadata.</summary>
public sealed record SurveyMeta
{
    public string? Source { get; init; }

    public bool? Public { get; init; }
}

/// <summary>A component kind a survey holds; a site may add its own component types to the same list.</summary>
public interface ISurveyInput : IComponent;

/// <summary>A survey an editor builds from inputs.</summary>
[Entry("surveyForm")]
public sealed record SurveyForm : IEntry
{
    [Title]
    public required string Name { get; init; }

    public bool Enabled { get; init; } = false;

    [Default(true)]
    public bool Anonymous { get; init; } = true;

    [Default(3)]
    public int Rounds { get; init; } = 3;

    [Default("Say it plainly")]
    public string Hint { get; init; } = "Say it plainly";

    [Default(SurveyTone.Friendly)]
    public SurveyTone Tone { get; init; } = SurveyTone.Friendly;

    [Default("one", "two")]
    public IReadOnlyList<string> Tags { get; init; } = ["one", "two"];

    public SurveyMeta Meta { get; init; } = new();

    public Components<ISurveyInput> Inputs { get; init; } = [];
}

/// <summary>A text input a survey form asks.</summary>
[Component("surveyText")]
public sealed record SurveyText : ISurveyInput
{
    public required string Prompt { get; init; }

    public bool Required { get; init; } = false;
}

/// <summary>
/// A publish check the survey package ships for its own type: it reads the typed values and refuses a survey with more
/// than five rounds.
/// </summary>
public sealed class SurveyFormCheck : IValidator<SurveyForm>
{
    public IEnumerable<ValidationProblem> Validate(SurveyForm value, ValidationContext context)
    {
        if (value.Rounds > 5)
        {
            yield return new ValidationProblem("/fields/rounds", new LocalizedText("Too many rounds", "For mange runder"))
            {
                Detail = new LocalizedText($"A survey takes at most 5 rounds, not {value.Rounds}.", $"Et spørreskjema tar høyst 5 runder, ikke {value.Rounds}."),
                Hint = new LocalizedText("Set rounds to 5 or fewer.", "Sett rounds til 5 eller færre."),
            };
        }
    }
}
