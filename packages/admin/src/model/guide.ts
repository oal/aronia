// The editor guide on the website, and its chapter for what is open in the admin (docs/spec/13-admin.md#help).
import type { PlainKey } from "../i18n/types.js";

/** The editor guide, which is in English. */
export const GUIDE = "https://getaronia.com/docs/editor-guide";

export interface Chapter {
  href: string;
  label: PlainKey;
}

const CHAPTERS: readonly (readonly [path: string, page: string, label: PlainKey])[] = [
  ["/entries", "/editor", "help.editing"],
  ["/preview", "/preview", "help.editing"],
  ["/content", "/content", "nav.content"],
  ["/assets", "/media", "nav.assets"],
  ["/changesets", "/review", "nav.changesets"],
  ["/statistics", "/statistics", "nav.statistics"],
  ["/people", "/people", "nav.people"],
  ["/system", "/system", "nav.system"],
  ["/settings", "#your-settings", "nav.settings"],
];

/** The chapter for the page at an address of the admin, or null where the guide has none (an extension's section). */
export function chapterFor(pathname: string): Chapter | null {
  const path = pathname.replace(/^\/admin(?=\/|$)/, "");
  const found = CHAPTERS.find(([at]) => path === at || path.startsWith(`${at}/`));
  return found ? { href: `${GUIDE}${found[1]}`, label: found[2] } : null;
}
