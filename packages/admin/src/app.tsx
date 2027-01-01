import { useQuery, useQueryClient } from "@tanstack/react-query";
import { createContext, useCallback, useContext, useEffect, useMemo, useRef, useState, useSyncExternalStore, type ReactNode } from "react";
import { isAroniaError } from "@aronia-cms/client";
import type { AuthoringClient, AuthoringResult } from "@aronia-cms/client/authoring";
import type { PreviewChecker, PreviewResolver, Uploader } from "./api.js";
import type { AssistantClient } from "./assistant/wire.js";
import { AssistantProvider } from "./assistant/AssistantProvider.js";
import type { AdminConfig } from "./config.js";
import { I18nProvider, isUiLanguage, type UiLanguage } from "./i18n/i18n.js";
import { pickLanguage } from "./i18n/language.js";
import { LiveProvider } from "./live/LiveProvider.js";
import type { Favicons } from "./model/favicons.js";
import { FINISHED_STATES, readWorkingIn, writeWorkingIn } from "./model/workingIn.js";
import { isPerson, sameId, type ActorRef, type ChosenChangeset } from "./model/review.js";
import { previewTemplateOf, previewsAnywhere, readLastSite, writeLastSite } from "./model/site.js";
import { releaseContentModelSource, setContentModelSource } from "./pages/content/activeModel.js";

export { throughAgent } from "./model/review.js";
import type { Session, SessionToken } from "./session.js";

/** What every page uses: the session, the Authoring API client and the host's configuration. */
export interface AppServices {
  session: Session;
  api: AuthoringClient;
  config: AdminConfig;
  /** Sends the browser to another page of the host (the step-up page); a test passes a fake. */
  navigate: (url: string) => void;
  /** The browser's languages, most preferred first (`navigator.languages`); a test passes its own. */
  browserLanguages: readonly string[];
  /** Uploads a file (uploads.create as multipart); a test passes a fake. */
  upload: Uploader;
  /** Resolves a path the preview shows to its entry (the Query API with the pane's preview token); a test passes a fake. */
  resolvePreview: PreviewResolver;
  /** Whether a version overlay's preview token still reads (the review's, M24-B2); a test passes a fake. */
  checkPreview: PreviewChecker;
  /** The assistant's endpoints (M22); a test passes the fake host's. */
  assistant: AssistantClient;
  /** Sites' favicons, looked for once per origin for the page's life; a test or story passes its own, which fetch nothing. */
  favicons: Favicons;
}

const AppContext = createContext<AppServices | null>(null);

export function AppProvider({ services, children }: { services: AppServices; children: ReactNode }) {
  return <AppContext.Provider value={services}>{children}</AppContext.Provider>;
}

export function useApp(): AppServices {
  const services = useContext(AppContext);
  if (services === null) throw new Error("useApp needs an AppProvider.");
  return services;
}

/** The session's latest token answer (who is signed in, their step-up), re-rendering when it changes. */
export function useSessionInfo(): SessionToken | null {
  const { session } = useApp();
  return useSyncExternalStore(
    (listener) => session.subscribe(listener),
    () => session.info,
    () => session.info,
  );
}

export type Access = AuthoringResult<"access.mine">;

/**
 * What the actor may do (access.mine): read once and kept for a few minutes. A convenience for hiding what would be
 * refused; the core still checks every call.
 */
export function useAccess() {
  const { api } = useApp();
  return useQuery({ queryKey: ["access"], queryFn: () => api.call("access.mine"), staleTime: 5 * 60_000 });
}

/**
 * The same as the changeset one works in has it: for a person with a limited grant, where they may make something goes by its pages
 * and site settings. Until that is read, and where it can't be, what was known last holds.
 */
export function useAccessIn(changeset: string | null): { data: Access | undefined; isPending: boolean; error: Error | null } {
  const { api } = useApp();
  const client = useQueryClient();
  const { data, isPending, error } = useAccess();
  const limited = data !== undefined && [...data.sites.flatMap((s) => s.types), ...(data.unsited ?? [])].some((type) => type.create);
  const there = useQuery({
    // Under "content", so what changes the pages or the settings reads it again.
    queryKey: ["content", "access", changeset],
    enabled: limited && changeset !== null,
    queryFn: () => api.call("access.mine", { changeset }),
    staleTime: 30_000,
    // A list is drawn anew for each changeset, so the last answer is looked for among all of them.
    placeholderData: () =>
      client
        .getQueryCache()
        .findAll({ queryKey: ["content", "access"] })
        .filter((query) => query.state.data !== undefined)
        .sort((a, b) => b.state.dataUpdatedAt - a.state.dataUpdatedAt)[0]?.state.data as Access | undefined,
  });
  return { data: changeset === null ? data : (there.data ?? data), isPending, error };
}

