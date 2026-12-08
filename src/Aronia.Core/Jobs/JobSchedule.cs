using System.Globalization;

namespace Aronia.Jobs;

/// <summary>
/// When a job runs: a five-field cron expression in UTC (<c>minute hour day-of-month month day-of-week</c>, with <c>*</c>,
/// lists, ranges and <c>/</c> steps; day of week 0–6 from Sunday, 7 also Sunday; when both day fields are restricted,
/// either may match, as in cron), or an interval (<c>30s</c>, <c>5m</c>, <c>2h</c>, <c>1d</c>).
/// </summary>
public sealed class JobSchedule
{
    private readonly TimeSpan? _interval;
    private readonly bool[] _minutes = new bool[60];
    private readonly bool[] _hours = new bool[24];
    private readonly bool[] _days = new bool[32];
    private readonly bool[] _months = new bool[13];
    private readonly bool[] _weekdays = new bool[7];
    private readonly bool _anyDay;
    private readonly bool _anyWeekday;

    private JobSchedule(string text, TimeSpan interval)
    {
        Text = text;
        _interval = interval;
    }

    private JobSchedule(string text, string[] fields)
    {
        Text = text;
        Fill(_minutes, fields[0], 0, 59, text);
        Fill(_hours, fields[1], 0, 23, text);
        Fill(_days, fields[2], 1, 31, text);
        Fill(_months, fields[3], 1, 12, text);
        var weekdays = new bool[8];
        Fill(weekdays, fields[4], 0, 7, text);
        for (var i = 0; i < 7; i++)
        {
            _weekdays[i] = weekdays[i] || (i == 0 && weekdays[7]);
        }
        _anyDay = fields[2] == "*";
        _anyWeekday = fields[4] == "*";
    }

    /// <summary>The schedule as written.</summary>
    public string Text { get; }

    public static JobSchedule Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var trimmed = text.Trim();
        if (trimmed.Length >= 2 && char.IsAsciiDigit(trimmed[0]) && trimmed[^1] is 's' or 'm' or 'h' or 'd' && !trimmed.Contains(' ', StringComparison.Ordinal)
            && int.TryParse(trimmed[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var amount) && amount > 0)
        {
            return new JobSchedule(trimmed, trimmed[^1] switch
            {
                's' => TimeSpan.FromSeconds(amount),
                'm' => TimeSpan.FromMinutes(amount),
                'h' => TimeSpan.FromHours(amount),
                _ => TimeSpan.FromDays(amount),
            });
        }
        var fields = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 5)
        {
            throw new FormatException($"Aronia: the job schedule '{text}' is neither a five-field cron expression nor an interval such as 5m.");
        }
        return new JobSchedule(trimmed, fields);
    }

    /// <summary>The first time the job is due after <paramref name="after"/>.</summary>
    public DateTimeOffset Next(DateTimeOffset after)
    {
        if (_interval is { } interval)
        {
            return after + interval;
        }
        var t = after.ToUniversalTime();
        t = new DateTimeOffset(t.Year, t.Month, t.Day, t.Hour, t.Minute, 0, TimeSpan.Zero).AddMinutes(1);
        // At most about four years of minutes, but skipping whole days and hours keeps it short.
        for (var guard = 0; guard < 600_000; guard++)
        {
            if (!_months[t.Month])
            {
                t = new DateTimeOffset(t.Year, t.Month, 1, 0, 0, 0, TimeSpan.Zero).AddMonths(1);
                continue;
            }
            if (!DayMatches(t))
            {
                t = new DateTimeOffset(t.Year, t.Month, t.Day, 0, 0, 0, TimeSpan.Zero).AddDays(1);
                continue;
            }
            if (!_hours[t.Hour])
            {
                t = new DateTimeOffset(t.Year, t.Month, t.Day, t.Hour, 0, 0, TimeSpan.Zero).AddHours(1);
                continue;
            }
            if (!_minutes[t.Minute])
            {
                t = t.AddMinutes(1);
                continue;
            }
            return t;
        }
        throw new InvalidOperationException($"Aronia: the job schedule '{Text}' never matches.");
    }

    private bool DayMatches(DateTimeOffset t)
    {
        var day = _days[t.Day];
        var weekday = _weekdays[(int)t.DayOfWeek];
        return (_anyDay, _anyWeekday) switch
        {
            (true, true) => true,
            (true, false) => weekday,
            (false, true) => day,
            _ => day || weekday,
        };
    }

    private static void Fill(bool[] set, string field, int min, int max, string text)
    {
        foreach (var part in field.Split(','))
        {
            var step = 1;
            var range = part;
            if (part.IndexOf('/', StringComparison.Ordinal) is var slash and >= 0)
            {
                if (!int.TryParse(part[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out step) || step < 1)
                {
                    throw Bad(text, part);
                }
                range = part[..slash];
            }
            int from, to;
            if (range == "*")
            {
                (from, to) = (min, max);
            }
            else if (range.IndexOf('-', StringComparison.Ordinal) is var dash and > 0)
            {
                from = Number(range[..dash], min, max, text, part);
                to = Number(range[(dash + 1)..], min, max, text, part);
            }
            else
            {
                from = Number(range, min, max, text, part);
                to = part.Contains('/', StringComparison.Ordinal) ? max : from;
            }
            if (from > to)
            {
                throw Bad(text, part);
            }
            for (var i = from; i <= to; i += step)
            {
                set[i] = true;
            }
        }
    }

    private static int Number(string text, int min, int max, string schedule, string part) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value >= min && value <= max ? value : throw Bad(schedule, part);

    private static FormatException Bad(string schedule, string part) => new($"Aronia: '{part}' in the job schedule '{schedule}' isn't valid cron.");

    public override string ToString() => Text;
}
