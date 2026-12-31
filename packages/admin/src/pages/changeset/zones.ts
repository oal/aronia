// Dates and times in a named time zone (docs/spec/13-admin.md#changesets): scheduling asks for a wall-clock date and
// time in a zone the person picks (their browser's by default) and sends the instant it names; the dialog shows that
// instant in the chosen zone and in the browser's. Only Intl: no time zone data of our own.

/** The browser's time zone (IANA name), else UTC. */
export function browserZone(): string {
  try {
    return Intl.DateTimeFormat().resolvedOptions().timeZone || "UTC";
  } catch {
    return "UTC";
  }
}

/** Every time zone the browser knows by name, the browser's own and UTC among them. */
export function timeZones(own: string = browserZone()): string[] {
  let names: string[] = [];
  try {
    names = Intl.supportedValuesOf("timeZone");
  } catch {
    names = [];
  }
  const all = new Set(names);
  all.add(own);
  all.add("UTC");
  return [...all].sort((a, b) => a.localeCompare(b));
}

/** A zone's offset from UTC as the language writes it short ("GMT+1", "GMT−5"), at an instant; "UTC" for UTC itself. */
export function offsetText(zone: string, lang: string, instant: number = Date.now()): string {
  if (zone === "UTC" || zone === "Etc/UTC") return "UTC";
  try {
    const part = new Intl.DateTimeFormat(lang, { timeZone: zone, timeZoneName: "shortOffset" }).formatToParts(new Date(instant)).find((p) => p.type === "timeZoneName");
    return part?.value ?? zone;
  } catch {
    return zone;
  }
}

/** A zone's place: the last part of its IANA name, spaced ("America/Argentina/Buenos_Aires" is Buenos Aires). */
export function zonePlace(zone: string): string {
  const last = zone.split("/").pop() ?? zone;
  return last.replace(/_/g, " ");
}

/** A zone for people: its place and its offset at the instant ("Oslo (GMT+1)"); the IANA name stays the value. */
export function zoneLabel(zone: string, lang: string, instant: number = Date.now()): string {
  if (zone === "UTC") return "UTC";
  return `${zonePlace(zone)} (${offsetText(zone, lang, instant)})`;
}

/** Whether a name is a time zone Intl accepts. */
export function isTimeZone(zone: string): boolean {
  try {
    new Intl.DateTimeFormat("en-US", { timeZone: zone });
    return true;
  } catch {
    return false;
  }
}

interface WallClock {
  year: number;
  month: number;
  day: number;
  hour: number;
  minute: number;
}

/** The wall clock in a zone at an instant. */
export function wallClockAt(instant: number, zone: string): WallClock {
  const parts = new Intl.DateTimeFormat("en-US", {
    timeZone: zone,
    hourCycle: "h23",
    year: "numeric",
    month: "2-digit",
    day: "2-digit",
    hour: "2-digit",
    minute: "2-digit",
  }).formatToParts(new Date(instant));
  const get = (type: Intl.DateTimeFormatPartTypes) => Number(parts.find((p) => p.type === type)?.value ?? "0");
  return { year: get("year"), month: get("month"), day: get("day"), hour: get("hour") % 24, minute: get("minute") };
}

/** The zone's offset from UTC at an instant, in milliseconds (east positive). */
function offsetAt(instant: number, zone: string): number {
  const w = wallClockAt(instant, zone);
  const truncated = instant - (((instant % 60_000) + 60_000) % 60_000);
  return Date.UTC(w.year, w.month - 1, w.day, w.hour, w.minute) - truncated;
}

/** Reads `YYYY-MM-DD` and `HH:MM` (what date and time inputs give); null when either isn't one. */
export function parseWallClock(date: string, time: string): WallClock | null {
  const d = /^(\d{4})-(\d{2})-(\d{2})$/.exec(date);
  const t = /^(\d{2}):(\d{2})$/.exec(time);
  if (!d || !t) return null;
  const clock = { year: Number(d[1]), month: Number(d[2]), day: Number(d[3]), hour: Number(t[1]), minute: Number(t[2]) };
  if (clock.month < 1 || clock.month > 12 || clock.day < 1 || clock.day > 31 || clock.hour > 23 || clock.minute > 59) return null;
  return clock;
}

