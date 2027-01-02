// The runtime behind `@aronia-cms/admin-extensions` (ADR 0047): the extension API the admin's import map points to.
// Extensions share the admin's React instance and contexts, so their hooks read this admin's language, messages and
// Authoring API client, and their components are the admin's own.
import type { AuthoringClient } from "@aronia-cms/client/authoring";
import { useCallback, type ReactNode } from "react";
import { Tooltip, TooltipTrigger } from "react-aria-components";
import type {
  AdminExtension,
  ButtonProps,
  CheckboxFieldProps,
  FieldProblemsProps,
  Message,
  MessageCatalogs,
  NoticeProps,
  Plural,
  SelectFieldProps,
  TextInputFieldProps,
  TimeFieldProps,
  Translate,
} from "@aronia-cms/admin-extensions";
import { useApp } from "../app.js";
import type { IconName } from "../components/icons.js";
import { TimeField as AdminTimeField } from "../components/TimeField.js";
import { Button as AdminButton, CheckboxField as AdminCheckboxField, Notice as AdminNotice, SelectField as AdminSelectField, TextInputField as AdminTextInputField } from "../components/ui.js";
import { FieldProblems as AdminFieldProblems } from "../editor/FieldProblems.js";
import { useI18n } from "../i18n/i18n.js";

export { ADMIN_EXTENSIONS_API_VERSION, type AdminExtensionsApiVersion } from "./version.js";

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

/** Picks a plural form with the admin language's rules, falling back to `other`. */
function pluralText(message: Plural, language: string, count: number): string {
  let rules: Intl.PluralRules;
  try {
    rules = new Intl.PluralRules(language);
  } catch {
    rules = new Intl.PluralRules("en");
  }
  const category = rules.select(count);
  return message[category] ?? message.other;
}

/**
 * The text for a message key: the current language's text, else English, with `{name}` placeholders filled. A plural is
 * chosen by `Intl.PluralRules` in the admin's language from `count`. Numbers are written in the UI language.
 */
function translateMessage(messages: MessageCatalogs, language: string, key: string, params?: Readonly<Record<string, string | number>>): string {
  const catalog = messages[language];
  const english = messages["en"];
  const own = catalog?.[key];
  const message: Message = own ?? english?.[key] ?? key;
  // A text taken from English follows English's plural rules, not the admin language's.
  const textLanguage = own !== undefined ? language : "en";
  const template =
    typeof message === "string"
      ? message
      : pluralText(message, textLanguage, typeof params?.["count"] === "number" ? params["count"] : Number(params?.["count"] ?? 0));
  if (params === undefined) return template;
  const numbers = new Intl.NumberFormat(language);
  return template.replace(/\{(\w+)\}/g, (whole, name: string) => {
    const value = params[name];
    if (value === undefined) return whole;
    return typeof value === "number" ? numbers.format(value) : value;
  });
}

/** The extension's own texts, in the admin's language, with English where a language has no text. Plurals take `count`. */
export function useMessages<const M extends MessageCatalogs>(messages: M): Translate<M> {
  const language = useAdminLanguage();
  const translate = useCallback(
    (key: string, params?: Readonly<Record<string, string | number>>) => translateMessage(messages, language, key, params),
    [messages, language],
  );
  return translate as Translate<M>;
}

/** The admin's button, with an optional icon, tooltip and test id. */
export function Button({
  children,
  variant,
  size,
  isDisabled,
  isPending,
  type,
  onPress,
  id,
  icon,
  tip,
  testId,
  "aria-label": ariaLabel,
  "aria-describedby": ariaDescribedBy,
  "aria-keyshortcuts": ariaKeyShortcuts,
  "aria-expanded": ariaExpanded,
  "aria-controls": ariaControls,
}: ButtonProps): ReactNode {
  const name = ariaLabel ?? (children === undefined ? tip : undefined);
  const button = (
    <AdminButton
      {...(variant !== undefined ? { variant } : {})}
      {...(size !== undefined ? { size } : {})}
      {...(isDisabled !== undefined ? { isDisabled } : {})}
      {...(isPending !== undefined ? { isPending } : {})}
      {...(type !== undefined ? { type } : {})}
      {...(onPress !== undefined ? { onPress } : {})}
      {...(id !== undefined ? { id } : {})}
      {...(icon !== undefined ? { icon: icon as IconName } : {})}
      {...(testId !== undefined ? { "data-testid": testId } : {})}
      // An icon alone is named by its tip: a description is no name.
      {...(name !== undefined ? { "aria-label": name } : {})}
      {...(ariaDescribedBy !== undefined ? { "aria-describedby": ariaDescribedBy } : {})}
      {...(ariaKeyShortcuts !== undefined ? { "aria-keyshortcuts": ariaKeyShortcuts } : {})}
      {...(ariaExpanded !== undefined ? { "aria-expanded": ariaExpanded } : {})}
      {...(ariaControls !== undefined ? { "aria-controls": ariaControls } : {})}
    >
      {children}
    </AdminButton>
  );
  if (tip === undefined) return button;
  return (
    <TooltipTrigger delay={400}>
      {button}
      <Tooltip className="extension-tip" placement="top">
        {tip}
      </Tooltip>
    </TooltipTrigger>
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
export function Notice({ tone, title, children, role, testId }: NoticeProps): ReactNode {
  return (
    <AdminNotice tone={tone} title={title} role={role} testId={testId}>
      {children}
    </AdminNotice>
  );
}

// The components and hooks an extension's section draws whole pages with (extensions/shared).
export { Badge, Dialog, DocumentPage, DocumentPart, Drawer, EmptyDocument, Icon, Loading, NotFound, ProblemNotice, SectionTabs, SiteName, TextAreaField, Toast } from "./shared/components.js";
export { FilterChoice, ListPage, NothingMatches } from "./shared/lists.js";
export { confirmed, dryRun, dryRunOutdated, isAroniaError, isSignInRequired, useActorName, useFormats, useMe } from "./shared/hooks.js";
export { useChangeCount } from "../components/refresh.js";
// The section's own link, navigation, entry link and leave question (extensions/sections/runtime.tsx).
export { EntryLink, SectionLink, useLeaveQuestion, useSectionNavigate } from "./sections/runtime.js";
// The person's choices in the tab: the site, where edits go, and reading again (extensions/sections/choices.ts).
export { useChosenSite, useRefreshAdmin, useWorkingIn } from "./sections/choices.js";
// The admin's create dialogs (extensions/sections/create.ts).
export { useNewEntry, useNewRedirect } from "./sections/create.js";
