// What a person was doing in People when the core asked them to confirm it's them: kept in the tab while they are on the
// step-up page (../stepUp.ts), so the form is as they left it when they come back. Only what they typed or chose: no link,
// no confirm token.
import { keepIntent, takeKept } from "../model/intents.js";
import type { Grant } from "./Grants.js";

/** The invitation form as filled in. */
export interface InviteForm {
  email: string;
  name: string;
  roles: string[];
  grants: Grant[];
  language: string;
  delivery: "email" | "link";
}

/** The roles form as filled in: roles everywhere, and grants with limits. */
export interface RolesForm {
  roles: string[];
  grants: Grant[];
}

const USER_KINDS = ["resend", "recover", "enable", "delete"] as const;

export type PeopleIntent = ({ kind: "invite" } & InviteForm) | ({ kind: "roles"; user: string } & RolesForm) | { kind: (typeof USER_KINDS)[number]; user: string };

/** Keeps it as `owner`'s and returns its nonce. */
export function keepPeopleIntent(owner: string | null, intent: PeopleIntent, now?: number): string {
  return keepIntent("people", owner, intent, now).nonce;
}

const strings = (value: unknown): string[] => (Array.isArray(value) ? value.filter((v): v is string => typeof v === "string") : []);

function grantsOf(value: unknown): Grant[] {
  if (!Array.isArray(value)) return [];
  return (value as unknown[]).flatMap((item): Grant[] => {
    if (typeof item !== "object" || item === null) return [];
    const { role, site, subtree, types, locales, ownOnly } = item as { [name: string]: unknown };
    if (typeof role !== "string") return [];
    return [
      {
        role,
        ...(typeof site === "string" ? { site } : {}),
        ...(typeof subtree === "string" ? { subtree } : {}),
        ...(Array.isArray(types) ? { types: strings(types) } : {}),
        ...(Array.isArray(locales) ? { locales: strings(locales) } : {}),
        ...(ownOnly === true ? { ownOnly } : {}),
      },
    ];
  });
}

/** What the nonce names, if it is this tab's, `me`'s own and recent (at most once); else null. */
export function takePeopleIntent(me: string | null, nonce: string, now?: number): PeopleIntent | null {
  const kept = takeKept("people", me, nonce, now);
  if (kept === null) return null;
  const text = (name: string) => (typeof kept[name] === "string" ? kept[name] : "");
  const forms = { roles: strings(kept["roles"]), grants: grantsOf(kept["grants"]) };
  if (kept["kind"] === "invite") return { kind: "invite", email: text("email"), name: text("name"), ...forms, language: text("language"), delivery: kept["delivery"] === "link" ? "link" : "email" };
  const user = text("user");
  if (user === "") return null;
  if (kept["kind"] === "roles") return { kind: "roles", user, ...forms };
  const kind = USER_KINDS.find((k) => k === kept["kind"]);
  return kind === undefined ? null : { kind, user };
}
