// People (docs/spec/13-admin.md#people): the users (state, roles and where each comes from, how they sign in, their
// last sign-in or pending invitation), searched and paged; inviting someone with roles and the invitation's language;
// setting the roles configuration defines (those granted in configuration or by an identity provider read-only);
// resending or revoking a pending invitation; a link handed to you instead of an email (an invitation or a recovery
// link, shown once, after the dry run's confirm token); disabling, enabling and deleting, each after a dry run where
// the core offers one. Whatever gives or changes access (or deletes someone) may ask the person to confirm it's them: they
// come back to the form as they left it, and finish it themselves (peopleIntent.ts). Every rule (roles within your own permissions, the target-permissions rule, your own role management) is
// the core's: a refusal shows as it comes.
import { useInfiniteQuery, useQuery, useQueryClient } from "@tanstack/react-query";
import { useNavigate } from "@tanstack/react-router";
import { useEffect, useId, useRef, useState, type ReactNode } from "react";
import { Button as AriaButton, Dialog, Heading, Label, Menu, MenuItem, MenuTrigger, Modal, ModalOverlay, Popover, Radio, RadioGroup, Text } from "react-aria-components";
import { isAroniaError } from "@aronia-cms/client";
import type { AuthoringCallOptions, AuthoringResult } from "@aronia-cms/client/authoring";
import { mayRun, showsPeople, useAccess, useApp, useSessionInfo, type Access } from "../app.js";
import { Icon } from "../components/icons.js";
import { Loading, ProblemNotice } from "../components/Problem.js";
import { Badge, Button, CheckboxField, EmptyState, Notice, PageHeader, RelativeTime, SelectField, TextInputField, type Option, type Tone } from "../components/ui.js";
import { useDocumentTitle, useI18n, type I18n } from "../i18n/i18n.js";
import type { PlainKey } from "../i18n/types.js";
import { GrantLimitsText, grantInput, isLimited, LimitedGrants, useLimitNames, type Grant } from "./Grants.js";
import { keepPeopleIntent, takePeopleIntent, type InviteForm, type PeopleIntent, type RolesForm } from "./peopleIntent.js";
import { stepUpLink, stepUpWithResume, useResume } from "../stepUp.js";

type User = AuthoringResult<"users.list">["items"][number];
type Role = AuthoringResult<"roles.list">["items"][number];

const PAGE_SIZE = 50;

export type PeopleState = "any" | "active" | "invited" | "disabled";

const STATE_TONES: { [state: string]: Tone } = { active: "success", invited: "accent", disabled: "neutral" };
const STATE_KEYS: { [state: string]: PlainKey } = { active: "people.state.active", invited: "people.state.invited", disabled: "people.state.disabled" };
const ROLE_KEYS: { [role: string]: PlainKey } = { admin: "people.role.admin", editor: "people.role.editor", author: "people.role.author", viewer: "people.role.viewer" };

/** A role by its name in the UI language: the built-in ones from the catalog, the others as configuration names them. */
export function roleLabel(role: string, i18n: Pick<I18n, "t">): string {
  const key = ROLE_KEYS[role];
  return key ? i18n.t(key) : role;
}

/** Where a role comes from, in words: configuration, assigned here, or an identity provider (by the name the core gives it). */
function sourceLabel(role: { source: string; sourceName?: string | null | undefined }, i18n: Pick<I18n, "t">): string | null {
  if (role.source === "configuration") return i18n.t("people.source.configuration");
  if (role.source.startsWith("provider:")) return i18n.t("people.source.provider", { provider: role.sourceName ?? providerName(role.source.slice("provider:".length)) });
  return null;
}

/** A provider's issuer by its host, else as it is (when the core gave no name). */
function providerName(issuer: string): string {
  try {
    return new URL(issuer).host;
  } catch {
    return issuer;
  }
}

/**
 * How a user signs in, in words ("2 passkeys, a password, Corp SSO"), or that they have no way yet. Providers go by the
 * names the core gives them (a configured display name, else the provider's host).
 */
export function signInText(user: Pick<User, "signIn">, i18n: Pick<I18n, "t" | "list">): string {
  const names = user.signIn.providerNames;
  const ways = [
    ...(user.signIn.passkeys > 0 ? [i18n.t("people.signIn.passkeys", { count: user.signIn.passkeys })] : []),
    ...(user.signIn.password ? [i18n.t("people.signIn.password")] : []),
    ...(names && names.length === user.signIn.providers.length ? names : user.signIn.providers.map(providerName)),
  ];
  return ways.length > 0 ? i18n.list(ways) : i18n.t("people.signIn.none");
}

/** A user by name, else email, else id. */
export function userName(user: Pick<User, "id" | "name" | "email">): string {
  return user.name ?? user.email ?? user.id;
}

export type Action = { kind: "roles" | "disable" | "enable" | "delete" | "resend" | "revoke" | "recover"; user: User };

/** How an invitation or a recovery link reaches the person: by email, or handed to you to pass on. */
export type Delivery = "email" | "link";

/** Sends the person to the step-up page when that is what a refusal asks for, keeping what they were doing; says whether it did. */
function useConfirmFirst(): (error: unknown, intent: PeopleIntent) => boolean {
  const { session, navigate: go } = useApp();
  return (error, intent) => {
    const stepUp = stepUpLink(error);
    if (stepUp === null) return false;
    go(stepUpWithResume(stepUp, keepPeopleIntent(session.info?.user.id ?? null, intent), window.location.origin));
    return true;
  };
}

