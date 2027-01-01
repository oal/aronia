// The public types of an admin extension (ADR 0047, docs/spec/13-admin.md#extensions). The admin's runtime
// supplies their implementations; outside the admin, using one throws a clear error.
import type { JsonValue } from "@aronia-cms/client";
import type { AuthoringClient } from "@aronia-cms/client/authoring";
import type { ComponentType, ReactNode } from "react";
import type { AdminIconName } from "./components.js";
import type { ButtonSize, ButtonVariant, ExtensionSection } from "./sections.js";

/** One of the core's messages about the field, placed relative to it. */
export interface EditorProblem {
  /** Path relative to the field: `""` for the field itself, `"title"` inside an object, `"days[k:mon].open"` inside a list. */
  readonly path: string;
  /** The core's problem code, such as `fieldInvalid` or `requiredMissing`. */
  readonly code: string;
  /** The message to show, in the admin's language. */
  readonly message: string;
}

/** The small, read-only description of the field an editor gets. */
export interface EditorField {
  readonly key: string;
  readonly kind: string;
  readonly required: boolean;
}

/** What the admin gives an extension's field editor. */
export interface EditorProps<V = JsonValue> {
  /** The id the editor's control should carry. */
  id: string;
  /** The field's label in the admin's language. */
  label: string;
  /** The ids of the description, hints and problems that describe the control. */
  describedBy: string | undefined;
  /**
   * The field's value, or null where it has none (never undefined). A field with a default gives its default while
   * it has no value, also after it was cleared.
   */
  value: V | null;
  /**
   * Gives back the field's whole value. Null clears the field; one that can't be empty goes back to having no value,
   * and so to its default. The form writes, saves, claims and undoes it.
   */
  onChange: (value: V | null) => void;
  readOnly: boolean;
  /** The core has a problem with the field or with something inside it. */
  invalid: boolean;
  /** The hint to show while the field is empty, or null for none. */
  placeholder: string | null;
  /** The core's messages at the field and inside it, each with its path relative to the field. */
  problems: readonly EditorProblem[];
  /** The field's key, kind and whether it is required. */
  field: EditorField;
}

/** One editor an extension exports under a name. */
export interface ExtensionEditor<V = JsonValue> {
  component: ComponentType<EditorProps<V>>;
  /** How it is labelled: `input` (one control, the label points at `id`) or `group` (several controls, labelled as a group). */
  labelling?: "input" | "group";
}

/** The default export of an extension's entry module. */
export interface AdminExtension {
  /**
   * Field editors by name; a field's `editor` names `{extension}/{editor}`. Each editor may take its own value type
   * (`EditorProps<Week>`), so the map holds editors of any value.
   */
  // eslint-disable-next-line @typescript-eslint/no-explicit-any -- each editor has its own value type
  editors?: Readonly<Record<string, ExtensionEditor<any>>>;
  /** The section the extension adds, if it has one. */
  section?: ExtensionSection;
}

// eslint-disable-next-line @typescript-eslint/no-explicit-any -- each editor has its own value type
export type ExtensionComponent = ComponentType<EditorProps<any>>;

/** A message's plural forms, chosen by `Intl.PluralRules`; `other` is required. */
export interface Plural {
  readonly zero?: string;
  readonly one?: string;
  readonly two?: string;
  readonly few?: string;
  readonly many?: string;
  readonly other: string;
}

/** A message: plain text, or its plural forms. */
export type Message = string | Plural;

/** Text catalogs by language code, as `useMessages` takes them. */
export type MessageCatalogs = Readonly<Record<string, Readonly<Record<string, Message>>>>;

type EnglishOf<M extends MessageCatalogs> = "en" extends keyof M ? M["en"] : M[keyof M];

/** A message key: the English catalog's keys when there is one, else every key the catalogs share. */
export type MessageKeyOf<M extends MessageCatalogs> = keyof EnglishOf<M> & string;

type TemplateOf<M extends MessageCatalogs, K extends MessageKeyOf<M>> = EnglishOf<M>[K];

type FormsOf<T> = T extends Plural ? T[keyof T] : T;

type PlaceholdersIn<S> = S extends `${string}{${infer Name}}${infer Rest}` ? Name | PlaceholdersIn<Rest> : never;

type MessagePlaceholders<T> = PlaceholdersIn<Extract<FormsOf<T>, string>> | (T extends Plural ? "count" : never);

type PlaceholderValue<P> = P extends "count" ? number : string | number;

