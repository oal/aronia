// @aronia-cms/admin-extensions: the public API of admin extensions (ADR 0046,
// docs/spec/13-admin.md#extensions). The admin provides the runtime; outside the admin the imports give
// their types and using one throws a clear error.
import type { AuthoringClient } from "@aronia-cms/client/authoring";
import type { AdminExtension, ButtonProps, CheckboxFieldProps, MessageCatalogs, NoticeProps, SelectFieldProps, TextInputFieldProps, Translate } from "./types.js";

export { ADMIN_EXTENSIONS_API, ADMIN_EXTENSIONS_API_VERSION } from "./version.js";
export type { AdminExtensionsApiVersion } from "./version.js";
export type {
  AdminExtension,
  AuthoringClient,
  ButtonProps,
  CheckboxFieldProps,
  EditorField,
  EditorProblem,
  EditorProps,
  ExtensionComponent,
  ExtensionEditor,
  MessageCatalogs,
  MessageKeyOf,
  NoticeProps,
  SelectFieldProps,
  SelectOption,
  TextInputFieldProps,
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

/** The admin's select. */
export function SelectField(_props: SelectFieldProps): never {
  outside("SelectField");
}

/** The admin's checkbox. */
export function CheckboxField(_props: CheckboxFieldProps): never {
  outside("CheckboxField");
}

/** The admin's notice. */
export function Notice(_props: NoticeProps): never {
  outside("Notice");
}