/** Before a form is sent: that the person may be asked to confirm it's them. Back from there: that it is still theirs to finish. */
function StepUpNote({ resumed }: { resumed: boolean }) {
  const { t } = useI18n();
  return resumed ? (
    <Notice tone="info" title={t("people.resumedTitle")} testId="people-resumed" role="status">
      <p>{t("people.resumedText")}</p>
    </Notice>
  ) : (
    <p className="muted" data-testid="people-step-up">
      {t("people.stepUpText")}
    </p>
  );
}

export function PeoplePage({ resume = null }: { resume?: string | null }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const access = useAccess();
  useDocumentTitle(t("nav.people"));
  const [text, setText] = useState("");
  const [query, setQuery] = useState("");
  const [state, setState] = useState<PeopleState>("any");
  const [inviting, setInviting] = useState(false);
  const [action, setAction] = useState<Action | null>(null);
  const [announcement, setAnnouncement] = useState<string | null>(null);
  // Back from the step-up page: the form this tab left, open again and filled in. Nothing is sent until the person does.
  const [resumed, setResumed] = useState<PeopleIntent | null>(null);
  const [problem, setProblem] = useState<unknown>(null);
  const navigate = useNavigate();
  useResume(resume, true, (nonce, me) => {
    void navigate({ to: "/people", search: {}, replace: true });
    const intent = takePeopleIntent(me, nonce);
    if (intent === null) return;
    if (intent.kind === "invite") {
      setResumed(intent);
      setInviting(true);
      return;
    }
    // The person as they are now, who may be on no page of the list read so far.
    api
      .call("users.get", { user: intent.user })
      .then((user) => {
        setResumed(intent);
        setAction({ kind: intent.kind, user });
      })
      .catch((err: unknown) => setProblem(err));
  });
  const closeInvite = () => {
    setInviting(false);
    setResumed(null);
  };
  const closeAction = () => {
    setAction(null);
    setResumed(null);
  };
  const searchId = useId();
  useEffect(() => {
    const timer = setTimeout(() => setQuery(text.trim()), 250);
    return () => clearTimeout(timer);
  }, [text]);
  const list = useInfiniteQuery({
    queryKey: ["users", query, state],
    queryFn: ({ pageParam }) =>
      api.call("users.list", { limit: PAGE_SIZE, ...(query ? { q: query } : {}), ...(state === "any" ? {} : { state }), ...(pageParam ? { after: pageParam } : {}) }),
    initialPageParam: null as string | null,
    getNextPageParam: (page) => page.next ?? null,
    retry: false,
  });
  const roles = useQuery({ queryKey: ["roles"], queryFn: () => api.call("roles.list"), staleTime: 5 * 60_000 });
  const items = list.data?.pages.flatMap((p) => p.items) ?? [];
  const states: Option<PeopleState>[] = [
    { id: "any", label: t("people.state.any") },
    { id: "active", label: t("people.state.active") },
    { id: "invited", label: t("people.state.invited") },
    { id: "disabled", label: t("people.state.disabled") },
  ];
  const filtered = query.length > 0 || state !== "any";
  const done = (message: string) => setAnnouncement(message);
  if (access.data !== undefined && !showsPeople(access.data)) {
    return (
      <div className="people">
        <PageHeader title={t("nav.people")} />
        <div className="card">
          <EmptyState icon="people" title={t("people.noAccess")} />
        </div>
      </div>
    );
  }
  return (
    <div className="people">
      <PageHeader
        title={t("nav.people")}
        lede={t("people.lede")}
        actions={
          mayRun(access.data, "users.invite") ? (
            <Button variant="primary" icon="plus" onPress={() => setInviting(true)} data-testid="people-invite">
              {t("people.invite")}
            </Button>
          ) : null
        }
      />
      <div className="people-toolbar">
        <div className="field people-search">
          <label className="field-label" htmlFor={searchId}>
            {t("people.search")}
          </label>
          <span className="search-input">
            <Icon name="search" />
            <input id={searchId} className="input" type="search" value={text} placeholder={t("people.searchPlaceholder")} onChange={(e) => setText(e.target.value)} data-testid="people-search" />
          </span>
        </div>
        <SelectField label={t("people.stateFilter")} value={state} options={states} onChange={setState} />
      </div>
      <div className="visually-hidden" role="status" aria-live="polite" data-testid="people-status">
        {announcement ?? ""}
      </div>
      {announcement ? (
        <Notice tone="success" testId="people-done">
          <p>{announcement}</p>
        </Notice>
      ) : null}
      {problem ? <ProblemNotice error={problem} /> : null}
      {list.isPending ? (
        <Loading label={t("common.loading")} />
      ) : list.isError ? (
        <ProblemNotice error={list.error} />
      ) : items.length === 0 ? (
        <div className="card">
          <EmptyState icon="people" title={filtered ? t("people.emptyFiltered") : t("people.empty")} />
        </div>
      ) : (
        <>
          <p className="section-count" data-testid="people-count">
            {list.hasNextPage ? t("people.countMore", { count: items.length }) : t("people.count", { count: items.length })}
          </p>
          <PeopleTable users={items} access={access.data} onAction={setAction} />
          {list.hasNextPage ? (
            <div className="load-more">
              <Button onPress={() => void list.fetchNextPage()} isDisabled={list.isFetchingNextPage}>
                {list.isFetchingNextPage ? t("common.loading") : t("people.more")}
              </Button>
            </div>
          ) : null}
        </>
      )}
      <InviteDialog isOpen={inviting} onClose={closeInvite} roles={roles.data?.items ?? []} access={access.data} onDone={done} resumed={resumed?.kind === "invite" ? resumed : null} />
      <RolesDialog action={action?.kind === "roles" ? action.user : null} roles={roles.data?.items ?? []} onClose={closeAction} onDone={done} resumed={resumed?.kind === "roles" ? resumed : null} />
      <AccessDialog action={action !== null && !["roles", "resend", "recover"].includes(action.kind) ? action : null} onClose={closeAction} onDone={done} resumed={resumed !== null} />
      <LinkDialog action={action !== null && (action.kind === "resend" || action.kind === "recover") ? { kind: action.kind, user: action.user } : null} onClose={closeAction} onDone={done} resumed={resumed !== null} />
    </div>
  );
}

