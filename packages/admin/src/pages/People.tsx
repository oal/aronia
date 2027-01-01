// People (docs/spec/13-admin.md#people): the users, searched and paged with their filters in the panel; one person's page
// with their roles, how they sign in and what may be done about it; and everyone's connected apps. The dialogs belong to
// the section (PeopleSection), so one stays open while the page under it changes: back from the step-up page, or after a
// deletion.
import { useInfiniteQuery, useQuery } from "@tanstack/react-query";
import { Link, Navigate, Outlet, useNavigate, useRouterState } from "@tanstack/react-router";
import { createContext, useCallback, useContext, useEffect, useMemo, useState, type ReactNode } from "react";
import { managesConnections, mayRun, managesPeople, useAccess, useApp, useSessionInfo, type Access } from "../app.js";
import { BarAction, DocumentPage, DocumentPart, DocumentSection, EmptyDocument, NoAccess, Read, type DocumentTab } from "../components/DocumentPage.js";
import { ListFiltersButton, ListPanel, PanelChoice, PanelSearch } from "../components/ListPanel.js";
import { Badge, Button, RelativeTime, type Tone } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import type { PlainKey } from "../i18n/types.js";
import { useResume } from "../stepUp.js";
import { useAutoNavigate } from "../navigation.js";
import { GrantLimitsText, isLimited, useLimitNames } from "./Grants.js";
import { AccessDialog, InviteDialog, LinkDialog, RolesDialog, roleLabel, signInText, sourceLabel, userName, type Action, type User } from "./PeopleDialogs.js";
import { takePeopleIntent, type PeopleIntent } from "./peopleIntent.js";
import { PEOPLE_STATES, type PeopleSearch, type PeopleState } from "./peopleSearch.js";

declare module "@tanstack/react-router" {
  interface HistoryState {
    /** On a person's page: the filters of the list it was opened from. */
    people?: PeopleSearch;
  }
}

const PAGE_SIZE = 50;

const STATE_TONES: { [state: string]: Tone } = { active: "success", invited: "accent", disabled: "neutral" };
const STATE_KEYS: { [state: string]: PlainKey } = { active: "people.state.active", invited: "people.state.invited", disabled: "people.state.disabled" };

/** The list's own place, for what is said on it. */
const LIST = "";

interface PeopleActions {
  invite: () => void;
  act: (action: Action) => void;
  /** What was just done, for the page it was said on: the list (""), or a person's by id. */
  said: { at: string; text: string } | null;
  left: (at: string) => void;
  problem: unknown;
}

const PeopleContext = createContext<PeopleActions>({ invite: () => {}, act: () => {}, said: null, left: () => {}, problem: null });

/** What was just said on this page, gone once the page is left. */
function useSaid(at: string): string | null {
  const { said, left } = useContext(PeopleContext);
  useEffect(() => () => left(at), [at, left]);
  return said?.at === at ? said.text : null;
}

/**
 * The section: its tabs, and its dialogs over whichever page is open. `resume` is the nonce of a form this tab left for the
 * step-up page: that form opens again, filled in, on the page it belongs to, and nothing is sent until the person does.
 */
