// The core's `refNotLive` warnings (docs/spec/06-api.md): references of what is published that will lead nowhere on the site.
// Which they are is the core's to say; this only reads them out of a result, or out of a refusal that carries them. The reminders of
// pictures without a description (`pictureWithoutText`) name an entry, a target and a field in the same way.
import type { JsonValue } from "@aronia-cms/client";

/** A reference that will lead nowhere once its entry is published. */
export interface NotLive {
  entry: string;
  target: string;
  /** The field, as a JSON Pointer (`/fields/hero`). */
  pointer: string;
  locales: readonly string[];
}

/** The references that will lead nowhere, one for each entry and target, and whether the core left some out. */
export const notLiveIn = (warnings: unknown): { items: NotLive[]; more: boolean } => read(warnings, "refNotLive");

/** The pictures that are shown without a description, one for each entry and picture, and whether the core left some out. */
export const withoutTextIn = (warnings: unknown): { items: NotLive[]; more: boolean } => read(warnings, "pictureWithoutText");

function read(warnings: unknown, code: string): { items: NotLive[]; more: boolean } {
  if (!Array.isArray(warnings)) return { items: [], more: false };
  const items = new Map<string, NotLive>();
  let more = false;
  for (const warning of warnings as ({ [key: string]: JsonValue | undefined } | null)[]) {
    if (warning?.["code"] === "moreWarnings") more = true;
    if (warning?.["code"] !== code || typeof warning["entry"] !== "string" || typeof warning["target"] !== "string") continue;
    const locales = Array.isArray(warning["locales"]) ? warning["locales"].filter((l): l is string => typeof l === "string") : [];
    const key = `${warning["entry"]} ${warning["target"]}`;
    const known = items.get(key);
    items.set(
      key,
      known
        ? { ...known, locales: [...new Set([...known.locales, ...locales])] }
        : { entry: warning["entry"], target: warning["target"], pointer: typeof warning["path"] === "string" ? warning["path"] : "", locales },
    );
  }
  return { items: [...items.values()], more };
}