function PeopleTable({ users, access, onAction }: { users: User[]; access: Access | undefined; onAction: (action: Action) => void }) {
  const i18n = useI18n();
  const { t } = i18n;
  const me = useSessionInfo();
  const names = useLimitNames(users.flatMap((u) => u.roles.map((r) => r.limits)));
  return (
    <div className="table-card">
      <table className="list people-table" data-testid="people-list">
        <caption className="visually-hidden">{t("people.caption")}</caption>
        <thead>
          <tr>
            <th scope="col">{t("people.col.person")}</th>
            <th scope="col">{t("people.col.state")}</th>
            <th scope="col">{t("people.col.roles")}</th>
            <th scope="col">{t("people.col.signIn")}</th>
            <th scope="col">{t("people.col.last")}</th>
            <th scope="col">
              <span className="visually-hidden">{t("people.col.actions")}</span>
            </th>
          </tr>
        </thead>
        <tbody>
          {users.map((user) => {
            const name = userName(user);
            const isMe = me?.user.id === user.id;
            return (
              <tr key={user.id} data-user={user.id}>
                <th scope="row" data-label={t("people.col.person")} className="people-person">
                  <span className="cell-title-plain">
                    {name}
                    {isMe ? <span className="muted"> {t("people.you")}</span> : null}
                  </span>
                  {user.email && user.email !== name ? <span className="cell-detail">{user.email}</span> : null}
                </th>
                <td data-label={t("people.col.state")}>
                  <Badge tone={STATE_TONES[user.state] ?? "neutral"}>{STATE_KEYS[user.state] ? t(STATE_KEYS[user.state]!) : user.state}</Badge>
                </td>
                <td data-label={t("people.col.roles")}>
                  {user.roles.length === 0 ? (
                    <span className="muted">{t("people.noRoles")}</span>
                  ) : (
                    <ul className="role-list">
                      {user.roles.map((r) => {
                        const source = sourceLabel(r, i18n);
                        return (
                          <li key={`${r.role}|${r.source}|${JSON.stringify(r.limits ?? null)}`} className="role-chip" data-source={r.source} data-limited={isLimited(r.limits) ? "true" : undefined}>
                            {roleLabel(r.role, i18n)}
                            {isLimited(r.limits) ? <GrantLimitsText limits={r.limits!} names={names} /> : null}
                            {source ? <span className="role-source">{source}</span> : null}
                          </li>
                        );
                      })}
                    </ul>
                  )}
                </td>
                <td data-label={t("people.col.signIn")} className="cell-muted">
                  {signInText(user, i18n)}
                </td>
                <td data-label={t("people.col.last")} className="cell-muted">
                  {user.state === "invited" ? (
                    user.invitationExpiresAt ? (
                      Date.parse(user.invitationExpiresAt) > Date.now() ? (
                        <span>{t("people.invitationUntil", { when: i18n.dateTime(user.invitationExpiresAt) })}</span>
                      ) : (
                        <span>{t("people.invitationExpired")}</span>
                      )
                    ) : (
                      <span>{t("people.invitationNone")}</span>
                    )
                  ) : user.lastSignInAt ? (
                    <RelativeTime value={user.lastSignInAt} />
                  ) : (
                    <span>{t("people.never")}</span>
                  )}
                </td>
                <td className="cell-actions">
                  <UserMenu user={user} name={name} access={access} onAction={onAction} />
                </td>
              </tr>
            );
          })}
        </tbody>
      </table>
    </div>
  );
}

function UserMenu({ user, name, access, onAction }: { user: User; name: string; access: Access | undefined; onAction: (action: Action) => void }) {
  const { t } = useI18n();
  const items: { id: Action["kind"]; label: string; danger?: boolean }[] = [];
  if (mayRun(access, "users.setRoles") && user.state !== "disabled") items.push({ id: "roles", label: t("people.action.roles") });
  if (user.state === "invited" && mayRun(access, "users.invite")) items.push({ id: "resend", label: t("people.action.resend") });
  if (user.state === "active" && mayRun(access, "users.recover")) items.push({ id: "recover", label: t("people.action.recover") });
  if (user.state === "invited" && user.invitationExpiresAt && mayRun(access, "users.revokeInvitation")) items.push({ id: "revoke", label: t("people.action.revoke") });
  if (user.state !== "disabled" && mayRun(access, "users.disable")) items.push({ id: "disable", label: t("people.action.disable"), danger: true });
  if (user.state === "disabled" && mayRun(access, "users.enable")) items.push({ id: "enable", label: t("people.action.enable") });
  if (mayRun(access, "users.delete")) items.push({ id: "delete", label: t("people.action.delete"), danger: true });
  if (items.length === 0) return null;
  return (
    <MenuTrigger>
      <AriaButton className="icon-button" aria-label={t("people.actionsFor", { name })} data-testid="user-actions">
        <Icon name="more" />
      </AriaButton>
      <Popover className="popover menu-popover" placement="bottom end" offset={6}>
        <Menu className="menu" aria-label={t("people.actionsFor", { name })} onAction={(key) => onAction({ kind: key as Action["kind"], user })}>
          {items.map((item) => (
            <MenuItem key={item.id} id={item.id} className={`menu-item${item.danger ? " menu-item-danger" : ""}`} textValue={item.label}>
              {item.label}
            </MenuItem>
          ))}
        </Menu>
      </Popover>
    </MenuTrigger>
  );
}

