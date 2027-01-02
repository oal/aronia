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

/** A site the person reads, named as the site switcher names it. */
export interface SiteOption {
  readonly id: string;
  readonly label: string;
}

/** The site switcher's choice in this tab. */
export interface ChosenSite {
  /** False until the sites and the choice are known: read nothing until then. */
  readonly ready: boolean;
  /**
   * The one site to work in. Null under All sites, while not ready, when the chosen site isn't one the person reads, and
   * when there is no site. When this is null and `sites` is not empty, let the person choose one.
   */
  readonly site: string | null;
  /** All sites is chosen: let the person choose one, or show all. */
  readonly allSites: boolean;
  /** The sites the person reads, in the host's order. Empty while not ready. */
  readonly sites: readonly SiteOption[];
  /** Chooses a site for the whole admin in this tab. Call it from something the person did, never from an effect. */
  readonly choose: (site: string) => void;
}

/** Where the person's edits go in this tab: the shared draft, or a changeset. */
export interface WorkingIn {
  /** The changeset the tab works in, or null for the shared draft. For reading and for `EntryLink`, not for writing. */
  readonly changeset: string | null;
  /** The layer a write on this entry (null: a new one) would go to, by what was read last. For words, before the write. */
  readonly layerShown: (entry: string | null) => string | null;
  /**
   * The layer a write on this entry (null: a new one) goes to: a changeset's id, or null for the shared draft. Ask right
   * before each write. Rejects when the changeset can't be read: then write nothing and show the problem.
   */
  readonly layerFor: (entry: string | null) => Promise<string | null>;
}

/** `replace`: takes the place of the current address in the browser's history. */
export type SectionNavigate = (path: readonly string[], search?: Readonly<Record<string, string>>, options?: { replace?: boolean | undefined }) => void;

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
