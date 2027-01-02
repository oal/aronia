// @aronia-cms/admin-extensions: the public API of admin extensions (ADR 0047,
// docs/spec/13-admin.md#extensions). The admin provides the runtime; outside the admin the imports give
// their types and using one throws a clear error.
import type { AuthoringCallOptions, AuthoringClient, AuthoringInput, AuthoringOperationName, AuthoringResult } from "@aronia-cms/client/authoring";
import type { AdminActor, ActorLike, BadgeProps, DialogProps, DocumentPageProps, DocumentPartProps, DrawerProps, DryRun, EmptyDocumentProps, Formats, IconProps, LoadingProps, ProblemNoticeProps, SectionTabsProps, SiteNameProps, TextAreaFieldProps, ToastProps } from "./components.js";
import type { OpenNewEntry, OpenNewRedirect } from "./create.js";
import type { FilterChoiceProps, ListPageProps, NothingMatchesProps } from "./lists.js";
import type { AdminExtension, ButtonProps, CheckboxFieldProps, ChosenSite, EntryLinkProps, FieldProblemsProps, LeaveQuestionTexts, MessageCatalogs, NoticeProps, SectionLinkProps, SectionNavigate, SelectFieldProps, TextInputFieldProps, TimeFieldProps, Translate, WorkingIn } from "./types.js";

export { ADMIN_EXTENSIONS_API_VERSION } from "./version.js";
export type { AdminExtensionsApiVersion } from "./version.js";
export type { MadeEntry, NewEntryValues, NewRedirectValues, OpenNewEntry, OpenNewRedirect } from "./create.js";
export type {
  AdminExtension,
  AuthoringClient,
  ButtonProps,
  CheckboxFieldProps,
  ChosenSite,
  EditorField,
  EditorProblem,
  EditorProps,
  EntryLinkProps,
  ExtensionComponent,
  ExtensionEditor,
  ExtensionSection,
  FieldProblemsProps,
  LeaveQuestionTexts,
  Message,
  MessageCatalogs,
  MessageKeyOf,
  NoticeProps,
  Plural,
  SectionLinkProps,
  SectionNavigate,
  SectionProps,
  SectionTarget,
  SelectFieldProps,
  SelectOption,
  SiteOption,
  TextInputFieldProps,
  TimeFieldProps,
  Translate,
  WorkingIn,
} from "./types.js";
export type {
  ActorLike,
  AdminActor,
  AdminIconName,
  AuthoringCallOptions,
  AuthoringInput,
  AuthoringOperationName,
  AuthoringResult,
  BadgeProps,
  BadgeTone,
  DialogProps,
  DocumentCrumb,
  DocumentPageProps,
  DocumentPartProps,
  DrawerProps,
  DryRun,
  EmptyDocumentProps,
  Formats,
  IconProps,
  LoadingProps,
  ProblemNoticeProps,
  SectionTab,
  SectionTabsProps,
  SiteNameProps,
  TextAreaFieldProps,
  ToastMessage,
  ToastProps,
} from "./components.js";
export type { FilterChoiceProps, ListFilters, ListPageProps, NothingMatchesProps } from "./lists.js";
export { isAroniaError } from "@aronia-cms/client";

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

/** The signed-in person as an actor, or null while the admin has not read them. */
export function useMe(): AdminActor | null {
  outside("useMe");
}

/** Names an actor the way the admin names them, in the admin's language. */
export function useActorName(): (actor: ActorLike) => string {
  outside("useActorName");
}

/** Dates, relative times, days, numbers and language names in the admin's UI language. */
export function useFormats(): Formats {
  outside("useFormats");
}

/** Runs a call as a dry run and keeps the confirm token it issued. */
export function dryRun<K extends AuthoringOperationName>(
  api: AuthoringClient,
  operation: K,
  input: AuthoringInput<K>,
  options: Omit<AuthoringCallOptions, "dryRun" | "confirmToken" | "onConfirmToken"> = {},
): Promise<DryRun<AuthoringResult<K>>> {
  outside("dryRun");
  void api;
  void operation;
  void input;
  void options;
}

/** The real call's options: the dry run's token when it issued one, beside whatever else the call takes. */
export function confirmed(token: string | null | undefined, options: AuthoringCallOptions = {}): AuthoringCallOptions {
  outside("confirmed");
  void token;
  void options;
}

