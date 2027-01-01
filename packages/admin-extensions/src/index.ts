// @aronia-cms/admin-extensions: the public API of admin extensions (ADR 0047,
// docs/spec/13-admin.md#extensions). The admin provides the runtime; outside the admin the imports give
// their types and using one throws a clear error.
import type { AuthoringClient } from "@aronia-cms/client/authoring";
import type { AdminExtension, ButtonProps, CheckboxFieldProps, EntryLinkProps, FieldProblemsProps, LeaveQuestionTexts, MessageCatalogs, NoticeProps, SectionLinkProps, SectionNavigate, SelectFieldProps, TextInputFieldProps, TimeFieldProps, Translate } from "./types.js";

export { ADMIN_EXTENSIONS_API_VERSION } from "./version.js";
export type { AdminExtensionsApiVersion } from "./version.js";
export type {
  AdminExtension,
  AdminIconName,
  AuthoringClient,
  ButtonProps,
  CheckboxFieldProps,
  EditorField,
  EditorProblem,
  EditorProps,
  EntryLinkProps,
  ExtensionComponent,
  ExtensionEditor,
  ExtensionSection,
  FieldProblemsProps,
  LeaveQuestionTexts,
  MessageCatalogs,
  MessageKeyOf,
  NoticeProps,
  SectionLinkProps,
  SectionNavigate,
  SectionProps,
  SectionTarget,
  SelectFieldProps,
  SelectOption,
  TextInputFieldProps,
  TimeFieldProps,
  Translate,
} from "./types.js";

const OUTSIDE =
  "@aronia-cms/admin-extensions can only be used inside the Aronia admin. " +
  "Its runtime, including React and the admin's components, is provided by the admin that loads the extension.";

function outside(what: string): never {
  throw new Error(`${what}: ${OUTSIDE}`);
}

/** Names an extension's default export so its shape is checked where it is written. */
export function defineExtension<const E extends AdminExtension>(extension: E): E {
  outside("defineExtension");
  return extension;
}

/** The UI language's code, such as `en` or `nb`. */
export function useAdminLanguage(): string {
  outside("useAdminLanguage");
}

/** The signed-in person's Authoring API client. */
export function useAuthoring(): AuthoringClient {
  outside("useAuthoring");
}

/** The extension's own texts, in the admin's language, with English where a language has no text. */
export function useMessages<const M extends MessageCatalogs>(messages: M): Translate<M> {
  outside("useMessages");
}

/** The admin's button. */
export function Button(_props: ButtonProps): never {
  outside("Button");
}

/** The admin's one-line text input. */
export function TextInputField(_props: TextInputFieldProps): never {
  outside("TextInputField");
}

/** The admin's time of day, written the way the admin's language writes it. */
export function TimeField(_props: TimeFieldProps): never {
  outside("TimeField");
}

/** The admin's select. */
export function SelectField<T extends string = string>(_props: SelectFieldProps<T>): never {
  outside("SelectField");
}

/** The admin's checkbox. */
export function CheckboxField(_props: CheckboxFieldProps): never {
  outside("CheckboxField");
}

/** The core's problems, drawn as the admin draws them under a field. Nothing when there are none. */
export function FieldProblems(_props: FieldProblemsProps): never {
  outside("FieldProblems");
}

/** The admin's notice. */
export function Notice(_props: NoticeProps): never {
  outside("Notice");
}

/** A link to a path and search inside the extension's own section. */
export function SectionLink(_props: SectionLinkProps): never {
  outside("SectionLink");
}

/** Goes to a path and search inside the extension's own section. */
export function useSectionNavigate(): SectionNavigate {
  outside("useSectionNavigate");
}

/** A link to an entry's page in the admin. */
export function EntryLink(_props: EntryLinkProps): never {
  outside("EntryLink");
}

/** Asks in the admin's dialog before unsaved work is left, and on closing the tab. */
export function useLeaveQuestion(_unsaved: boolean, _texts: LeaveQuestionTexts): void {
  outside("useLeaveQuestion");
}
