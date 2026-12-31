// An event type by name in the admin (System › Events, a webhook's events). The core's label (`events.types`) is the CLI's and
// the API's too, where a changeset is a changeset; the admin calls it a request everywhere, so it words those types itself.
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import type { I18n } from "../i18n/i18n.js";
import type { PlainKey } from "../i18n/types.js";

export type EventType = AuthoringResult<"events.types">["items"][number];

const OWN: { readonly [type: string]: PlainKey } = {
  "changeset.created": "events.type.created",
  "changeset.updated": "events.type.updated",
  "changeset.entryAdded": "events.type.entryAdded",
  "changeset.entryRemoved": "events.type.entryRemoved",
  "changeset.changeAdded": "events.type.changeAdded",
  "changeset.scheduled": "events.type.scheduled",
  "changeset.unscheduled": "events.type.unscheduled",
  "changeset.published": "events.type.published",
  "changeset.failed": "events.type.failed",
  "changeset.abandoned": "events.type.abandoned",
  "changeset.approved": "events.type.approved",
};

/** An event type's label in the UI language, or its own name when the host doesn't know it. */
export function eventTypeLabel(name: string, known: EventType | undefined, { t, lang }: Pick<I18n, "t" | "lang">): string {
  const own = Object.hasOwn(OWN, name) ? OWN[name] : undefined;
  return own ? t(own) : known?.label[lang === "nb" ? "nb" : "en"] || name;
}