/**
 * The client the admin itself acts as (a session token's), from access.mine. A person's work through the admin carries
 * it, so it isn't shown as "through an agent"; any other client is.
 */
export function useAdminClient(): string | null {
  return useAccess().data?.actor.client ?? null;
}

/**
 * Whether an actor is this person, in the admin: the one rule for "yours" and "you". An agent acting for them, with their
 * name, isn't.
 */
export function useIsMe(): (actor: ActorRef) => boolean {
  const person = useSessionInfo()?.user.id ?? null;
  const adminClient = useAdminClient();
  return useCallback((actor: ActorRef) => isPerson(actor, person, adminClient), [person, adminClient]);
}

/** Whether the actor may run an operation at all; true while access.mine is unknown (the core decides). */
export function mayRun(access: Access | undefined, operation: string): boolean {
  return access === undefined || access.operations.includes(operation);
}

/** Whether the list of people is for the actor: users.list needs users.manage (roles.manage alone sets roles through the API and CLI). A hint; the core decides. */
export function managesPeople(access: Access | undefined): boolean {
  return access !== undefined && access.permissions.includes("users.manage");
}

/** Whether everyone's connected apps are for the actor: connections.list with `all` needs tokens.manage. */
export function managesConnections(access: Access | undefined): boolean {
  return access !== undefined && access.permissions.includes("tokens.manage");
}

/** Whether the People section is for the actor: for its list of people, or for everyone's connected apps. */
export function showsPeople(access: Access | undefined): boolean {
  return managesPeople(access) || managesConnections(access);
}

/**
 * Whether the host has the statistics module (docs/spec/13-admin.md#statistics): access.mine names its operations. False
 * while access.mine is unknown, so nothing of it flashes on a host without it.
 */
export function showsStatistics(access: Access | undefined): boolean {
  return access !== undefined && access.operations.includes("statistics.findings");
}

/**
 * Whether the host has the forms package (docs/spec/13-admin.md#forms): access.mine names its operations. False
 * while access.mine is unknown, so nothing of it flashes on a host without it.
 */
export function showsForms(access: Access | undefined): boolean {
  return access !== undefined && access.operations.includes("forms.list");
}

/** The System section's tabs, each for whoever holds its permission (docs/spec/13-admin.md#system). */
export const SYSTEM_PERMISSIONS = { webhooks: "webhooks.manage", jobs: "jobs.run", handlers: "handlers.manage", events: "audit.read" } as const;

export type SystemTab = keyof typeof SYSTEM_PERMISSIONS;

/** The System tabs the actor may use, in order (a hint from access.mine; the core decides). */
export function systemTabs(access: Access | undefined): SystemTab[] {
  if (access === undefined) return [];
  return (Object.keys(SYSTEM_PERMISSIONS) as SystemTab[]).filter((tab) => access.permissions.includes(SYSTEM_PERMISSIONS[tab]));
}

/** Whether the System section is for the actor: whoever holds webhooks.manage, jobs.run, handlers.manage or audit.read. */
export function showsSystem(access: Access | undefined): boolean {
  return systemTabs(access).length > 0;
}

/** The UI language: the person's preference, else the browser's languages among the shipped ones, else English. */
export function useUiLanguage(): UiLanguage {
  const { config, browserLanguages } = useApp();
  const access = useAccess();
  const picked = pickLanguage(access.data?.preferences?.language ?? null, browserLanguages, config.languages);
  return isUiLanguage(picked) ? picked : "en";
}

const SITE_KEY = "aronia:site";
/** What the tab keeps for "All sites" (no site id is `*`). */
const ALL_SITES = "*";

function readStoredSite(): string | null {
  try {
    return sessionStorage.getItem(SITE_KEY);
  } catch {
    return null;
  }
}

function storeSite(value: string): void {
  try {
    sessionStorage.setItem(SITE_KEY, value);
  } catch {
    // Without storage the choice lasts until the page reloads.
  }
}

