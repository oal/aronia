// What the live stream sends (docs/spec/13-admin.md#live-updates), typed. A hint only says what to read again: it carries no
// content, and nothing here takes a right from it.
import type { JsonValue } from "@aronia-cms/client";

/** An event in the log: which entry, in which language and layer, and the names of the fields it changed. */
export interface ChangeHint {
  kind: "change";
  type: string;
  entry: string | null;
  locale: string | null;
  changeset: string | null;
  fields: readonly string[];
}

/** Somebody opened, left or claimed something (`field`: null for a whole part, and for presence). */
export interface HoldHint {
  kind: "presence" | "claim";
  entry: string;
  locale: string | null;
  changeset: string | null;
  field: string | null;
}

export type LiveHint =
  | ChangeHint
  | HoldHint
  /** The stream is open; `changed`: something happened since the last event this browser saw. */
  | { kind: "ready"; changed: boolean }
  /** Too much was missed: everything on the screen is read again. */
  | { kind: "reset" }
  /** The token ended, so the stream did. */
  | { kind: "expired" };

const text = (value: JsonValue | undefined): string | null => (typeof value === "string" ? value : null);

/** One event of the stream; null for anything this admin doesn't know. */
export function parseHint(name: string, data: string): LiveHint | null {
  let o: unknown;
  try {
    o = JSON.parse(data);
  } catch {
    return null;
  }
  if (typeof o !== "object" || o === null || Array.isArray(o)) return null;
  const body = o as { [key: string]: JsonValue };
  const at = { locale: text(body["locale"]), changeset: text(body["changeset"]) };
  const entry = text(body["entry"]);
  switch (name) {
    case "ready":
      return { kind: "ready", changed: body["changed"] === true };
    case "change": {
      const type = text(body["type"]);
      const fields = body["fields"];
      return type === null ? null : { kind: "change", type, entry, ...at, fields: Array.isArray(fields) ? fields.filter((f): f is string => typeof f === "string") : [] };
    }
    case "presence":
    case "claim":
      return entry === null ? null : { kind: name, entry, ...at, field: text(body["field"]) };
    case "reset":
      return { kind: "reset" };
    case "expired":
      return { kind: "expired" };
    default:
      return null;
  }
}
