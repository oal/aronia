// People's address: `?q=&state=` the list's filters, `?resume=<nonce>` a form this tab left for the step-up page.

export const PEOPLE_STATES = ["any", "active", "invited", "disabled"] as const;

export type PeopleState = (typeof PEOPLE_STATES)[number];

export interface PeopleSearch {
  q?: string;
  state?: Exclude<PeopleState, "any">;
  resume?: string;
}

/** The address's filters, without what isn't one. */
export function readPeopleSearch(search: Record<string, unknown>): PeopleSearch {
  const q = typeof search["q"] === "string" || typeof search["q"] === "number" ? String(search["q"]).trim() : "";
  const state = PEOPLE_STATES.find((s) => s === search["state"]);
  return {
    ...(q ? { q } : {}),
    ...(state !== undefined && state !== "any" ? { state } : {}),
    ...(typeof search["resume"] === "string" ? { resume: search["resume"] } : {}),
  };
}