export interface SiteChoice {
  sites: AuthoringResult<"sites.list">["items"];
  /**
   * The site pages that work in one site use (the Content section, creating, a bare path, an entry without a site's
   * preview): the one chosen in this tab, else the open page's, else the last this person used on this device, else (with
   * "All sites") the last one chosen, else the first the person reads, else the first. Null until the sites are read (or with none).
   */
  site: string | null;
  /**
   * What lists follow (the Today tab, the Changesets list, Find): the chosen site, or null for "All
   * sites" (and with one site, whose lists need no filter, unless the host serves others the person's grants don't reach).
   * Null too while the site is only followed: what waits on another site isn't left out before the person chose one.
   */
  scope: string | null;
  /** Whether "All sites" is chosen (only for someone who reads more than one site). */
  allSites: boolean;
  /** Whether "All sites" may be chosen: the person reads more than one site (access.mine's `sites`). */
  mayChooseAll: boolean;
  /** Chooses a site, or null for "All sites". */
  setSite: (site: string | null) => void;
  /** The site of the page that was opened: the tab goes there, unless "All sites" was chosen in it. */
  follow: (site: string) => void;
  /**
   * Whether the choice is known (the sites read, and the person's access unless the tab chose one site): lists wait for
   * it, and so does Content, which shows a site's tree or the sites to choose from.
   */
  ready: boolean;
}

const SiteContext = createContext<SiteChoice>({ sites: [], site: null, scope: null, allSites: false, mayChooseAll: false, setSite: () => {}, follow: () => {}, ready: true });

/**
 * The site switcher's choice, remembered per tab (sessionStorage). Until the tab chooses, the site of the page opened last
 * in it, else the last one the person used on this device, else "All sites" for a person whose access reaches more than one
 * (access.mine's `sites`) and the first site they read for others. "All sites" is only ever chosen for someone who reads
 * several: a tab that kept it for someone who now reads one site shows that site.
 */
function SiteProvider({ children }: { children: ReactNode }) {
  const { api } = useApp();
  const access = useAccess();
  const sites = useQuery({ queryKey: ["sites"], queryFn: () => api.call("sites.list"), staleTime: 10 * 60_000 });
  const [stored, setStored] = useState<string | null>(readStoredSite);
  // The last site chosen, kept while "All sites" is (for pages that need one site).
  const [last, setLast] = useState<string | null>(() => (stored !== ALL_SITES ? stored : null));
  const user = useSessionInfo()?.user.id ?? null;
  const [followed, setFollowed] = useState<string | null>(null);
  // As it was when the tab opened: another tab's choice since is that tab's.
  const used = useMemo(() => readLastSite(user), [user]);
  const latest = useRef({ stored, user });
  latest.current = { stored, user };
  const setSite = useCallback((site: string | null) => {
    setStored(site ?? ALL_SITES);
    storeSite(site ?? ALL_SITES);
    if (site === null) return;
    setLast(site);
    writeLastSite(latest.current.user, site);
  }, []);
  const follow = useCallback((site: string) => {
    writeLastSite(latest.current.user, site);
    if (latest.current.stored === ALL_SITES) return;
    setFollowed(site);
    if (latest.current.stored === null) return;
    setStored(site);
    storeSite(site);
  }, []);
  const items = useMemo(() => sites.data?.items ?? [], [sites.data]);
  const readable = useMemo(() => (access.data?.sites ?? []).map((s) => s.site).filter((id) => items.some((s) => s.id === id)), [access.data, items]);
  const several = items.length > 1;
  // All sites only for someone whose access reaches several sites (decided once access.mine is in): the default when the
  // tab hasn't chosen, and kept when it chose it.
  const mayChooseAll = several && readable.length > 1;
  const guess = [followed, used].find((id) => id !== null && readable.includes(id)) ?? null;
  const allSites = mayChooseAll && (stored === ALL_SITES || (stored === null && guess === null));
  const chosen = stored === ALL_SITES ? (last ?? guess) : (stored ?? guess);
  const site = items.find((s) => s.id === chosen)?.id ?? readable[0] ?? items[0]?.id ?? null;
  // Someone whose grants reach only one of several sites has nothing to switch between, but their lists still follow it.
  const scope = allSites || (mayChooseAll && stored === null) || !(several || sites.data?.limited === true) ? null : site;
  const ready = sites.isFetched && (!several || access.isFetched || (stored !== null && stored !== ALL_SITES));
  const value = useMemo(() => ({ sites: items, site, scope, allSites, mayChooseAll, setSite, follow, ready }), [items, site, scope, allSites, mayChooseAll, setSite, follow, ready]);
  return <SiteContext.Provider value={value}>{children}</SiteContext.Provider>;
}

export function useSite(): SiteChoice {
  return useContext(SiteContext);
}

/** Whether any site has a preview address here (before the page to preview, and with it the site, is known). */
export function useAnyPreview(): boolean {
  const { sites } = useSite();
  return sites.some(previewsAnywhere);
}

/**
 * Where a site is previewed (sites.list's `preview`, a locale's own with a host per locale): a URL with `{token}`, or null
 * when the site has none here. Without a site, the chosen one's.
 */
