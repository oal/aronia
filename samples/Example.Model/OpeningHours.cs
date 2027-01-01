using Aronia;

namespace Example.Model;

/// <summary>
/// When a place is open, by weekday: plain values, so the APIs, the generated types and the built-in editor know them. The admin
/// edits them with the editor of samples/Example.OpeningHoursEditor where the host has it.
/// </summary>
public sealed record OpeningHours
{
    [Display("Monday")]
    public OpeningDay Monday { get; init; } = new();

    [Display("Tuesday")]
    public OpeningDay Tuesday { get; init; } = new();

    [Display("Wednesday")]
    public OpeningDay Wednesday { get; init; } = new();

    [Display("Thursday")]
    public OpeningDay Thursday { get; init; } = new();

    [Display("Friday")]
    public OpeningDay Friday { get; init; } = new();

    [Display("Saturday")]
    public OpeningDay Saturday { get; init; } = new();

    [Display("Sunday")]
    public OpeningDay Sunday { get; init; } = new();
}

/// <summary>A day's hours. A day without times is closed.</summary>
public sealed record OpeningDay
{
    [Display("Opens")]
    public TimeOnly? Opens { get; init; }

    [Display("Closes", Description = "Leave both times empty when it is closed.")]
    public TimeOnly? Closes { get; init; }
}

/// <summary>The rule for opening hours, which holds for every way in: a day has both times or none, and closes after it opens (midnight is the day's end).</summary>
public sealed class OpeningHoursCheck : IValidator<LandingPage>
{
    private static readonly LocalizedText s_both = new("Give both an opening and a closing time, or none when it is closed.", "Oppgi både åpningstid og stengetid, eller ingen når det er stengt.");

    private static readonly LocalizedText s_order = new("The closing time must be after the opening time.", "Stengetiden må være etter åpningstiden.");

    public IEnumerable<ValidationProblem> Validate(LandingPage value, ValidationContext context, CancellationToken cancellationToken)
    {
        if (value.OpeningHours is not { } hours)
        {
            yield break;
        }
        (string Key, OpeningDay Day)[] week =
        [
            ("monday", hours.Monday), ("tuesday", hours.Tuesday), ("wednesday", hours.Wednesday), ("thursday", hours.Thursday),
            ("friday", hours.Friday), ("saturday", hours.Saturday), ("sunday", hours.Sunday),
        ];
        foreach (var (key, day) in week)
        {
            var pointer = $"/fields/openingHours/{key}/";
            if (day.Opens is null != day.Closes is null)
            {
                yield return new(pointer + (day.Opens is null ? "opens" : "closes"), s_both);
            }
            else if (day.Closes is { } closes && closes != TimeOnly.MinValue && closes <= day.Opens)
            {
                yield return new(pointer + "closes", s_order);
            }
        }
    }
}