/** Whether a confirmed call failed because its dry run was out of date. */
export function dryRunOutdated(error: unknown): boolean {
  outside("dryRunOutdated");
  void error;
}

/** Whether a call failed because the person is signed out, so a query should not try again. */
export function isSignInRequired(error: unknown): boolean {
  outside("isSignInRequired");
  void error;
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

/** The chosen site. Only in a section. */
export function useChosenSite(): ChosenSite {
  outside("useChosenSite");
}

/** Where the person's edits go. Only in a section. */
export function useWorkingIn(): WorkingIn {
  outside("useWorkingIn");
}

/** A number that goes up when content, a changeset or what is published may have changed. In sections and field editors. */
export function useChangeCount(): number {
  outside("useChangeCount");
}

/** Has the admin read again what shows content, after the section wrote some to this layer. It raises the count: never call it because that went up. Only in a section. */
export function useRefreshAdmin(): (changeset: string | null) => void {
  outside("useRefreshAdmin");
}

/** A link to an entry's page in the admin. */
export function EntryLink(_props: EntryLinkProps): never {
  outside("EntryLink");
}

/** Makes an entry of one of these types (`"pages"`: every type with a page) in the chosen site. Components, assets, singletons and redirect types are left out of a list (redirects have `useNewRedirect`), as are unknown keys and types the person can't make. Null where the person can't, and until that is known. Only in a section. */
export function useNewEntry(_types: "pages" | readonly string[]): OpenNewEntry | null {
  outside("useNewEntry");
}

/** The same for a redirect. Null too where the model has no redirect type. */
export function useNewRedirect(): OpenNewRedirect | null {
  outside("useNewRedirect");
}

/** Asks in the admin's dialog before unsaved work is left, and on closing the tab. */
export function useLeaveQuestion(_unsaved: boolean, _texts: LeaveQuestionTexts): void {
  outside("useLeaveQuestion");
}

/** The admin's text area. */
export function TextAreaField(_props: TextAreaFieldProps): never {
  outside("TextAreaField");
}

/** The admin's badge. */
export function Badge(_props: BadgeProps): never {
  outside("Badge");
}

/** The admin's quiet loading line, announced politely. */
export function Loading(_props: LoadingProps): never {
  outside("Loading");
}

/** A problem as the admin draws it. */
export function ProblemNotice(_props: ProblemNoticeProps): never {
  outside("ProblemNotice");
}

/** A document page: its heading, its place in the bar, its main action and what it shows. */
export function DocumentPage(_props: DocumentPageProps): never {
  outside("DocumentPage");
}

/** A DocumentPage with its filters in the panel. One at a time. Only in a section. */
export function ListPage(_props: ListPageProps): never {
  outside("ListPage");
}

/** A list's main filter: every choice in sight, with its `count` where that is known. */
export function FilterChoice<T extends string = string>(_props: FilterChoiceProps<T>): never {
  outside("FilterChoice");
}

/** A part of a document in a card, under its own heading. */
export function DocumentPart(_props: DocumentPartProps): never {
  outside("DocumentPart");
}

/** What a page says when it has nothing to show. */
export function EmptyDocument(_props: EmptyDocumentProps): never {
  outside("EmptyDocument");
}

/** In the place of an empty list. With filters set it has Clear filters. Only in a ListPage. */
export function NothingMatches(_props: NothingMatchesProps): never {
  outside("NothingMatches");
}

/** A section's tabs, with counts, linked into the extension's own section. */
export function SectionTabs(_props: SectionTabsProps): never {
  outside("SectionTabs");
}

/** The admin's dialog, drawn while it is mounted. */
export function Dialog(_props: DialogProps): never {
  outside("Dialog");
}

/** The admin's drawer, drawn while it is mounted. */
export function Drawer(_props: DrawerProps): never {
  outside("Drawer");
}

/** The admin's toast, in its place, announced. */
export function Toast(_props: ToastProps): never {
  outside("Toast");
}

/** The admin's icon, by name. */
export function Icon(_props: IconProps): never {
  outside("Icon");
}

/** A site's name with its mark. */
export function SiteName(_props: SiteNameProps): never {
  outside("SiteName");
}

/** The admin's page not found. */
export function NotFound(): never {
  outside("NotFound");
}
