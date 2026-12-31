// The event log's filters, kept in the URL (`/admin/system/events?type=entry.*&actor=me`), and the input they make.
import type { AuthoringInput } from "@aronia-cms/client/authoring";

/** The event log's filters, kept in the URL so a view can be linked to. */
export interface EventFilters {
  type?: string | undefined;
  actor?: string | undefined;
  client?: string | undefined;
  entry?: string | undefined;
  changeset?: string | undefined;
  since?: string | undefined;
}

export const EVENT_FILTER_KEYS = ["type", "actor", "client", "entry", "changeset", "since"] as const;

/** Reads the filters from the URL's search, dropping anything that isn't a text value. */
export function readEventFilters(search: Record<string, unknown>): EventFilters {
  const filters: EventFilters = {};
  for (const key of EVENT_FILTER_KEYS) {
    const value = search[key];
    if (typeof value === "string" && value.trim().length > 0) filters[key] = value.trim();
  }
  return filters;
}

/** events.list's input for the filters. */
export function eventsInput(filters: EventFilters): AuthoringInput<"events.list"> {
  return {
    ...(filters.type ? { type: filters.type } : {}),
    ...(filters.actor ? { actor: filters.actor } : {}),
    ...(filters.client ? { client: filters.client } : {}),
    ...(filters.entry ? { entry: filters.entry } : {}),
    ...(filters.changeset ? { changeset: filters.changeset } : {}),
    ...(filters.since ? { since: filters.since } : {}),
  };
}

/** The day an instant falls on in the browser's time zone, as a date field takes it; empty for none, or for what isn't a time. */
export function dayOf(since: string | undefined): string {
  const at = new Date(since ?? "");
  if (Number.isNaN(at.getTime())) return "";
  const pad = (n: number, length: number) => String(n).padStart(length, "0");
  return `${pad(at.getFullYear(), 4)}-${pad(at.getMonth() + 1, 2)}-${pad(at.getDate(), 2)}`;
}

/** The start of a day in the browser's time zone, as the instant `events.list` takes (`2026-12-05T23:00:00Z`). */
export function startOfDay(day: string): string | undefined {
  const at = new Date(`${day}T00:00:00`);
  return Number.isNaN(at.getTime()) ? undefined : at.toISOString().replace(/\.\d{3}Z$/, "Z");
}

/** Whether the filter names a time within its day (a link made elsewhere), which a date field can't show. */
export function withinDay(since: string | undefined): boolean {
  const day = dayOf(since);
  return since !== undefined && day !== "" && Date.parse(since) !== Date.parse(startOfDay(day) ?? "");
}
