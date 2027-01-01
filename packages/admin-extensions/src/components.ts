// The public props and types of the admin components an extension's section draws with (ADR 0047,
// docs/spec/13-admin.md#extensions). The admin's runtime supplies their implementations and wraps its own components;
// the contract names nothing from TanStack Router, React Aria or React Query.
import type { AuthoringCallOptions, AuthoringClient, AuthoringInput, AuthoringOperationName, AuthoringResult } from "@aronia-cms/client/authoring";
import type { ReactNode } from "react";

/** One of the admin's icons, by name. */
export type AdminIconName =
  | "home"
  | "changesets"
  | "settings"
  | "chart"
  | "inbox"
  | "content"
  | "folder"
  | "pencil"
  | "trash"
  | "restore"
  | "menu"
  | "filter"
  | "close"
  | "chevronDown"
  | "chevronUp"
  | "chevronRight"
  | "arrowLeft"
  | "arrowRight"
  | "check"
  | "plus"
  | "copy"
  | "more"
  | "history"
  | "arrowUp"
  | "arrowDown"
  | "upload"
  | "alert"
  | "review"
  | "clock"
  | "agent"
  | "mine"
  | "system"
  | "play"
  | "bolt"
  | "people"
  | "signOut"
  | "globe"
  | "key"
  | "link"
  | "site"
  | "preview"
  | "external"
  | "reload"
  | "desktop"
  | "tablet"
  | "phone"
  | "collapse"
  | "expand"
  | "info"
  | "image"
  | "search"
  | "grid"
  | "list"
  | "video"
  | "audio"
  | "file"
  | "focus"
  | "lock"
  | "point"
  | "swap"
  | "spark";

/** The signed-in person as an actor, as `access.mine` reports them. */
export type AdminActor = AuthoringResult<"access.mine">["actor"];

/** An actor as `useActorName` names it: its kind, id, client and display name when known. */
export interface ActorLike {
  kind?: string | undefined;
  id: string;
  client?: string | null | undefined;
  name?: string | null | undefined;
}

/** A badge's tone: neutral, accent, changeset (where edits go), success, warning or danger. */
export type BadgeTone = "neutral" | "accent" | "changeset" | "success" | "warning" | "danger";

/** The props of the admin's badge. */
export interface BadgeProps {
  tone?: BadgeTone | undefined;
  children: ReactNode;
  /** The test id of the badge. */
  testId?: string | undefined;
}

/** The props of the admin's text area. */
export interface TextAreaFieldProps {
  label: string;
  value: string;
  onChange: (value: string) => void;
  description?: string | undefined;
  /** Marks the field invalid and says why. */
  errorMessage?: string | undefined;
  /** Marks the field invalid without drawing a message of its own. */
  isInvalid?: boolean | undefined;
  isRequired?: boolean | undefined;
  isDisabled?: boolean | undefined;
  maxLength?: number | undefined;
  rows?: number | undefined;
  /** Takes the keyboard when it appears. */
  autoFocus?: boolean | undefined;
}

/** The props of the admin's quiet loading line. */
export interface LoadingProps {
  /** What is loading, in the admin's language. */
  label: string;
}

/** The props of a problem drawn as the admin draws it. */
export interface ProblemNoticeProps {
  /** What failed: an AroniaError from the Authoring API, or any thrown value. */
  error: unknown;
  /** What to do about it, under the problem's words. */
  children?: ReactNode;
}

/** One step before a page in the bar, named in words. */
export interface DocumentCrumb {
  label: string;
  /** The rest of the address inside the extension's section, when a step is a link. */
  path?: readonly string[] | undefined;
  /** The search parameters of that address. */
  search?: Readonly<Record<string, string>> | undefined;
}

/** The props of a document page: its heading, its place in the bar, its main action and what it shows. */
export interface DocumentPageProps {
  /** The page's one heading, and its last step in the bar. */
  title: string;
  /** The steps before the page in the bar. */
  trail?: readonly DocumentCrumb[] | undefined;
  /** What the page is about, under its heading: text, or a few words with a Badge. */
  description?: ReactNode;
  /** What the thing is now, beside its name (a Badge). */
  badge?: ReactNode;
  /** Beside the heading: what is quieter than the main action. */
  tools?: ReactNode;
  /** The page's one main action (a primary Button), in the bar. */
  mainAction?: ReactNode;
  children?: ReactNode;
}

/** The props of a part of a document in a card, under its own heading. */
export interface DocumentPartProps {
  /** The id of its heading, when something points at it. */
  id?: string | undefined;
  title: ReactNode;
  /** What the part is about, under its heading. */
  description?: ReactNode;
  /** What the part's thing is now, beside its name (a Badge). */
  badge?: ReactNode;
  /** What can be done with this part alone, at the end of its heading's row. */
  tools?: ReactNode;
  /** Without a card around it: what it holds has one (a table). */
  bare?: boolean | undefined;
  children: ReactNode;
}

