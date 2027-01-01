// The runtime behind `@aronia-cms/admin-extensions` (ADR 0047): the extension API the admin's import map points to.
// Extensions share the admin's React instance and contexts, so their hooks read this admin's language, messages and
// Authoring API client, and their components are the admin's own.
import type { AuthoringClient } from "@aronia-cms/client/authoring";
import { useCallback, type ReactNode } from "react";
import type {
  AdminExtension,
  ButtonProps,
  CheckboxFieldProps,
  FieldProblemsProps,
  MessageCatalogs,
  NoticeProps,
  SelectFieldProps,
  TextInputFieldProps,
  TimeFieldProps,
  Translate,
} from "@aronia-cms/admin-extensions";
import { useApp } from "../app.js";
import { TimeField as AdminTimeField } from "../components/TimeField.js";
import { Button as AdminButton, CheckboxField as AdminCheckboxField, Notice as AdminNotice, SelectField as AdminSelectField, TextInputField as AdminTextInputField } from "../components/ui.js";
import { FieldProblems as AdminFieldProblems } from "../editor/FieldProblems.js";
import { useI18n } from "../i18n/i18n.js";

/** The version of the admin extension API this admin provides. */
export const ADMIN_EXTENSIONS_API_VERSION = 1 as const;

export type AdminExtensionsApiVersion = typeof ADMIN_EXTENSIONS_API_VERSION;

/** Names an extension's default export; the admin checks its shape when it loads. */
export function defineExtension<const E extends AdminExtension>(extension: E): E {
  return extension;
}

/** The UI language's code, such as `en` or `nb`. */
export function useAdminLanguage(): string {
  return useI18n().lang;
}

/** The signed-in person's Authoring API client. */
export function useAuthoring(): AuthoringClient {
  return useApp().api;
}

/**
 * The text for a message key: the current language's text, else English, with `{name}` placeholders filled. Numbers are
 * written in the UI language.
 */
function translateMessage(messages: MessageCatalogs, language: string, key: string, params?: Readonly<Record<string, string | number>>): string {
  const catalog = messages[language];
  const english = messages["en"];
  const template = catalog?.[key] ?? english?.[key] ?? key;
  if (params === undefined) return template;
  const numbers = new Intl.NumberFormat(language);
  return template.replace(/\{(\w+)\}/g, (whole, name: string) => {
    const value = params[name];
    if (value === undefined) return whole;
    return typeof value === "number" ? numbers.format(value) : value;
  });
}

/** The extension's own texts, in the admin's language, with English where a language has no text. */
export function useMessages<const M extends MessageCatalogs>(messages: M): Translate<M> {
  const language = useAdminLanguage();
  const translate = useCallback(
    (key: string, params?: Readonly<Record<string, string | number>>) => translateMessage(messages, language, key, params),
    [messages, language],
  );
  return translate as Translate<M>;
}

/** The admin's button. */
export function Button({ children, variant, size, isDisabled, isPending, type, onPress, id, ...rest }: ButtonProps): ReactNode {
  return (
    <AdminButton
      {...(variant !== undefined ? { variant } : {})}
      {...(size !== undefined ? { size } : {})}
      {...(isDisabled !== undefined ? { isDisabled } : {})}
      {...(isPending !== undefined ? { isPending } : {})}
      {...(type !== undefined ? { type } : {})}
      {...(onPress !== undefined ? { onPress } : {})}
      {...(id !== undefined ? { id } : {})}
      {...rest}
    >
      {children}
    </AdminButton>
  );
}

/** The admin's one-line text input. */
export function TextInputField(props: TextInputFieldProps): ReactNode {
  return <AdminTextInputField {...props} />;
}

/** The admin's time of day, written the way the admin's language writes it. */
export function TimeField(props: TimeFieldProps): ReactNode {
  return <AdminTimeField {...props} />;
}

/** The admin's select. */
export function SelectField<T extends string = string>(props: SelectFieldProps<T>): ReactNode {
  return <AdminSelectField {...props} />;
}

/** The admin's checkbox. */
export function CheckboxField(props: CheckboxFieldProps): ReactNode {
  return <AdminCheckboxField {...props} />;
}

/** The core's problems, drawn as the admin draws them under a field. Nothing when there are none. */
export function FieldProblems(props: FieldProblemsProps): ReactNode {
  return <AdminFieldProblems {...props} />;
}

/** The admin's notice. */
export function Notice(props: NoticeProps): ReactNode {
  return <AdminNotice {...props} />;
}

// Sections: the public section runtime (packages/admin/src/extensions/sections/runtime.tsx).
export { EntryLink, SectionLink, useLeaveQuestion, useSectionNavigate } from "./sections/runtime.js";