export function usePreviewTemplate(site: string | null = null, locale: string | null = null): string | null {
  const { sites, site: chosen } = useSite();
  return previewTemplateOf(sites.find((s) => s.id === (site ?? chosen)), locale);
}

/** Where each site is previewed: a function from a site (and a locale of it) to its template with `{token}`, or null. */
export function usePreviewTemplates(): (site: string | null, locale?: string | null) => string | null {
  const { sites } = useSite();
  return useCallback((site: string | null, locale: string | null = null) => (site === null ? null : previewTemplateOf(sites.find((s) => s.id === site), locale)), [sites]);
}

/** Whether a site has a preview address here (any locale of it, with a host per locale). */
export function useHasPreview(): (site: string) => boolean {
  const { sites } = useSite();
  return useCallback((site: string) => previewsAnywhere(sites.find((s) => s.id === site)), [sites]);
}

/** An open form's check before the tab's edits go elsewhere: resolves whether the switch may go ahead. */
export type SwitchGuard = (next: string | null) => Promise<boolean>;

/** A changeset as `changesets.get` answers. */
export type ChangesetRecord = AuthoringResult<"changesets.get">;

export interface WorkingIn {
  /** The changeset this tab works in (docs/spec/13-admin.md#where-edits-go), or null for the shared draft. */
  changeset: string | null;
  /**
   * Switches where this tab's edits go. An open form is asked first (it writes what isn't written yet, and asks the
   * person when something still isn't saved); resolves whether the tab switched. `asked`: when approval of the changeset
   * was asked for, where the person could see that as they chose it.
   */
  setChangeset: (changeset: string | null, asked?: string | null) => Promise<boolean>;
  /** The changeset the person chose last, and the page they had open then. */
  chosen: { current: ChosenChangeset | null };
  /**
   * Follows the address without asking (a link that names a changeset, once the form there has let it go). The
   * changeset is read first, as one restored when the admin starts is (`checking`).
   */
  follow: (changeset: string | null) => void;
  /** Registers an open form's check for switching; returns what unregisters it. */
  guard: (check: SwitchGuard) => () => void;
  /** A changeset a write was refused for as no longer open (`changesetNotOpen`), until the tab switches. */
  closed: string | null;
  noteClosed: (changeset: string) => void;
  /** A published changeset the open form is leaving by itself, so nothing else is said of it. The form tells with `settle`. */
  settling: string | null;
  settle: (changeset: string | null) => void;
  /**
   * Whether the tab's changeset is still being read before it is used: one restored when the admin starts or followed
   * from an address, which the tab leaves for the shared draft when it is finished (published or abandoned).
   */
  checking: boolean;
  /**
   * Back to the shared draft from a changeset this person just scheduled, published or asked for approval of here: what
   * they write next is saved there. Nothing when the tab works elsewhere, or the open form keeps it.
   */
  leave: (finished: ChangesetRecord) => Promise<void>;
  /** The same without asking a form, where the tab works in it or not: the person came to an entry that was sent without, or their work went into it just now. False: the tab works in another changeset, and stays there. */
  stepOut: (sent: ChangesetRecord) => boolean;
  /** The open form went on in the shared draft by itself, as its changeset closed: the tab follows, and nobody is asked. */
  goShared: () => void;
  /** The changeset the tab left either way, for the notice that says so once (until dismissed or a switch). */
  left: ChangesetRecord | null;
  dismissLeft: () => void;
}

const WorkingInContext = createContext<WorkingIn>({
  changeset: null,
  setChangeset: () => Promise.resolve(true),
  chosen: { current: null },
  follow: () => {},
  guard: () => () => {},
  closed: null,
  noteClosed: () => {},
  settling: null,
  settle: () => {},
  checking: false,
  leave: () => Promise.resolve(),
  stepOut: () => false,
  goShared: () => {},
  left: null,
  dismissLeft: () => {},
});

/**
 * The working-in switch's choice, remembered per tab (sessionStorage; without storage, until the page reloads). A
 * changeset the tab didn't choose while the admin was open (restored when it starts, or named by an address it
 * follows) is read first: a finished one isn't taken up again; the tab goes back to the shared draft and says so once.
 * One the person schedules, publishes or asks for approval of here is left too (`leave`), and so is one that was sent when
 * they come to an entry it doesn't change (`stepOut`). While they work in a changeset, nothing else switches by itself: one
 * that closes under them gets a note (`WorkingInClosed`), but for an open form with something unsaved, or whose changeset was
 * published, which goes on in the shared draft (`goShared`).
 */
