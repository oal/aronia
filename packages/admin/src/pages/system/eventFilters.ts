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
