// The admin's sections, for the panel, Find and the bar's trail. The admin's own are fixed; an admin extension's
// section (ADR 0047) is added from the host's config at the panel's foot, before Statistics, in registration order,
// when the person has one of its operations.
import { useMemo } from "react";
import { showsForms, showsPeople, showsStatistics, showsSystem, useAccess, useApp, type Access } from "../app.js";
import type { AdminExtensionConfig, AdminSectionConfig } from "../config.js";
import { useI18n } from "../i18n/i18n.js";
import { ICON_NAMES, type IconName } from "./icons.js";

/** The admin's own section addresses (built in). Extension sections are at `/{extension}`. */
export type SectionPath = "/content" | "/assets" | "/changesets" | "/forms" | "/statistics" | "/people" | "/system" | "/settings";

/**
 * Where the panel has a section: its foot, or the person's menu in the foot. Those of the `site` itself (content
 * and media) have places of their own in the Site tab (SiteTab.tsx), and changesets in Today (Today.tsx).
 */
export type SectionPlace = "site" | "today" | "foot" | "person";

export interface Section {
  /** The section's address under /admin, without a trailing slash. */
  to: string;
  /** Its name in the UI language, already translated. */
  label: string;
  icon: IconName;
  exact: boolean;
  place: SectionPlace;
  shows?: (access: Access | undefined) => boolean;
  /** The name of the admin extension whose section this is, when it is one. */
  extension?: string;
}

/**
 * The admin's own top-level addresses, which no extension's section may take. The host refuses a registered
 * extension with one of these names; tests/fixtures/admin-sections/addresses.json keeps both lists together.
 */
export const ADMIN_OWN_ADDRESSES: readonly string[] = ["assets", "changesets", "content", "entries", "forms", "people", "preview", "schema", "settings", "static", "statistics", "system"];

/** The title of a section in a UI language, with English when it has no text for that language. */
export function sectionTitle(section: AdminSectionConfig, language: string, fallback: string): string {
  return section.titles[language] ?? section.titles["en"] ?? fallback;
}

/** Whether the person has any of the operations that show the section. */
export function sectionShown(section: AdminSectionConfig, access: Access | undefined): boolean {
  return access !== undefined && section.operations.some((operation) => access.operations.includes(operation));
}

function iconOf(name: string): IconName {
  return (ICON_NAMES as readonly string[]).includes(name) ? (name as IconName) : "inbox";
}

/** The sections of the admin's registered extensions, in the order they were registered. */
export function extensionSections(extensions: readonly AdminExtensionConfig[], language: string): Section[] {
  return extensions.flatMap((extension): Section[] => {
    const section = extension.section;
    if (section === undefined) return [];
    return [{
      to: `/${extension.name}`,
      label: sectionTitle(section, language, extension.name),
      icon: iconOf(section.icon),
      exact: false,
      place: "foot",
      shows: (access) => sectionShown(section, access),
      extension: extension.name,
    }];
  });
}

function allSections(t: ReturnType<typeof useI18n>["t"], extensions: readonly AdminExtensionConfig[], language: string): Section[] {
  return [
    { to: "/content", label: t("nav.content"), icon: "content", exact: false, place: "site" },
    { to: "/assets", label: t("nav.assets"), icon: "image", exact: false, place: "site" },
    { to: "/changesets", label: t("nav.changesets"), icon: "changesets", exact: false, place: "today" },
    { to: "/forms", label: t("nav.forms"), icon: "inbox", exact: false, place: "foot", shows: showsForms },
    ...extensionSections(extensions, language),
    { to: "/statistics", label: t("nav.statistics"), icon: "chart", exact: false, place: "foot", shows: showsStatistics },
    { to: "/people", label: t("nav.people"), icon: "people", exact: false, place: "foot", shows: showsPeople },
    { to: "/system", label: t("nav.system"), icon: "system", exact: false, place: "foot", shows: showsSystem },
    { to: "/settings", label: t("nav.settings"), icon: "settings", exact: false, place: "person" },
  ];
}

/**
 * The admin's sections for this person, in order: the admin's own, with each registered extension's section at the
 * foot before Statistics, and only those whose operations the person has (from access.mine).
 */
export function useSections(): readonly Section[] {
  const { config } = useApp();
  const access = useAccess();
  const { t, lang } = useI18n();
  return useMemo(
    () => allSections(t, config.extensions, lang).filter((section) => section.shows?.(access.data) ?? true),
    [t, config.extensions, lang, access.data],
  );
}