/** A fresh key for a write that sends an email or acts once (a retry with it doesn't send twice). */
function newKey(): string {
  return typeof crypto.randomUUID === "function" ? crypto.randomUUID() : `${Date.now()}-${Math.random().toString(16).slice(2)}`;
}

function RoleChoices({
  roles,
  chosen,
  onChange,
  fixed,
  isDisabled,
}: {
  roles: readonly Role[];
  chosen: readonly string[];
  onChange: (roles: string[]) => void;
  /**
   * Roles held otherwise (configuration, an identity provider): shown checked and read-only, with where they come from
   * as the checkbox's description. Whatever is assigned of them stays as it is (they can't be changed here).
   */
  fixed: readonly { role: string; source: string; sourceName?: string | null | undefined }[];
  isDisabled?: boolean;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const baseId = useId();
  return (
    <fieldset className="role-choices" disabled={isDisabled}>
      <legend className="field-label">{t("people.roles")}</legend>
      <ul className="role-choice-list">
        {roles.map((role) => {
          const held = fixed.filter((f) => f.role === role.name);
          const heldId = `${baseId}-${role.name}-held`;
          return (
            <li key={role.name} className="role-choice" data-role={role.name} data-held={held.length > 0 ? "true" : undefined}>
              <CheckboxField
                isSelected={held.length > 0 || chosen.includes(role.name)}
                isDisabled={held.length > 0}
                {...(held.length > 0 ? { describedBy: heldId } : {})}
                onChange={(on) => onChange(on ? [...chosen, role.name] : chosen.filter((r) => r !== role.name))}
              >
                <span className="role-choice-name">{roleLabel(role.name, i18n)}</span>
                <span className="role-choice-permissions">{role.permissions.includes("*") ? t("people.everyPermission") : i18n.list(role.permissions)}</span>
              </CheckboxField>
              {held.length > 0 ? (
                <span id={heldId} className="role-held" data-testid="role-held">
                  <Icon name="check" /> {i18n.list(held.map((h) => sourceLabel(h, i18n) ?? h.source))}
                </span>
              ) : null}
            </li>
          );
        })}
      </ul>
    </fieldset>
  );
}

function DialogFrame({ isOpen, onClose, busy, testId, title, children, actions, alert, wide }: { isOpen: boolean; onClose: () => void; busy: boolean; testId: string; title: string; children: ReactNode; actions: ReactNode; alert?: boolean; wide?: boolean }) {
  return (
    <ModalOverlay className="modal-overlay" isOpen={isOpen} onOpenChange={(o) => (o ? undefined : onClose())} isDismissable={!busy}>
      <Modal className={wide ? "modal modal-wide" : "modal"}>
        <Dialog role={alert ? "alertdialog" : "dialog"} className="dialog" data-testid={testId}>
          <Heading slot="title" className="dialog-title">
            {title}
          </Heading>
          <div className="dialog-body">{children}</div>
          <div className="dialog-actions">{actions}</div>
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}

/** Whether a failure is the host having no email sender (the link is the way then). */
export function emailUnavailable(error: unknown): boolean {
  return isAroniaError(error) && error.reason === "emailUnavailable";
}

/**
 * A link handed back (delivery=link): the dry run first for its confirm token, then the call with it and the request's
 * idempotency key. The dry run makes no link; the real call's link is shown once.
 */
async function handedLink<T>(run: (options: AuthoringCallOptions) => Promise<T>, idempotencyKey: string): Promise<T> {
  const confirm: { token: string | null } = { token: null };
  await run({ dryRun: true, onConfirmToken: (token) => (confirm.token = token) });
  return run({ ...(confirm.token !== null ? { confirmToken: confirm.token } : {}), idempotencyKey });
}

/** A link shown in a dialog: for whom, the URL, and until when. */
export interface ShownLink {
  kind: "invitation" | "recovery";
  name: string;
  link: string;
  expiresAt: string | null;
}

/**
 * A sign-in link handed to you (an invitation or a recovery link), shown once: the URL in a read-only field with Copy
 * (the field selected to copy by hand when the clipboard isn't there), that it works once and until when, and that
 * whoever opens it signs in as the person.
 */
export function HandedLink({ shown }: { shown: ShownLink }) {
  const i18n = useI18n();
  const { t } = i18n;
  const id = useId();
  const field = useRef<HTMLInputElement>(null);
  const [copied, setCopied] = useState<"no" | "yes" | "manual">("no");
  useEffect(() => setCopied("no"), [shown.link]);
  const select = () => field.current?.select();
  const copy = async () => {
    try {
      await navigator.clipboard.writeText(shown.link);
      setCopied("yes");
    } catch {
      // Without the clipboard (permissions, an older browser): the link, selected, to copy by hand.
      select();
      setCopied("manual");
    }
  };
  return (
    <div className="handed-link" data-testid="handed-link" data-kind={shown.kind}>
      <div className="field">
        <label className="field-label" htmlFor={id}>
          {t(shown.kind === "invitation" ? "people.link.invitationLabel" : "people.link.recoveryLabel", { name: shown.name })}
        </label>
        <div className="handed-link-row">
          <input ref={field} id={id} className="input handed-link-url" type="text" readOnly value={shown.link} onFocus={select} data-testid="handed-link-url" />
          <Button icon={copied === "yes" ? "check" : "copy"} onPress={() => void copy()} data-testid="handed-link-copy">
            {copied === "yes" ? t("people.link.copied") : t("people.link.copy")}
          </Button>
        </div>
        <span role="status" className="handed-link-status" data-testid="handed-link-status">
          {copied === "yes" ? t("people.link.copied") : copied === "manual" ? t("people.link.copyManual") : ""}
        </span>
      </div>
      <p>{shown.expiresAt ? t("people.link.once", { when: i18n.dateTime(shown.expiresAt) }) : t("people.link.onceNoTime")}</p>
      <Notice tone="warning" testId="handed-link-trust">
        <p>{t("people.link.trust", { name: shown.name })}</p>
      </Notice>
    </div>
  );
}

export function InviteDialog({ isOpen, onClose, roles, access, onDone, resumed = null }: { isOpen: boolean; onClose: () => void; roles: readonly Role[]; access: Access | undefined; onDone: (message: string) => void; resumed?: InviteForm | null }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api, config } = useApp();
  const client = useQueryClient();
  const [email, setEmail] = useState("");
  const [name, setName] = useState("");
  const [chosen, setChosen] = useState<string[]>([]);
  const [grants, setGrants] = useState<Grant[]>([]);
  const [language, setLanguage] = useState<string>(i18n.lang);
  const [delivery, setDelivery] = useState<Delivery>("email");
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const [shown, setShown] = useState<ShownLink | null>(null);
  const key = useRef(newKey());
  useEffect(() => {
    if (!isOpen) return;
    setEmail(resumed?.email ?? "");
    setName(resumed?.name ?? "");
    setChosen(resumed?.roles ?? []);
    setGrants(resumed?.grants ?? []);
    setLanguage(resumed?.language || i18n.lang);
    setDelivery(resumed?.delivery ?? "email");
    setError(null);
    setShown(null);
    key.current = newKey();
  }, [isOpen]);
  const confirmFirst = useConfirmFirst();
  // Granting roles with an invitation needs roles.manage (the core checks each role against the inviter's permissions).
  const mayGrant = access === undefined || access.permissions.includes("roles.manage");
  const languages: Option<string>[] = config.languages.map((l) => ({ id: l, label: i18n.languageName(l) }));
  // Closing after a link was shown says what was done, as an email's sending does.
  // The link is cleared as the dialog closes, so it never shows again when the dialog opens next.
  const close = () => {
    const done = shown;
    setShown(null);
    setError(null);
    onClose();
    if (done !== null) onDone(t("people.inviteLinkDone", { name: done.name }));
  };
  const invite = () => {
    if (email.trim().length === 0 || shown !== null) return;
    setBusy(true);
    setError(null);
    const input = { email: email.trim(), ...(name.trim() ? { name: name.trim() } : {}), ...(mayGrant && chosen.length > 0 ? { roles: chosen } : {}), ...(mayGrant && grants.length > 0 ? { grants: grants.map(grantInput) } : {}), language };
    const call =
      delivery === "link"
        ? handedLink((options) => api.call("users.invite", { ...input, delivery: "link" }, options), key.current)
        : api.call("users.invite", input, { idempotencyKey: key.current });
    call
      .then(async (result) => {
        await client.invalidateQueries({ queryKey: ["users"] });
        if (delivery === "link" && result.link) {
          setShown({ kind: "invitation", name: name.trim() || email.trim(), link: result.link, expiresAt: result.expiresAt });
          return;
        }
        onClose();
        // A link asked for but not in the answer (a repeated request answers without it): say so, never "sent".
        if (delivery === "link") return onDone(t("people.link.notShown"));
        onDone(t("people.invited", { email: result.sentTo ?? email.trim(), language: i18n.languageName(language, true) }));
      })
      .catch((err: unknown) => {
        // Changed input is a new request: the next try gets a new key.
        key.current = newKey();
        if (confirmFirst(err, { kind: "invite", email, name, roles: chosen, grants, language, delivery })) return;
        // No email sender here: the link is the way, chosen for them (the notice says why).
        if (delivery === "email" && emailUnavailable(err)) setDelivery("link");
        setError(err);
      })
      .finally(() => setBusy(false));
  };
  return (
    <ModalOverlay className="modal-overlay" isOpen={isOpen} onOpenChange={(o) => (o ? undefined : close())} isDismissable={!busy}>
      <Modal className="modal modal-wide">
        <Dialog className="dialog" data-testid="invite-dialog">
          <form
            onSubmit={(e) => {
              e.preventDefault();
              invite();
            }}
          >
            <Heading slot="title" className="dialog-title">
              {t("people.inviteTitle")}
            </Heading>
            {shown !== null ? (
              <>
                <div className="dialog-body">
                  <HandedLink shown={shown} />
                </div>
                <div className="dialog-actions">
                  <Button variant="primary" onPress={close} data-testid="invite-done">
                    {t("people.link.done")}
                  </Button>
                </div>
              </>
            ) : (
              <>
                <div className="dialog-body">
                  {resumed ? <StepUpNote resumed /> : null}
                  <p>{t("people.inviteText")}</p>
                  <TextInputField label={t("people.email")} value={email} onChange={setEmail} maxLength={254} />
                  <TextInputField label={t("people.name")} value={name} onChange={setName} maxLength={100} />
                  <DeliveryChoice label={t("people.delivery")} value={delivery} onChange={setDelivery} isDisabled={busy} emailText={t("people.delivery.emailText")} linkText={t("people.delivery.linkText")} />
                  <SelectField label={delivery === "email" ? t("people.language") : t("people.languageLink")} value={language} options={languages} onChange={setLanguage} />
                  <p className="field-description">{t("people.languageText")}</p>
                  {mayGrant ? (
                    <>
                      <RoleChoices roles={roles} chosen={chosen} onChange={setChosen} fixed={[]} />
                      <LimitedGrants roles={roles} grants={grants} held={[]} onChange={setGrants} isDisabled={busy} roleLabel={(r) => roleLabel(r, i18n)} />
                    </>
                  ) : (
                    <p className="muted">{t("people.inviteNoRoles")}</p>
                  )}
                  {resumed ? null : <StepUpNote resumed={false} />}
                  {error ? <ProblemNotice error={error} /> : null}
                </div>
                <div className="dialog-actions">
                  <Button onPress={close} isDisabled={busy}>
                    {t("common.cancel")}
                  </Button>
                  <Button variant="primary" type="submit" isDisabled={busy || email.trim().length === 0} data-testid="invite-confirm">
                    {delivery === "link" ? (busy ? t("people.link.making") : t("people.link.make")) : busy ? t("people.sending") : t("people.sendInvitation")}
                  </Button>
                </div>
              </>
            )}
          </form>
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}

/** By email or as a link to share: two radio cards, each saying what it means. */
function DeliveryChoice({ label, value, onChange, isDisabled, emailText, linkText }: { label: string; value: Delivery; onChange: (value: Delivery) => void; isDisabled?: boolean; emailText: string; linkText: string }) {
  const { t } = useI18n();
  return (
    <RadioGroup className="radio-group delivery-choice" value={value} onChange={(v) => onChange(v === "link" ? "link" : "email")} isDisabled={isDisabled ?? false} data-testid="delivery-choice">
      <Label className="field-label">{label}</Label>
      <Radio value="email" className="radio-card radio-compact">
        <span className="radio-dot" aria-hidden="true" />
        <span className="radio-text">
          <span className="radio-label">{t("people.delivery.email")}</span>
          <Text slot="description" className="radio-description">
            {emailText}
          </Text>
        </span>
      </Radio>
      <Radio value="link" className="radio-card radio-compact">
        <span className="radio-dot" aria-hidden="true" />
        <span className="radio-text">
          <span className="radio-label">{t("people.delivery.link")}</span>
          <Text slot="description" className="radio-description">
            {linkText}
          </Text>
        </span>
      </Radio>
    </RadioGroup>
  );
}

/**
 * Sending an invitation again (to someone invited) or a recovery link (to someone who can't sign in): what it does, then
 * by email or as a link to share. The link comes after the dry run's confirm token and is shown here, once; closing
 * then says what was done.
 */
export function LinkDialog({ action, onClose, onDone, resumed = false }: { action: { kind: "resend" | "recover"; user: User } | null; onClose: () => void; onDone: (message: string) => void; resumed?: boolean }) {
  const { t } = useI18n();
  const { api } = useApp();
  const client = useQueryClient();
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState<Delivery | null>(null);
  const confirmFirst = useConfirmFirst();
  const [shown, setShown] = useState<ShownLink | null>(null);
  const key = useRef(newKey());
  useEffect(() => {
    if (action === null) return;
    setError(null);
    setShown(null);
    key.current = newKey();
  }, [action?.kind, action?.user.id]);
  if (action === null) return <DialogFrame isOpen={false} onClose={onClose} busy={false} testId="link-dialog" title="" actions={null}>{null}</DialogFrame>;
  const { kind, user } = action;
  const name = userName(user);
  const email = user.email ?? user.id;
  const close = () => {
    const done = shown;
    setShown(null);
    setError(null);
    onClose();
    if (done !== null) onDone(t(kind === "resend" ? "people.inviteLinkDone" : "people.recoverLinkDone", { name }));
  };
  const run = (delivery: Delivery) => {
    setBusy(delivery);
    setError(null);
    const call: Promise<{ sentTo: string | null; expiresAt: string | null; link?: string | null | undefined }> =
      kind === "resend"
        ? delivery === "link"
          ? handedLink((options) => api.call("users.invite", { email, delivery: "link" }, options), key.current)
          : api.call("users.invite", { email }, { idempotencyKey: key.current })
        : delivery === "link"
          ? handedLink((options) => api.call("users.recover", { user: user.id, delivery: "link" }, options), key.current)
          : api.call("users.recover", { user: user.id }, { idempotencyKey: key.current });
    call
      .then(async (result) => {
        await client.invalidateQueries({ queryKey: ["users"] });
        if (delivery === "link" && result.link) {
          setShown({ kind: kind === "resend" ? "invitation" : "recovery", name, link: result.link, expiresAt: result.expiresAt });
          return;
        }
        onClose();
        if (delivery === "link") return onDone(t("people.link.notShown"));
        onDone(t(kind === "resend" ? "people.resent" : "people.recovered", { email: result.sentTo ?? email }));
      })
      .catch((err: unknown) => {
        // Another try is a new request.
        key.current = newKey();
        if (confirmFirst(err, { kind, user: user.id })) return;
        setError(err);
      })
      .finally(() => setBusy(null));
  };
  return (
    <DialogFrame
      isOpen
      onClose={close}
      busy={busy !== null}
      testId={`${kind}-dialog`}
      title={t(kind === "resend" ? "people.resendTitle" : "people.recoverTitle", { name })}
      actions={
        shown !== null ? (
          <Button variant="primary" onPress={close} data-testid={`${kind}-done`}>
            {t("people.link.done")}
          </Button>
        ) : (
          <>
            <Button onPress={close} isDisabled={busy !== null}>
              {t("common.cancel")}
            </Button>
            <Button onPress={() => run("link")} isDisabled={busy !== null} data-testid={`${kind}-link`}>
              {busy === "link" ? t("people.link.making") : t("people.delivery.link")}
            </Button>
            <Button variant="primary" onPress={() => run("email")} isDisabled={busy !== null} data-testid={`${kind}-confirm`}>
              {busy === "email" ? t("people.sending") : t(kind === "resend" ? "people.action.resendConfirm" : "people.recoverEmail")}
            </Button>
          </>
        )
      }
    >
      {shown !== null ? (
        <HandedLink shown={shown} />
      ) : (
        <>
          {resumed ? <StepUpNote resumed /> : null}
          {kind === "resend" ? <p>{t("people.resendText", { email })}</p> : <p>{t("people.recoverText", { name, email })}</p>}
          <p className="muted">{t("people.linkText")}</p>
          {resumed ? null : <StepUpNote resumed={false} />}
          {error ? <ProblemNotice error={error} /> : null}
        </>
      )}
    </DialogFrame>
  );
}

export function RolesDialog({ action: user, roles, onClose, onDone, resumed = null }: { action: User | null; roles: readonly Role[]; onClose: () => void; onDone: (message: string) => void; resumed?: RolesForm | null }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const client = useQueryClient();
  const [chosen, setChosen] = useState<string[]>([]);
  const [grants, setGrants] = useState<Grant[]>([]);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  useEffect(() => {
    if (user === null) return;
    // Roles everywhere are checkboxes; grants with limits are listed (and given) apart.
    setChosen(resumed?.roles ?? user.roles.filter((r) => r.source === "assigned" && !isLimited(r.limits)).map((r) => r.role));
    setGrants(resumed?.grants ?? user.roles.filter((r) => r.source === "assigned" && isLimited(r.limits)).map((r) => ({ role: r.role, ...r.limits })));
    setError(null);
  }, [user?.id]);
  const confirmFirst = useConfirmFirst();
  const others = (user?.roles ?? []).filter((r) => r.source !== "assigned");
  const fixed = others.filter((r) => !isLimited(r.limits));
  const save = () => {
    if (user === null) return;
    setBusy(true);
    setError(null);
    api
      .call("users.setRoles", { user: user.id, roles: chosen, grants: grants.map(grantInput) })
      .then(async () => {
        await client.invalidateQueries({ queryKey: ["users"] });
        await client.invalidateQueries({ queryKey: ["access"] });
        onClose();
        onDone(t("people.rolesSaved", { name: userName(user) }));
      })
      .catch((err: unknown) => {
        if (!confirmFirst(err, { kind: "roles", user: user.id, roles: chosen, grants })) setError(err);
      })
      .finally(() => setBusy(false));
  };
  return (
    <DialogFrame
      isOpen={user !== null}
      onClose={onClose}
      busy={busy}
      testId="roles-dialog"
      wide
      title={t("people.rolesTitle", { name: user ? userName(user) : "" })}
      actions={
        <>
          <Button onPress={onClose} isDisabled={busy}>
            {t("common.cancel")}
          </Button>
          <Button variant="primary" onPress={save} isDisabled={busy} data-testid="roles-save">
            {t("people.saveRoles")}
          </Button>
        </>
      }
    >
      {resumed ? <StepUpNote resumed /> : null}
      <p>{t("people.rolesText")}</p>
      {fixed.length > 0 ? (
        <Notice tone="info" testId="roles-fixed">
          <p>
            {t("people.rolesFixed", {
              roles: i18n.list(fixed.map((f) => `${roleLabel(f.role, i18n)} (${sourceLabel(f, i18n) ?? f.source})`)),
            })}
          </p>
        </Notice>
      ) : null}
      <RoleChoices roles={roles} chosen={chosen} onChange={setChosen} fixed={fixed} isDisabled={busy} />
      <LimitedGrants roles={roles} grants={grants} held={others} onChange={setGrants} isDisabled={busy} roleLabel={(r) => roleLabel(r, i18n)} />
      {resumed ? null : <StepUpNote resumed={false} />}
      {error ? <ProblemNotice error={error} /> : null}
    </DialogFrame>
  );
}

/** What disabling ends, the counts that aren't zero only ("This ends 2 sessions and revokes 3 tokens."). */
export function revokesText(revokes: { tokens: number; connections: number; sessions: number }, i18n: Pick<I18n, "t" | "list">): string {
  const parts = [
    ...(revokes.sessions > 0 ? [i18n.t("people.revokes.sessions", { count: revokes.sessions })] : []),
    ...(revokes.tokens > 0 ? [i18n.t("people.revokes.tokens", { count: revokes.tokens })] : []),
    ...(revokes.connections > 0 ? [i18n.t("people.revokes.connections", { count: revokes.connections })] : []),
  ];
  return parts.length > 0 ? i18n.t("people.disableRevokes", { what: i18n.list(parts) }) : i18n.t("people.disableRevokesNone");
}

/**
 * Revoke, disable, enable and delete: each says what it does; disabling and deleting run their dry run first
 * (what disabling would revoke; a deletion's confirm token), and the real call carries the dry run's token. Enabling and
 * deleting may need the person to confirm it's them first: a deletion's dry run already says so, and Delete then goes there.
 */
export function AccessDialog({ action, onClose, onDone, resumed = false }: { action: Action | null; onClose: () => void; onDone: (message: string) => void; resumed?: boolean }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const client = useQueryClient();
  const [dry, setDry] = useState<{ token: string | null; revokes: { tokens: number; connections: number; sessions: number } | null } | null>(null);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  // The dry run's refusal when it asks for a step-up: the person reads the confirmation first, and goes there from it.
  const [asked, setAsked] = useState<unknown>(null);
  const confirmFirst = useConfirmFirst();
  const kind = action?.kind ?? null;
  const user = action?.user ?? null;
  useEffect(() => {
    if (action === null) return;
    let live = true;
    setDry(null);
    setAsked(null);
    setError(null);
    let token: string | null = null;
    const onConfirmToken = (tk: string) => (token = tk);
    const run =
      action.kind === "disable"
        ? api.call("users.disable", { user: action.user.id }, { dryRun: true, onConfirmToken }).then((r) => ({ tokens: r.tokens, connections: r.connections, sessions: r.sessions }))
        : action.kind === "delete"
          ? api.call("users.delete", { user: action.user.id }, { dryRun: true, onConfirmToken }).then(() => null)
          : Promise.resolve(null);
    run
      .then((revokes) => {
        if (live) setDry({ token, revokes });
      })
      .catch((err: unknown) => {
        if (!live) return;
        if (stepUpLink(err) !== null) setAsked(err);
        else setError(err);
      });
    return () => {
      live = false;
    };
  }, [action?.kind, action?.user.id]);
  if (action === null || user === null || kind === null) return <DialogFrame isOpen={false} onClose={onClose} busy={false} testId="access-dialog" title="" actions={null}>{null}</DialogFrame>;
  const name = userName(user);
  const confirm = () => {
    if (kind === "delete" && asked !== null && confirmFirst(asked, { kind, user: user.id })) return;
    setBusy(true);
    setError(null);
    const options = dry?.token ? { confirmToken: dry.token } : {};
    const call: Promise<string> =
      kind === "disable"
        ? api.call("users.disable", { user: user.id }, options).then(() => t("people.disabled", { name }))
        : kind === "enable"
          ? api.call("users.enable", { user: user.id }).then(() => t("people.enabled", { name }))
          : kind === "delete"
            ? api.call("users.delete", { user: user.id }, options).then(() => t("people.deleted", { name }))
            : api.call("users.revokeInvitation", { user: user.id }).then(() => t("people.revoked", { name }));
    call
      .then(async (message) => {
        await client.invalidateQueries({ queryKey: ["users"] });
        onClose();
        onDone(message);
      })
      .catch((err: unknown) => {
        if ((kind === "enable" || kind === "delete") && confirmFirst(err, { kind, user: user.id })) return;
        setError(err);
      })
      .finally(() => setBusy(false));
  };
  const danger = kind === "disable" || kind === "delete" || kind === "revoke";
  const needsDry = kind === "disable" || kind === "delete";
  const titles: { [k in Action["kind"]]: "people.rolesTitle" | "people.disableTitle" | "people.enableTitle" | "people.deleteTitle" | "people.resendTitle" | "people.revokeTitle" | "people.recoverTitle" } = {
    roles: "people.rolesTitle",
    disable: "people.disableTitle",
    enable: "people.enableTitle",
    delete: "people.deleteTitle",
    resend: "people.resendTitle",
    revoke: "people.revokeTitle",
    recover: "people.recoverTitle",
  };
  const confirmLabels: { [k in Action["kind"]]: PlainKey } = {
    roles: "people.saveRoles",
    disable: "people.action.disableConfirm",
    enable: "people.action.enable",
    delete: "people.action.deleteConfirm",
    resend: "people.action.resendConfirm",
    revoke: "people.action.revokeConfirm",
    recover: "people.recoverEmail",
  };
  return (
    <DialogFrame
      isOpen
      onClose={onClose}
      busy={busy}
      testId={`${kind}-dialog`}
      alert={danger}
      title={t(titles[kind], { name })}
      actions={
        <>
          <Button onPress={onClose} isDisabled={busy}>
            {t("common.cancel")}
          </Button>
          <Button variant={danger ? "danger" : "primary"} onPress={confirm} isDisabled={busy || (needsDry && dry === null && asked === null)} data-testid={`${kind}-confirm`}>
            {t(confirmLabels[kind])}
          </Button>
        </>
      }
    >
      {resumed ? <StepUpNote resumed /> : null}
      {kind === "disable" ? (
        <>
          <p>{t("people.disableText", { name })}</p>
          {dry?.revokes ? <p data-testid="disable-revokes">{revokesText(dry.revokes, i18n)}</p> : null}
        </>
      ) : kind === "enable" ? (
        <p>{t("people.enableText", { name })}</p>
      ) : kind === "delete" ? (
        <p>{t("people.deleteText", { name })}</p>
      ) : (
        <p>{t("people.revokeText", { name })}</p>
      )}
      {!resumed && (kind === "enable" || kind === "delete") ? <StepUpNote resumed={false} /> : null}
      {needsDry && dry === null && asked === null && !error ? <Loading label={t("content.action.checking")} /> : null}
      {error ? <ProblemNotice error={error} /> : null}
    </DialogFrame>
  );
}