/** What `t` takes after a key: nothing without placeholders, else one value for each (`count` is a number for a plural). */
export type Translate<M extends MessageCatalogs> = <K extends MessageKeyOf<M>>(
  key: K,
  ...args: [MessagePlaceholders<TemplateOf<M, K>>] extends [never]
    ? []
    : [params: { readonly [P in MessagePlaceholders<TemplateOf<M, K>>]: PlaceholderValue<P> }]
) => string;

interface ButtonPropsBase {
  children?: ReactNode | undefined;
  variant?: ButtonVariant | undefined;
  size?: ButtonSize | undefined;
  isDisabled?: boolean | undefined;
  isPending?: boolean | undefined;
  type?: "button" | "submit" | "reset" | undefined;
  onPress?: (() => void) | undefined;
  id?: string | undefined;
  /** An icon before the words, by name. */
  icon?: AdminIconName | undefined;
  /** The tooltip shown on hover or focus. It names a button that has only an icon and no `aria-label`. */
  tip?: string | undefined;
  /** The test id of the button. */
  testId?: string | undefined;
  "aria-label"?: string | undefined;
  "aria-describedby"?: string | undefined;
  /** The keys that do the same, such as `ArrowRight`. The extension listens for them itself. */
  "aria-keyshortcuts"?: string | undefined;
  /** For a button that opens something in place: whether it is open, and the id of what it opens. */
  "aria-expanded"?: boolean | undefined;
  "aria-controls"?: string | undefined;
}

/** The admin's button: an icon alone needs a tip or an accessible name. */
export type ButtonProps = ButtonPropsBase &
  (
    | { icon?: undefined }
    | { children: NonNullable<ReactNode> }
    | { tip: string }
    | { "aria-label": string }
  );

export interface TextInputFieldProps {
  label: string;
  value: string;
  onChange: (value: string) => void;
  placeholder?: string | undefined;
  maxLength?: number | undefined;
  description?: string | undefined;
  errorMessage?: string | undefined;
  isDisabled?: boolean | undefined;
  autoFocus?: boolean | undefined;
  /** The id of the control, for the row's label to point at. */
  id?: string | undefined;
  /** Keeps the label for screen readers only. */
  hideLabel?: boolean | undefined;
  /** The ids of what describes it, such as its problems. */
  describedBy?: string | undefined;
  isReadOnly?: boolean | undefined;
  isInvalid?: boolean | undefined;
}

export interface SelectOption<T extends string = string> {
  id: T;
  label: string;
}

export interface SelectFieldProps<T extends string = string> {
  label: string;
  value: T;
  onChange: (value: T) => void;
  options: readonly SelectOption<T>[];
  isDisabled?: boolean | undefined;
  /** Keeps the label for screen readers only. */
  hideLabel?: boolean | undefined;
  /** The id of the control, for the row's label to point at. */
  id?: string | undefined;
  /** The ids of what describes it, such as its problems. */
  describedBy?: string | undefined;
  isReadOnly?: boolean | undefined;
  isInvalid?: boolean | undefined;
}

export interface TimeFieldProps {
  label: string;
  /** The time as the core stores it, such as `09:00:00`, or null for none. */
  value: string | null;
  /** Gets a whole time, or null once it is cleared. A time half filled in is never given. */
  onChange: (value: string | null) => void;
  /** The id of the control, for the row's label to point at. */
  id?: string | undefined;
  /** Keeps the label for screen readers only. */
  hideLabel?: boolean | undefined;
  isDisabled?: boolean | undefined;
  isReadOnly?: boolean | undefined;
  isInvalid?: boolean | undefined;
  /** The ids of what describes it, such as its problems. */
  describedBy?: string | undefined;
}

export interface FieldProblemsProps {
  /** The id a control's `describedBy` names. */
  id?: string;
  problems: readonly EditorProblem[];
}

export interface CheckboxFieldProps {
  isSelected: boolean;
  onChange: (value: boolean) => void;
  children: ReactNode;
  isDisabled?: boolean;
  describedBy?: string;
}

export interface NoticeProps {
  tone: "success" | "warning" | "danger" | "info";
  title?: ReactNode | undefined;
  children?: ReactNode | undefined;
  role?: "alert" | "status" | undefined;
  /** The test id of the notice. */
  testId?: string | undefined;
  /** Why the notice is shown, when its reason is of use to the reader (such as a failed email's reason). */
  reason?: string | undefined;
}

export type { AuthoringClient };

// Sections: the section an extension adds, its props, links and leave question.
export type { EntryLinkProps, ExtensionSection, LeaveQuestionTexts, SectionLinkProps, SectionNavigate, SectionProps, SectionTarget } from "./sections.js";