export function PeopleSection({ resume = null, children = <Outlet /> }: { resume?: string | null; children?: ReactNode }) {
  const { t } = useI18n();
  const { api } = useApp();
  const access = useAccess();
  const navigate = useNavigate();
  const autoNavigate = useAutoNavigate();
  const [inviting, setInviting] = useState(false);
  const [action, setAction] = useState<Action | null>(null);
  const [said, setSaid] = useState<PeopleActions["said"]>(null);
  const [resumed, setResumed] = useState<PeopleIntent | null>(null);
  const [problem, setProblem] = useState<unknown>(null);
  useResume(resume, true, (nonce, me) => {
    const intent = takePeopleIntent(me, nonce);
    if (intent === null || intent.kind === "invite") {
      void autoNavigate({ to: "/people", search: {}, replace: true });
      if (intent === null) return false;
      setResumed(intent);
      setInviting(true);
      return true;
    }
    void autoNavigate({ to: "/people/$id", params: { id: intent.user }, search: {}, replace: true });
    // The person as they are now, not as they were when the form was left.
    api
      .call("users.get", { user: intent.user })
      .then((user) => {
        setResumed(intent);
        setAction({ kind: intent.kind, user });
      })
      .catch((err: unknown) => setProblem(err));
    return true;
  });
  const closeInvite = () => {
    setInviting(false);
    setResumed(null);
  };
  const closeAction = () => {
    setAction(null);
    setResumed(null);
  };
  const roles = useQuery({ queryKey: ["roles"], queryFn: () => api.call("roles.list"), staleTime: 5 * 60_000, enabled: managesPeople(access.data) });
  const items = roles.data?.items ?? [];
  const about = action?.user.id ?? LIST;
  const done = async (text: string) => {
    setProblem(null);
    if (action?.kind === "delete") await navigate({ to: "/people", search: {}, replace: true });
    setSaid({ at: action?.kind === "delete" ? LIST : about, text });
  };
  const left = useCallback((at: string) => setSaid((now) => (now?.at === at ? null : now)), []);
  const actions = useMemo<PeopleActions>(() => ({ invite: () => setInviting(true), act: setAction, said, left, problem }), [said, left, problem]);
  const tabs: DocumentTab[] = [
    ...(managesPeople(access.data) ? [{ to: "/people", label: t("nav.people") } as const] : []),
    ...(managesConnections(access.data) ? [{ to: "/people/connections", label: t("people.tab.connections") } as const] : []),
  ];
  return (
    <PeopleContext value={actions}>
      <DocumentSection label={t("people.sections")} tabs={tabs}>
        {children}
      </DocumentSection>
      <InviteDialog isOpen={inviting} onClose={closeInvite} roles={items} access={access.data} onDone={(text) => setSaid({ at: LIST, text })} resumed={resumed?.kind === "invite" ? resumed : null} />
      <RolesDialog action={action?.kind === "roles" ? action.user : null} roles={items} onClose={closeAction} onDone={(text) => void done(text)} resumed={resumed?.kind === "roles" ? resumed : null} />
      <AccessDialog action={action !== null && !["roles", "resend", "recover"].includes(action.kind) ? action : null} onClose={closeAction} onDone={done} resumed={resumed !== null} />
      <LinkDialog action={action !== null && (action.kind === "resend" || action.kind === "recover") ? { kind: action.kind, user: action.user } : null} onClose={closeAction} onDone={(text) => void done(text)} resumed={resumed !== null} />
    </PeopleContext>
  );
}

/** The list, its search and state in the address (`?q=&state=`). */
export function PeopleList({ search }: { search: PeopleSearch }) {
  const { t } = useI18n();
  const { api } = useApp();
  const access = useAccess();
  const navigate = useNavigate();
  const { invite, problem } = useContext(PeopleContext);
  const said = useSaid(LIST);
  const query = search.q ?? "";
  const state: PeopleState = search.state ?? "any";
  const mayList = access.data === undefined || managesPeople(access.data);
  const list = useInfiniteQuery({
    queryKey: ["users", "list", query, state],
    queryFn: ({ pageParam }) =>
      api.call("users.list", { limit: PAGE_SIZE, ...(query ? { q: query } : {}), ...(state === "any" ? {} : { state }), ...(pageParam ? { after: pageParam } : {}) }),
    initialPageParam: null as string | null,
    getNextPageParam: (page) => page.next ?? null,
    retry: false,
    enabled: mayList,
  });
  if (!mayList) return managesConnections(access.data) ? <Navigate to="/people/connections" replace /> : <NoAccess title={t("nav.people")} text={t("people.noAccess")} />;
  const items = list.data?.pages.flatMap((p) => p.items) ?? [];
  const filters = { ...(query ? { q: query } : {}), ...(state === "any" ? {} : { state }) };
  const active = (query ? 1 : 0) + (state === "any" ? 0 : 1);
  const filter = (next: { q?: string; state?: PeopleState }) => {
    const q = next.q ?? query;
    const s = next.state ?? state;
    void navigate({ to: "/people", search: { ...(q ? { q } : {}), ...(s === "any" ? {} : { state: s }) }, replace: true });
  };
  return (
    <DocumentPage
      title={t("nav.people")}
      lede={t("people.lede")}
      tools={<ListFiltersButton active={active} />}
      action={mayRun(access.data, "users.invite") ? <BarAction icon="plus" label={t("people.invite")} onPress={invite} testId="people-invite" /> : null}
      said={said}
      problem={problem}
    >
      <ListPanel
        name={t("nav.people")}
        active={active}
        onClear={() => filter({ q: "", state: "any" })}
        count={list.data === undefined ? null : t(list.hasNextPage ? "people.countMore" : "people.count", { count: items.length })}
      >
        <PanelSearch label={t("people.search")} value={query} onChange={(q) => filter({ q })} testId="people-search" />
        <PanelChoice label={t("people.stateFilter")} value={state} options={PEOPLE_STATES.map((s) => ({ id: s, label: t(s === "any" ? "people.state.any" : STATE_KEYS[s]!) }))} onChange={(s) => filter({ state: s })} />
      </ListPanel>
      <Read query={list}>
        {() =>
          items.length === 0 ? (
            <EmptyDocument icon="people" title={active > 0 ? t("people.emptyFiltered") : t("people.empty")} />
          ) : (
            <>
              <PeopleTable users={items} filters={filters} />
              {list.hasNextPage ? (
                <div className="load-more">
                  <Button onPress={() => void list.fetchNextPage()} isPending={list.isFetchingNextPage}>
                    {list.isFetchingNextPage ? t("common.loading") : t("people.more")}
                  </Button>
                </div>
              ) : null}
            </>
          )
        }
      </Read>
    </DocumentPage>
  );
}

