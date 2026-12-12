// The admin's sections, for the navigation and the command palette.
import { showsPeople, showsSystem, type Access } from "../app.js";
import type { PlainKey } from "../i18n/types.js";
import type { IconName } from "./icons.js";

export type SectionPath = "/" | "/content" | "/assets" | "/changesets" | "/people" | "/system" | "/settings";

/**
 * The admin's sections; People only for those who manage users, System for those who hold webhooks.manage, jobs.run or
 * handlers.manage (`shows`, a hint from access.mine). `phone`:
 * a tab in the phone's tab bar (the others are under More there).
 */
export const SECTIONS: readonly { to: SectionPath; label: PlainKey; icon: IconName; exact: boolean; phone: boolean; shows?: (access: Access | undefined) => boolean }[] = [
  { to: "/", label: "nav.home", icon: "home", exact: true, phone: true },
  { to: "/content", label: "nav.content", icon: "content", exact: false, phone: true },
  { to: "/assets", label: "nav.assets", icon: "image", exact: false, phone: true },
  { to: "/changesets", label: "nav.changesets", icon: "changesets", exact: false, phone: true },
  { to: "/people", label: "nav.people", icon: "people", exact: false, phone: false, shows: showsPeople },
  { to: "/system", label: "nav.system", icon: "system", exact: false, phone: false, shows: showsSystem },
  { to: "/settings", label: "nav.settings", icon: "settings", exact: false, phone: false },
];
