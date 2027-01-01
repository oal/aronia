import { readAssistantConfig, type AssistantConfig } from "./assistant/wire.js";
import { BUNDLED_LANGUAGES, isUiLanguage, type UiLanguage } from "./i18n/i18n.js";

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
    };
  } catch {
    return { languages: BUNDLED_LANGUAGES, assistant: null, live: true, thumbnails: [] };
  }
}