function StateBadge({ state }: { state: string }) {
  const { t } = useI18n();
  const key = STATE_KEYS[state];
  return <Badge tone={STATE_TONES[state] ?? "neutral"}>{key ? t(key) : state}</Badge>;
}

/** Their roles with each one's limits and where it comes from. */
function Roles({ user, names }: { user: User; names: ReturnType<typeof useLimitNames> }) {
  const i18n = useI18n();
  if (user.roles.length === 0) return <span className="muted">{i18n.t("people.noRoles")}</span>;
  return (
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
  );
}

/** When they last signed in, or until when their invitation is open. */
function LastSignIn({ user }: { user: User }) {
  const i18n = useI18n();
  const { t } = i18n;
  if (user.state !== "invited") return user.lastSignInAt ? <RelativeTime value={user.lastSignInAt} /> : <span>{t("people.never")}</span>;
  if (!user.invitationExpiresAt) return <span>{t("people.invitationNone")}</span>;
  return <span>{Date.parse(user.invitationExpiresAt) > Date.now() ? t("people.invitationUntil", { when: i18n.dateTime(user.invitationExpiresAt) }) : t("people.invitationExpired")}</span>;
}

function PeopleTable({ users, filters }: { users: User[]; filters: PeopleSearch }) {
  const i18n = useI18n();
  const { t } = i18n;
  const me = useSessionInfo();
  const names = useLimitNames(users.flatMap((u) => u.roles.map((r) => r.limits)));
  return (
    <div className="table-card">
      <table className="list" data-testid="people-list">
        <caption className="visually-hidden">{t("people.caption")}</caption>
        <thead>
          <tr>
            <th scope="col">{t("people.col.person")}</th>
            <th scope="col">{t("people.col.state")}</th>
            <th scope="col">{t("people.col.roles")}</th>
            <th scope="col">{t("people.col.signIn")}</th>
            <th scope="col">{t("people.col.last")}</th>
          </tr>
        </thead>
        <tbody>
          {users.map((user) => {
            const name = userName(user);
            return (
              <tr key={user.id} data-user={user.id}>
                <th scope="row" data-label={t("people.col.person")}>
                  <Link to="/people/$id" params={{ id: user.id }} state={{ people: filters }} className="cell-title">
                    {name}
                  </Link>
                  {me?.user.id === user.id ? <span className="muted"> {t("people.you")}</span> : null}
                  {user.email && user.email !== name ? <span className="cell-detail">{user.email}</span> : null}
                </th>
                <td data-label={t("people.col.state")}>
                  <StateBadge state={user.state} />
                </td>
                <td data-label={t("people.col.roles")}>
                  <Roles user={user} names={names} />
                </td>
                <td data-label={t("people.col.signIn")} className="cell-muted">
                  {signInText(user, i18n)}
                </td>
                <td data-label={t("people.col.last")} className="cell-muted">
                  <LastSignIn user={user} />
                </td>
              </tr>
            );
          })}
        </tbody>
      </table>
    </div>
  );
}