function WorkingInProvider({ children }: { children: ReactNode }) {
  const { api } = useApp();
  const [changeset, setState] = useState<string | null>(readWorkingIn);
  const [closed, setClosed] = useState<string | null>(null);
  const [settling, settle] = useState<string | null>(null);
  const [unchecked, setUnchecked] = useState<string | null>(changeset);
  const [left, setLeft] = useState<ChangesetRecord | null>(null);
  const current = useRef(changeset);
  const chosen = useRef<ChosenChangeset | null>(null);
  const guards = useRef<SwitchGuard[]>([]);
  const apply = useCallback((next: string | null) => {
    current.current = next;
    setState(next);
    setClosed(null);
    writeWorkingIn(next);
  }, []);
  const follow = useCallback(
    (next: string | null) => {
      if (next !== current.current) setLeft(null);
      apply(next);
      setUnchecked(next);
    },
    [apply],
  );
  const setChangeset = useCallback(
    async (next: string | null, asked: string | null = null) => {
      if (next === current.current) return true;
      for (const check of [...guards.current]) {
        if (!(await check(next))) return false;
      }
      chosen.current = next === null ? null : { changeset: next, entry: null, asked };
      apply(next);
      setUnchecked(null);
      setLeft(null);
      return true;
    },
    [apply],
  );
  const guard = useCallback((check: SwitchGuard) => {
    guards.current = [...guards.current, check];
    return () => {
      guards.current = guards.current.filter((g) => g !== check);
    };
  }, []);
  const leave = useCallback(
    async (finished: ChangesetRecord) => {
      if (sameId(current.current, finished.id) && (await setChangeset(null))) setLeft(finished);
    },
    [setChangeset],
  );
  const stepOut = useCallback(
    (sent: ChangesetRecord) => {
      if (current.current !== null) {
        if (!sameId(current.current, sent.id)) return false;
        follow(null);
      }
      setLeft(sent);
      return true;
    },
    [follow],
  );
  const goShared = useCallback(() => {
    apply(null);
    setUnchecked(null);
    setLeft(null);
  }, [apply]);
  const noteClosed = useCallback((id: string) => setClosed(id), []);
  const dismissLeft = useCallback(() => setLeft(null), []);
  const checking = unchecked !== null && unchecked === changeset;
  // The same query the switch reads the changeset with (`useWorkingChangeset`), read afresh here: one request, and the
  // decision is made on an answer from now, never on one kept from before.
  const check = useQuery({
    queryKey: ["changeset", unchecked, "get"],
    queryFn: ({ signal }) => api.call("changesets.get", { changeset: unchecked! }, { signal }),
    enabled: checking,
    staleTime: 0,
  });
  useEffect(() => {
    if (!checking || check.isFetching) return;
    if (check.data !== undefined) {
      // The query's key ties the answer to the changeset asked for (the host answers its id in canonical form, which an
      // address needn't use).
      if (FINISHED_STATES.includes(check.data.state)) {
        apply(null);
        setLeft(check.data);
      }
      setUnchecked(null);
    } else if (check.isError) {
      // A changeset that isn't there for the person isn't worked in: the tab goes back to the shared draft.
      if (isAroniaError(check.error, "not_found") && check.error.reason === "changeset") {
        apply(null);
      }
      setUnchecked(null);
    }
  }, [checking, check.isFetching, check.data, check.isError, apply]);
  const value = useMemo(
    () => ({ changeset, setChangeset, chosen, follow, guard, closed, noteClosed, settling, settle, checking, leave, stepOut, goShared, left, dismissLeft }),
    [changeset, setChangeset, follow, guard, closed, noteClosed, settling, checking, leave, stepOut, goShared, left, dismissLeft],
  );
  return <WorkingInContext.Provider value={value}>{children}</WorkingInContext.Provider>;
}

export function useWorkingIn(): WorkingIn {
  return useContext(WorkingInContext);
}

/** Everything the pages share below the query client: the UI language, the chosen site, live updates, where edits go and the assistant. */
export function AppRoot({ children }: { children: ReactNode }) {
  const lang = useUiLanguage();
  const { api } = useApp();
  const queries = useQueryClient();
  const source = useMemo(() => ({ queries, api, language: lang }), [queries, api, lang]);
  // Available to route preloads and link warming before their effects run; the query cache stays the one source of truth.
  setContentModelSource(source);
  useEffect(() => {
    setContentModelSource(source);
    return () => releaseContentModelSource(source);
  }, [source]);
  return (
    <I18nProvider lang={lang}>
      <SiteProvider>
        <LiveProvider>
          <WorkingInProvider>
            <AssistantProvider>{children}</AssistantProvider>
          </WorkingInProvider>
        </LiveProvider>
      </SiteProvider>
    </I18nProvider>
  );
}
