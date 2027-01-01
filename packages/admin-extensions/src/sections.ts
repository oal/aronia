// The section part of the public admin extension API (ADR 0047, docs/spec/13-admin.md#extensions): the section an
// extension's default export adds, what the admin gives its component, the links and the question before leaving.
import type { ComponentType, ReactNode } from "react";

/**
 * The admin's icons an extension's section may use (the short list the extension API offers, checked by the host at
 * startup). tests/fixtures/admin-sections/icons.json keeps this list, the host's and the admin's together.
 */
export const ADMIN_ICON_NAMES = [
  "home",
  "inbox",
  "folder",
  "pencil",
  "trash",
  "restore",
  "menu",
  "filter",
  "close",
  "chevronDown",
  "chevronUp",
  "chevronRight",
  "arrowLeft",
  "arrowRight",
  "check",
  "plus",
  "copy",
  "more",
  "history",
  "arrowUp",
  "arrowDown",
  "upload",
  "alert",
  "clock",
  "info",
  "search",
  "external",
  "reload",
  "link",
  "globe",
] as const;

/** One of the admin's icons, by name. */
export type AdminIconName = (typeof ADMIN_ICON_NAMES)[number];

/** A button's or button-like link's kind. */
export type ButtonVariant = "primary" | "secondary" | "danger" | "quiet";

/** A button's or button-like link's size. */
export type ButtonSize = "md" | "sm";

/** The props that make a link look and work like a button. */
export interface ButtonLikeLinkProps {
  /** When set, the link has the button look; without it, it is a plain link. */
  variant?: ButtonVariant | undefined;
  /** The button size when `variant` is set. */
  size?: ButtonSize | undefined;
  /** An icon before the words, by name. */
  icon?: AdminIconName | undefined;
  /** The tooltip shown on hover or focus. It names a link that has only an icon and no `aria-label`. */
  tip?: string | undefined;
}

/** A link with an icon needs words, a tip or an accessible name. */
export type NamedLink =
  | { icon?: undefined }
  | { children: NonNullable<ReactNode> }
  | { tip: string }
  | { "aria-label": string };

/** What the admin gives a section's page. */
export interface SectionProps {
  /** The rest of the address after the section's name, decoded: `["form-1", "spam"]`, or empty at its root. */
  path: readonly string[];
  /** The address's search parameters, as strings. */
  search: Readonly<Record<string, string>>;
}

/** A section an extension adds: one component draws all its pages. */
export interface ExtensionSection {
  component: ComponentType<SectionProps>;
}

/** Where a link inside the extension's section goes: path segments and search parameters. */
export interface SectionTarget {
  path?: readonly string[] | undefined;
  search?: Readonly<Record<string, string>> | undefined;
}

export type SectionLinkProps = SectionTarget &
  ButtonLikeLinkProps &
  NamedLink & {
    children?: ReactNode;
    className?: string | undefined;
    "aria-label"?: string | undefined;
    "aria-current"?: "page" | undefined;
    "data-testid"?: string | undefined;
  };

/** Goes to a path and search inside the extension's own section. */
export type SectionNavigate = (path: readonly string[], search?: Readonly<Record<string, string>>) => void;

/** A link to an entry's page in the admin. */
export type EntryLinkProps = ButtonLikeLinkProps &
  NamedLink & {
    /** The entry's id. */
    id: string;
    /** The language to open, when not the entry's own. */
    locale?: string | undefined;
    /** The changeset to open it in, when not the shared draft. */
    changeset?: string | undefined;
    children?: ReactNode;
    className?: string | undefined;
    "aria-label"?: string | undefined;
    "data-testid"?: string | undefined;
  };

/** The words of the question asked before unsaved work is left. */
export interface LeaveQuestionTexts {
  title: string;
  text: string;
  stay: string;
  leave: string;
}