/** Which of the actions about someone may be offered: by the permissions held and the state they are in (the core decides). */
export function personActions(user: Pick<User, "state" | "invitationExpiresAt">, access: Access | undefined): Set<Action["kind"]> {
  const offered: [Action["kind"], string, boolean][] = [
    ["roles", "users.setRoles", user.state !== "disabled"],
    ["resend", "users.invite", user.state === "invited"],
    ["recover", "users.recover", user.state === "active"],
    ["revoke", "users.revokeInvitation", user.state === "invited" && Boolean(user.invitationExpiresAt)],
    ["disable", "users.disable", user.state !== "disabled"],
    ["enable", "users.enable", user.state === "disabled"],
    ["delete", "users.delete", true],
  ];
  return new Set(offered.filter(([, operation, fits]) => fits && mayRun(access, operation)).map(([kind]) => kind));
}

/** One person: their roles, how they sign in, and their access here. */
export function PersonPage({ id }: { id: string }) {
  const { t } = useI18n();
  const { api } = useApp();
  const access = useAccess();
  const me = useSessionInfo();
  const { act, problem } = useContext(PeopleContext);
  const said = useSaid(id);
  const mayRead = access.data === undefined || managesPeople(access.data);
  const person = useQuery({ queryKey: ["users", "one", id], queryFn: () => api.call("users.get", { user: id }), retry: false, enabled: mayRead });
  const names = useLimitNames((person.data?.roles ?? []).map((r) => r.limits));
  // The list as it was left, kept with the page in the tab's history (also over a reload).
  const filters = useRouterState({ select: (s) => s.location.state.people });
  const trail = [{ label: t("nav.people"), to: "/people" as const, search: { ...filters } }];
  if (!mayRead) return <NoAccess title={t("nav.people")} text={t("people.noAccess")} />;
  const user = person.data;
  const name = user ? userName(user) : t("person.title");
  const may = user ? personActions(user, access.data) : new Set<Action["kind"]>();
  const button = (kind: Action["kind"], label: PlainKey, danger = false) =>
    user && may.has(kind) ? (
      <Button variant={danger ? "danger" : "secondary"} onPress={() => act({ kind, user })} data-testid={`person-${kind}`}>
        {t(label)}
      </Button>
    ) : null;
  const main = may.has("roles") ? "roles" : may.has("enable") ? "enable" : null;
  return (
    <DocumentPage
      title={name}
      trail={trail}
      mark={user ? <StateBadge state={user.state} /> : null}
      lede={user ? [user.email !== name ? user.email : null, me?.user.id === user.id ? t("person.isYou") : null].filter(Boolean).join(" · ") || null : null}
      action={user && main ? <BarAction label={t(main === "roles" ? "people.action.roles" : "people.action.enable")} onPress={() => act({ kind: main, user })} testId={`person-${main}`} /> : null}
      said={said}
      problem={problem}
    >
      <Read query={person} missing={<EmptyDocument icon="people" title={t("person.missing")}>{t("person.missingText")}</EmptyDocument>}>
        {(user) => (
          <>
            <DocumentPart id="person-roles" title={t("people.roles")}>
              <Roles user={user} names={names} />
            </DocumentPart>
            <DocumentPart id="person-sign-in" title={t("person.signIn")}>
              <SignInFacts user={user} />
              {may.has("resend") || may.has("revoke") || may.has("recover") ? (
                <div className="buttons">
                  {button("resend", "people.action.resend")}
                  {button("recover", "people.action.recover")}
                  {button("revoke", "people.action.revoke", true)}
                </div>
              ) : null}
            </DocumentPart>
            {may.has("disable") || may.has("delete") ? (
              <DocumentPart id="person-access" title={t("person.access")} text={t(may.has("disable") ? "person.accessText" : "person.accessDisabled")}>
                <div className="buttons">
                  {button("disable", "people.action.disable", true)}
                  {button("delete", "people.action.delete", true)}
                </div>
              </DocumentPart>
            ) : null}
          </>
        )}
      </Read>
    </DocumentPage>
  );
}

function SignInFacts({ user }: { user: User }) {
  const i18n = useI18n();
  const { t } = i18n;
  return (
    <dl className="facts" data-testid="person-facts">
      <div>
        <dt>{t("people.col.signIn")}</dt>
        <dd>{signInText(user, i18n)}</dd>
      </div>
      <div>
        <dt>{user.state === "invited" ? t("person.invitation") : t("people.col.last")}</dt>
        <dd>
          <LastSignIn user={user} />
        </dd>
      </div>
      <div>
        <dt>{t("person.added")}</dt>
        <dd>{i18n.dateTime(user.createdAt)}</dd>
      </div>
    </dl>
  );
}