/** The props of what a page says when it has nothing to show. */
export interface EmptyDocumentProps {
  icon: AdminIconName;
  title: string;
  children?: ReactNode;
}

/** One tab of a section's page. Its `path` and `search` are inside the extension's own section. */
export interface SectionTab {
  label: string;
  path?: readonly string[] | undefined;
  search?: Readonly<Record<string, string>> | undefined;
  /** A number beside the label, zero included, or null for none. */
  count?: number | null | undefined;
  /** Whether this is the page shown now. */
  current?: boolean | undefined;
  /** The test id of the tab. Its count has the same with `-count` after it. */
  testId?: string | undefined;
}

/** What the link adapter of `SectionTabs` receives for one tab. */
export interface SectionTabLinkProps {
  path: readonly string[];
  search: Readonly<Record<string, string>>;
  current: boolean;
  testId?: string | undefined;
  children?: ReactNode;
}

/** The props of a section's tabs, with a link adapter into the extension's own section. */
export interface SectionTabsProps {
  /** The tabs' accessible label. */
  label: string;
  tabs: readonly SectionTab[];
  /** Draws a tab as a link inside the extension's section (the admin's `SectionLink`). */
  link: (props: SectionTabLinkProps) => ReactNode;
}

/** One message a toast shows, with an action and a link at most. */
export interface ToastMessage {
  /** Another for each message, so the same words said again are announced again. */
  id: number;
  text: string;
  action?: { label: string; run: () => void } | undefined;
  link?: { label: string; href: string } | undefined;
}

/** The props of the admin's toast. While a Drawer is open it is drawn in that, wherever the section draws it. */
export interface ToastProps {
  /** What to say, or null for nothing. Draw the Toast before there is something, so it is heard as it comes. */
  message: ToastMessage | null;
  onClose: () => void;
}

/** What a Dialog and a Drawer share. Both are open while they are mounted. */
interface OverlayProps {
  children?: ReactNode;
  /** Called when Escape, a press outside or a Drawer's own close button dismisses it. Stop drawing it then. */
  onClose: () => void;
  /** False while something runs that must not be left: nothing but the extension closes it (default true). */
  isDismissable?: boolean | undefined;
  testId?: string | undefined;
}

/** The props of the admin's dialog. */
export interface DialogProps extends OverlayProps {
  title: string;
  /** The buttons at its foot, in sight while the rest scrolls: the way out first, the main one last. */
  actions?: ReactNode;
  /** `alertdialog` for a question that must be answered, such as before something is deleted. */
  role?: "dialog" | "alertdialog" | undefined;
}

/** A drawer with the admin's own heading, close button and foot. */
interface TitledDrawerProps extends OverlayProps {
  title: string;
  /** A line under the title. */
  description?: ReactNode;
  /** The buttons at its foot, in sight while the rest scrolls: the way out first, the main one last. */
  actions?: ReactNode;
  labelledBy?: undefined;
}

/** A drawer around content that has its heading, close button and padding itself, as a panel that also stands on the page does. */
interface BareDrawerProps extends OverlayProps {
  /** The id of the heading in the content. */
  labelledBy: string;
  title?: undefined;
  description?: undefined;
  actions?: undefined;
}

/** The props of the admin's drawer: a `title`, or `labelledBy` for content with a heading of its own. */
export type DrawerProps = TitledDrawerProps | BareDrawerProps;

/** The props of a site's name with its mark. */
export interface SiteNameProps {
  /** The site's id, or null for none. */
  site: string | null;
}

/** The props of the admin's icon. */
export interface IconProps {
  name: AdminIconName;
}

/** Formatting in the admin's UI language. */
export interface Formats {
  /** A date and time, medium length ("5 Dec 2026, 14:30"), or a dash for none. */
  dateTime(value: string | Date | null | undefined): string;
  /** How long ago or until ("3 minutes ago", "in 2 days"). */
  relative(value: string | Date, now?: number): string;
  /** A day alone, in UTC: short in tables, long in a sentence. */
  day(value: string | Date, style?: "short" | "long"): string;
  /** A number in the admin's language. */
  number(value: number): string;
  /** A language's name in the admin's language ("Norwegian Bokmål" for `nb`). */
  languageName(code: string): string;
}

/** A dry run's result and the confirm token it issued (null when the call needs no confirmation). */
export interface DryRun<T> {
  result: T;
  /** The Aronia-Confirm-Token header a dry run returned, when it did. */
  token: string | null;
}

export type { AuthoringCallOptions, AuthoringClient, AuthoringInput, AuthoringOperationName, AuthoringResult };
