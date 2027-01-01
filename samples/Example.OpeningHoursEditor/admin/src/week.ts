// The field's value and what the editor does with it.
export const DAYS = ["monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday"] as const;

export type DayKey = (typeof DAYS)[number];

/** Times as the core stores them (`09:00:00`). Both null: closed that day. */
export interface Hours {
  opens: string | null;
  closes: string | null;
}

export type Week = { [day in DayKey]?: Partial<Hours> | null };

export const CLOSED: Hours = { opens: null, closes: null };
const USUAL: Hours = { opens: "09:00:00", closes: "17:00:00" };

export function hoursOf(week: Week, day: DayKey): Hours {
  return { opens: week[day]?.opens ?? null, closes: week[day]?.closes ?? null };
}

export function isOpen({ opens, closes }: Hours): boolean {
  return opens !== null || closes !== null;
}

export function withHours(week: Week, days: readonly DayKey[], hours: Hours): Week {
  const next = { ...week };
  for (const day of days) next[day] = { ...week[day], ...hours };
  return next;
}

/** A new week: weekdays from 9 to 5, closed in the weekend. */
export function usualWeek(): Week {
  return withHours(withHours({}, DAYS, CLOSED), DAYS.slice(0, 5), USUAL);
}

/** What a day gets when it is opened: the hours of the open day nearest before it, else after it, else 9 to 5. */
export function suggestedHours(week: Week, day: DayKey): Hours {
  const at = DAYS.indexOf(day);
  const nearest = [...DAYS.slice(0, at).reverse(), ...DAYS.slice(at + 1)];
  for (const other of nearest) {
    const hours = hoursOf(week, other);
    if (hours.opens !== null && hours.closes !== null) return hours;
  }
  return USUAL;
}

/** The days to copy to unless the person picks others: the rest of the weekdays, or the other day of the weekend. */
export function usualTargets(day: DayKey): DayKey[] {
  const weekend = DAYS.indexOf(day) >= 5;
  return DAYS.filter((other) => other !== day && DAYS.indexOf(other) >= 5 === weekend);
}