/**
 * The instant a wall-clock date and time names in a zone. A time a clock change skips (in the hour lost in spring)
 * moves forward by the gap (02:30 becomes 03:30); a time that happens twice (the hour gained in autumn) names the first.
 */
export function zonedInstant(date: string, time: string, zone: string): Date | null {
  const clock = parseWallClock(date, time);
  if (!clock || !isTimeZone(zone)) return null;
  const local = Date.UTC(clock.year, clock.month - 1, clock.day, clock.hour, clock.minute);
  // The offset an hour or so either side settles it: try the earlier one first (the first of a repeated hour).
  const candidates = [offsetAt(local - 3 * 3_600_000, zone), offsetAt(local + 3 * 3_600_000, zone)].sort((a, b) => b - a);
  for (const offset of candidates) {
    const instant = local - offset;
    const back = wallClockAt(instant, zone);
    if (back.year === clock.year && back.month === clock.month && back.day === clock.day && back.hour === clock.hour && back.minute === clock.minute) {
      return new Date(instant);
    }
  }
  // In a gap: the wall-clock reading with the offset from before the gap, which lands as far past the gap's start.
  return new Date(local - Math.min(...candidates));
}

/** The date and time inputs' values for an instant in a zone. */
export function wallClockInputs(instant: number, zone: string): { date: string; time: string } {
  const w = wallClockAt(instant, zone);
  const pad = (n: number, size = 2) => String(n).padStart(size, "0");
  return { date: `${pad(w.year, 4)}-${pad(w.month)}-${pad(w.day)}`, time: `${pad(w.hour)}:${pad(w.minute)}` };
}

const FORMAT_LOCALES: { readonly [lang: string]: string } = {
  en: "en-GB",
  nb: "nb-NO",
  da: "da-DK",
  sv: "sv-SE",
  de: "de-DE",
  fr: "fr-FR",
};

const formatLocale = (lang: string): string => FORMAT_LOCALES[lang] ?? "en-GB";

/** An instant written in a zone, the UI language's way, with the zone's name ("Tuesday 8 December 2026 at 09:00 CET"). */
export function formatInZone(instant: Date | string, zone: string, lang: string): string {
  const date = typeof instant === "string" ? new Date(instant) : instant;
  if (Number.isNaN(date.getTime())) return "—";
  return new Intl.DateTimeFormat(formatLocale(lang), {
    timeZone: zone,
    weekday: "long",
    day: "numeric",
    month: "long",
    year: "numeric",
    hour: "2-digit",
    minute: "2-digit",
    timeZoneName: "short",
  }).format(date);
}

/** The same in the browser's time zone: how a time something goes live or comes off the site is written wherever it is said. */
export const formatHere = (instant: Date | string, lang: string): string => formatInZone(instant, browserZone(), lang);

/** The same moment where there is little room: "30 Dec, 03:05", kept on one line, with the year where it isn't this one. */
export function formatShortInZone(instant: string, zone: string, lang: string): string {
  const date = new Date(instant);
  if (Number.isNaN(date.getTime())) return "—";
  const locale = formatLocale(lang);
  const year = (d: Date) => new Intl.DateTimeFormat(locale, { timeZone: zone, year: "numeric" }).format(d);
  return new Intl.DateTimeFormat(locale, {
    timeZone: zone,
    day: "numeric",
    month: "short",
    ...(year(date) === year(new Date()) ? {} : { year: "numeric" as const }),
    hour: "2-digit",
    minute: "2-digit",
  })
    .format(date)
    .replaceAll(" ", "\u00a0");
}

/** The weekday of a date input's value ("Monday"), or "" when it isn't a date. */
export function weekdayOf(date: string, lang: string): string {
  const clock = parseWallClock(date, "12:00");
  if (clock === null) return "";
  return new Intl.DateTimeFormat(formatLocale(lang), { timeZone: "UTC", weekday: "long" }).format(Date.UTC(clock.year, clock.month - 1, clock.day, 12));
}
