// The admin's sections, for the panel and the command palette.
import { showsPeople, showsStatistics, showsSystem, type Access } from "../app.js";
import type { PlainKey } from "../i18n/types.js";
import type { IconName } from "./icons.js";

export type SectionPath = "/" | "/content" | "/assets" | "/changesets" | "/statistics" | "/people" | "/system" | "/settings";

/**
 * Where the panel has a section: a link in its Site tab, its Today tab, its foot, or the person's menu in the foot. Those of
 * the `site` itself (content and media) have places of their own in the Site tab (SiteTab.tsx).
 */
export type SectionPlace = "site" | "siteLink" | "today" | "foot" | "person";

export interface Section {
  to: SectionPath;
  label: PlainKey;
  icon: IconName;
  exact: boolean;
  place: SectionPlace;
  shows?: (access: Access | undefined) => boolean;
}

/**
 * The admin's sections; People only for those who manage users, System for those who hold webhooks.manage, jobs.run or
 * handlers.manage, Statistics on a host with the module (`shows`, a hint from access.mine).
 */
export const SECTIONS: readonly Section[] = [
  { to: "/", label: "nav.home", icon: "home", exact: true, place: "today" },
  { to: "/content", label: "nav.content", icon: "content", exact: false, place: "site" },
  { to: "/assets", label: "nav.assets", icon: "image", exact: false, place: "site" },
  { to: "/changesets", label: "nav.changesets", icon: "changesets", exact: false, place: "siteLink" },
  { to: "/statistics", label: "nav.statistics", icon: "chart", exact: false, place: "foot", shows: showsStatistics },
  { to: "/people", label: "nav.people", icon: "people", exact: false, place: "foot", shows: showsPeople },
  { to: "/system", label: "nav.system", icon: "system", exact: false, place: "foot", shows: showsSystem },
  { to: "/settings", label: "nav.settings", icon: "settings", exact: false, place: "person" },
];
