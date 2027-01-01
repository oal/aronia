import { readAssistantConfig, type AssistantConfig } from "./assistant/wire.js";
import { BUNDLED_LANGUAGES, isUiLanguage, type UiLanguage } from "./i18n/i18n.js";

/** The section an admin extension adds (ADR 0047, docs/spec/13-admin.md#extensions): its titles by UI language, icon and operations. */
export interface AdminSectionConfig {
  /** Its title in each UI language the host has a text for; English is always there. */
  readonly titles: Readonly<Record<string, string>>;
  /** The admin's icon, by name. */
  readonly icon: string;
  /** The operations that show it: any one of them in access.mine shows the section. */
  readonly operations: readonly string[];
}

/**
 * An admin extension the host registered (ADR 0047): its API version, where its built files are, the
 * editors and section it adds. Known before any of its code loads.
 */
export interface AdminExtensionConfig {
  readonly name: string;
  /** The extension API version it was built for; the admin uses only its own. */
  readonly api: number;
  /** The address its files are served under, ending with `/`. */
  readonly base: string;
  /** The entry script's file name under `base`. */
  readonly script: string;
  /** Its stylesheet file names under `base`. */
  readonly styles: readonly string[];
  /** The field editor names it exports. */
  readonly editors: readonly string[];
  /** The section it adds, if it has one. */
  readonly section?: AdminSectionConfig;
}

/** What the host tells the page when it serves it (a meta tag, so the page needs no inline script). Each site's preview address is sites.list's. */
export interface AdminConfig {
  /** The UI languages the host ships (the core's UiLanguages) that this bundle has a catalog for; English first when there. */
  languages: readonly UiLanguage[];
  /** The admin assistant (M22) when the host has it on: its models and whether a budget applies; else null. */
  assistant: AssistantConfig | null;
  /** Presence and the live stream are on (Aronia:Live:Enabled); field claims still work when false. */
  live: boolean;
  /** The media types besides images that uploads.file gives a thumbnail of (the host's thumbnailer); none without one. */
  thumbnails: readonly string[];
  /** Admin extensions the host registered, by name; none when absent. */
  extensions: readonly AdminExtensionConfig[];
}

const nonEmptyStrings = (value: unknown): string[] =>
  Array.isArray(value) ? value.filter((item): item is string => typeof item === "string" && item.length > 0) : [];

/** Reads a section from the config; a malformed one leaves the extension's editors alone and adds no section. */
export function readSection(raw: unknown): AdminSectionConfig | undefined {
  if (typeof raw !== "object" || raw === null || Array.isArray(raw)) return undefined;
  const o = raw as Record<string, unknown>;
  const icon = o["icon"];
  if (typeof icon !== "string" || icon.length === 0) return undefined;
  const operations = nonEmptyStrings(o["operations"]);
  if (operations.length === 0) return undefined;
  const rawTitles = o["titles"];
  if (typeof rawTitles !== "object" || rawTitles === null || Array.isArray(rawTitles)) return undefined;
  const titles = Object.fromEntries(
    Object.entries(rawTitles as Record<string, unknown>).filter((entry): entry is [string, string] => typeof entry[1] === "string" && entry[1].length > 0),
  );
  if (Object.keys(titles).length === 0) return undefined;
  return { titles, icon, operations };
}

/** Reads `aronia-config`'s `extensions` object; a malformed entry is left out, as it is for the rest of the config. */
export function readExtensions(raw: unknown): AdminExtensionConfig[] {
  if (typeof raw !== "object" || raw === null || Array.isArray(raw)) return [];
  return Object.entries(raw as Record<string, unknown>).flatMap(([name, value]): AdminExtensionConfig[] => {
    if (typeof value !== "object" || value === null || Array.isArray(value)) return [];
    const o = value as Record<string, unknown>;
    const api = o["api"];
    const base = o["base"];
    const script = o["script"];
    if (typeof api !== "number" || !Number.isInteger(api) || api < 1) return [];
    if (typeof base !== "string" || !base.startsWith("/") || !base.endsWith("/")) return [];
    if (typeof script !== "string" || script.length === 0) return [];
    const section = readSection(o["section"]);
    return [{
      name,
      api,
      base,
      script,
      styles: nonEmptyStrings(o["styles"]),
      editors: nonEmptyStrings(o["editors"]),
      ...(section === undefined ? {} : { section }),
    }];
  });
}

/** The languages both the host and this bundle have; every bundled one when the host names none (the Vite dev server). */
export function shippedLanguages(fromHost: unknown): readonly UiLanguage[] {
  if (!Array.isArray(fromHost)) return BUNDLED_LANGUAGES;
  const both = fromHost.filter(isUiLanguage);
  return both.length > 0 ? [...new Set(both)] : ["en"];
}

export function readConfig(doc: Document = document): AdminConfig {
  const content = doc.querySelector('meta[name="aronia-config"]')?.getAttribute("content") ?? "{}";
  try {
    const parsed: unknown = JSON.parse(content);
    const o = typeof parsed === "object" && parsed !== null ? (parsed as Record<string, unknown>) : {};
    return {
      languages: shippedLanguages(o["languages"]),
      assistant: readAssistantConfig(o["assistant"]),
      live: o["live"] !== false,
      thumbnails: Array.isArray(o["thumbnails"]) ? o["thumbnails"].filter((type) => typeof type === "string") : [],
      extensions: readExtensions(o["extensions"]),
    };
  } catch {
    return { languages: BUNDLED_LANGUAGES, assistant: null, live: true, thumbnails: [], extensions: [] };
  }
}
