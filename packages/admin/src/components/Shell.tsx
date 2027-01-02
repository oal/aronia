import { Link, Outlet, useRouter, useRouterState } from "@tanstack/react-router";
import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type ReactNode, type Ref, type RefObject } from "react";
import { useAccess, useSite, useWorkingIn } from "../app.js";
import { refusedProvider } from "../api.js";
import { CommentsProvider } from "../comments/CommentsProvider.js";
import { useAssistantIfAny } from "../assistant/AssistantProvider.js";
import { useWaitsWords } from "../assistant/Waits.js";
import { useI18n } from "../i18n/i18n.js";
import type { PageLoads } from "../lazyPage.js";
import type { PanelTab } from "../model/panel.js";
import { Bar } from "./Bar.js";
import { useFindKey } from "./CommandPalette.js";
import { NO_SLOTS, ShellContext, StagedContext, StagedTitleContext, type BarPlace, type BarSize, type Crumb, type PanelPlace, type Slots, type Staged } from "./frame.js";
import { useWaiting } from "../pages/today/reads.js";
import { FramePanel, usePanel, type PanelState } from "./FramePanel.js";
import { Icon } from "./icons.js";
import { useKeyboardRoom } from "./keyboard.js";
import { SignOutProblem, useSignOut } from "./PersonMenu.js";
import { useSections, type Section } from "./sections.js";
import { Toast } from "./Toast.js";
import { Button } from "./ui.js";
import { WorkingInClosed, WorkingInLeft, useWorkingState } from "./WorkingIn.js";

/** The section a path is in (the longest match), for the default breadcrumb. */
function sectionOf(pathname: string, sections: readonly Section[]) {
  const path = pathname.replace(/^\/admin/, "") || "/";
  return [...sections].sort((a, b) => b.to.length - a.to.length).find((s) => path === s.to || path.startsWith(`${s.to}/`));
}

/** Whether a path is `/admin` itself. */
const isStart = (pathname: string) => /^(?:\/admin)?\/?$/.test(pathname);

export function Shell() {
  return (
    <Frame>
      <Outlet />
    </Frame>
  );
}

/**
 * The frame of every page (docs/spec/13-admin.md#structure): the panel on the left, where a person picks; the stage, which
 * shows the page itself; and the bar at the foot, which says where they are and where edits go and holds the page's modes
 * and main action. The router's root renders it around the matched page.
 */
export function Frame({ children }: { children: ReactNode }) {
  const { t } = useI18n();
  const { changeset } = useWorkingIn();
  const { writable } = useWorkingState();
  const panel = usePanel();
  const [crumbs, setCrumbs] = useState<readonly Crumb[] | null>(null);
  const [plainPage, setPlain] = useState(false);
  const [staged, setStaged] = useState<Staged | null>(null);
  const [stagedTitle, setStagedTitle] = useState<string | null>(null);
  // The site is the opened page's. The person may choose another beside it, until they open another page.
  const { follow } = useSite();
  const stagedId = staged?.id ?? null;
  const stagedSite = staged?.site ?? null;
  useEffect(() => {
    if (stagedId !== null && stagedSite !== null) follow(stagedSite);
  }, [stagedId, stagedSite, follow]);
  const { slots, slotRef } = useSlots();
  const [taken, take] = useState(false);
  const [cleared, setCleared] = useState(0);
  const clearFilters = useCallback(() => setCleared((n) => n + 1), []);
  const [barSize, setBarSize] = useState<BarSize>("wide");
  useKeyboardRoom();
  const waiting = useWaiting(true);
  const find = useFindKey(panel);
  const findText = find.ask;
  const assistant = useAssistantIfAny();
  const waits = assistant?.waits ?? null;
  const waitsWords = useWaitsWords(assistant?.waitsUnseen ? waits : null);
  const pathname = useRouterState({ select: (s) => s.location.pathname });
  const sections = useSections();
  // An entry opened at a field (`?field=`, a click in the preview) focuses that field itself.
  const namesField = useRouterState({ select: (s) => typeof (s.location.search as { field?: unknown }).field === "string" });
  const settled = useRouterState({ select: (s) => s.status === "idle" && !s.isLoading });
  const toggleRef = useRef<HTMLButtonElement>(null);
  const panelRef = useRef<HTMLElement>(null);
  const mainRef = useRef<HTMLElement>(null);
  const barRef = useRef<HTMLElement>(null);
  const firstPath = useRef(pathname);
  useMainHeadingFocus(settled ? pathname : null, firstPath, mainRef, namesField);
  usePartKeys(panelRef, mainRef, barRef);
  useWarmLinks();
  useNarrowedPanel(panel, panelRef, toggleRef);
  const section = sectionOf(pathname, sections);
  // An extension's section says itself where its changes go: the switch has no say there, whether its page is a DocumentPage or not.
  const plain = plainPage || section?.extension !== undefined;
  const trail: readonly Crumb[] = crumbs ?? (section ? [{ label: section.label }] : []);
  // A page outside the sections' paths (an entry's editor) belongs to the section its first breadcrumb names.
  const owner = section ? null : (sections.find((s) => s.to === crumbs?.[0]?.to)?.to ?? null);
  // Where edits go is the frame's colour: neutral for the shared draft, the changeset's teal, and attention once that
  // changeset no longer takes edits (its alert over the bar says so). A page where nothing goes to a draft is neutral too.
  const layer = plain || changeset === null ? "shared" : writable ? "changeset" : "closed";
  // Over the page: nothing behind the panel takes the focus or a press until it closes. While the person points at the page
  // for the assistant, the panel gives way to its one line at the bottom, and the page takes the press.
  const pointing = panel.open && panel.tab === "assistant" && assistant?.pointer?.pointing === true;
  const covers = panel.open && !panel.beside && !pointing;
  const { setOpen } = panel;
  const close = useCallback(() => {
    setOpen(false);
    toggleRef.current?.focus();
  }, [setOpen]);
  const toggle = () => {
    if (panel.open) return close();
    setOpen(true);
    // Beside the page the focus stays on the button; over it, it goes to the panel's tab (the assistant's to its box).
    if (!panel.beside && panel.tab !== "assistant") requestAnimationFrame(() => panelRef.current?.querySelector<HTMLElement>(':scope:not([hidden]) [role="tab"][aria-selected="true"]')?.focus());
  };
  useClosingPanel(covers, pathname, setOpen, close);
  // One function for the panel's life: the tree in it isn't drawn again with every keystroke in a form.
  const latestCover = useRef({ covers, setOpen });
  latestCover.current = { covers, setOpen };
  const picked = useCallback(() => {
    if (!latestCover.current.covers) return;
    latestCover.current.setOpen(false);
    // To another page the focus goes to its heading; a pick that stays on the page leaves it nowhere, or for a moment still in
    // the panel that just closed.
    requestAnimationFrame(() => {
      const at = document.activeElement;
      if (at === null || at === document.body || panelRef.current?.contains(at)) mainRef.current?.focus();
    });
  }, []);
  const { lend, select } = panel;
  const latestSelect = useRef(select);
  latestSelect.current = select;
  const show = useCallback((tab: PanelTab, target?: string) => {
    latestSelect.current(tab, true);
    requestAnimationFrame(() => (document.getElementById(target ?? "") ?? panelRef.current?.querySelector<HTMLElement>('[role="tab"][aria-selected="true"]'))?.focus());
  }, []);
  const closePanel = useCallback(() => latestCover.current.setOpen(false), []);
  // On the page it was said on, until it is closed.
  const [lapsedAt, setLapsedAt] = useState<string | null>(null);
  const latestPath = useRef(pathname);
  latestPath.current = pathname;
  const lapsed = useCallback(() => setLapsedAt(latestPath.current), []);
  const shownTab = panel.open ? panel.tab : null;
  const controls = useMemo(
    () => ({ barSize, setCrumbs, setPlain, setStaged, setStagedTitle, slots, panel: { shown: shownTab, lend, show, close: closePanel, picked, taken, take, cleared, clearFilters }, findText, lapsed }),
    [barSize, slots, shownTab, lend, show, closePanel, picked, taken, take, cleared, clearFilters, findText, lapsed],
  );
  return (
    <ShellContext.Provider value={controls}>
      <CommentsProvider staged={staged}>
        <div className="app" data-layer={layer} data-panel={panel.open ? "open" : "closed"} data-pointing={pointing ? "" : undefined}>
          <a className="skip-link" href="#main" inert={covers}>
            {t("shell.skip")}
          </a>
          <div className="app-body">
            <StagedContext.Provider value={staged}>
              <StagedTitleContext.Provider value={stagedTitle}>
                <FramePanel ref={panelRef} panel={panel} waiting={waiting} owner={owner} onClose={close} onPick={picked} find={find} slotRef={slotRef} taken={taken} />
              </StagedTitleContext.Provider>
            </StagedContext.Provider>
            {covers ? <div className="panel-scrim" aria-hidden="true" onClick={close} data-testid="panel-scrim" /> : null}
            <Stage mainRef={mainRef} inert={covers}>
              {children}
            </Stage>
          </div>
          <Bar ref={barRef} crumbs={trail} plain={plain} panelOpen={panel.open} onTogglePanel={toggle} toggleRef={toggleRef} waits={waits} waiting={waiting.count} onSize={setBarSize} slotRef={slotRef} />
          <Toast message={lapsedAt === pathname ? { id: 1, text: t("stepUp.lapsed") } : null} onClose={() => setLapsedAt(null)} />
          {/* Said once when a turn ends out of sight; the panel says the rest while the person is there. */}
          <div className="visually-hidden" role="status" data-testid="assistant-waits">
            {waitsWords}
          </div>
        </div>
      </CommentsProvider>
    </ShellContext.Provider>
  );
}

/**
 * Warms a page's script when a pointer, focus or touch reaches a link to it, so it is usually there before the press.
 * Only the script is loaded: the upgrade check stays with the navigation itself.
 */
function useWarmLinks() {
  const router = useRouter();
  useEffect(() => {
    const warm = (event: Event) => {
      if (!(event.target instanceof Element)) return;
      const anchor = event.target.closest("a[href]");
      if (!(anchor instanceof HTMLAnchorElement)) return;
      if (anchor.target && anchor.target !== "_self") return;
      const url = new URL(anchor.href, window.location.href);
      if (url.origin !== window.location.origin) return;
      const base = router.basepath.replace(/\/$/, "");
      if (base && url.pathname !== base && !url.pathname.startsWith(`${base}/`)) return;
      const pathname = base ? url.pathname.slice(base.length) || "/" : url.pathname;
      const [routes, params] = router.getMatchedRoutes(pathname);
      for (const route of routes) {
        const component = route.options.component as unknown as PageLoads | undefined;
        component?.warm?.(params);
      }
    };
    const events = ["pointerover", "mouseover", "focusin", "touchstart"] as const;
    for (const name of events) document.addEventListener(name, warm, { passive: name !== "focusin" });
    return () => {
      for (const name of events) document.removeEventListener(name, warm);
    };
  }, [router]);
}

/** The elements a page fills (BarSlot, PanelSlot), and the ref that takes each of them. */
function useSlots(): { slots: Slots; slotRef: (place: BarPlace | PanelPlace) => (el: HTMLElement | null) => void } {
  const [slots, setSlots] = useState<Slots>(NO_SLOTS);
  const refs = useMemo(() => {
    const take = (place: BarPlace | PanelPlace) => (el: HTMLElement | null) => setSlots((now) => (now[place] === el ? now : { ...now, [place]: el }));
    return { modes: take("modes"), state: take("state"), action: take("action"), site: take("site"), today: take("today") };
  }, []);
  const slotRef = useCallback((place: BarPlace | PanelPlace) => refs[place], [refs]);
  return { slots, slotRef };
}

/** The page itself, with what the frame has to say about it: roles that don't count above it, a changeset that closed or was left below. */
export function Stage({ mainRef, inert = false, children }: { mainRef?: Ref<HTMLElement>; inert?: boolean; children: ReactNode }) {
  return (
    <div className="stage" inert={inert}>
      <RolesNotCounting />
      <main ref={mainRef} id="main" className="app-main" tabIndex={-1}>
        {children}
      </main>
      <div className="stage-notes">
        <WorkingInClosed />
        <WorkingInLeft />
      </div>
    </div>
  );
}

/**
 * Roles from an identity provider that don't count in this session, because the person's last sign-in through it is too long ago
 * (docs/spec/09-security.md#mapped-roles-and-connections): what is missing here, and the way to have it again. When nothing else lets them
 * in, access.mine itself is refused and names the provider. It is over the page and not over the bar: the bar stays while the page scrolls,
 * and a small window has no room for both (packages/admin/DESIGN.md, Layout). The routes without the frame show it where they have nothing to show.
 */
export function RolesNotCounting() {
  const { t } = useI18n();
  const access = useAccess();
  const { signOut, problem } = useSignOut();
  const from = access.data ? (access.data.signInAgain ?? []) : refusedProvider(access.error);
  if (from.length === 0) return null;
  return (
    <div className="roles-notice">
      {from.map(({ provider, removed }) => (
        <div key={`${provider}:${removed ? "removed" : ""}`} className="working-closed" role="status" data-testid="roles-not-counting">
          <Icon name="alert" />
          <p className="working-closed-text">
            <strong>{t(removed ? "roles.removed.title" : "roles.signInAgain.title", { provider })}</strong> {t(removed ? "roles.removed" : "roles.signInAgain", { provider })}
          </p>
          {removed ? null : (
            <Button size="sm" variant="primary" onPress={() => void signOut()}>
              {t("roles.signInAgain.action")}
            </Button>
          )}
        </div>
      ))}
      <SignOutProblem problem={problem} />
    </div>
  );
}

/**
 * After a route change (not the first page), focus goes to the new page's main heading, so a screen reader announces
 * where the person is and the keyboard starts at the page, not at the link they followed. A page still loading has no
 * heading yet: focus waits a moment for it, then settles on `main`. Not when the page focuses something itself (an
 * entry opened at a field), nor when focus is in a frame (a page followed from the editor's preview).
 */
function useMainHeadingFocus(pathname: string | null, firstPath: { current: string | null }, mainRef: { current: HTMLElement | null }, pageFocuses: boolean) {
  useEffect(() => {
    // Null while the router is still on its way to the new page (the old page's heading is still there).
    if (pathname === null || firstPath.current === pathname) return;
    firstPath.current = null;
    // The page moves focus itself (an entry opened at a field): the heading would take it from the field.
    if (pageFocuses) return;
    // The person is in a frame (the editor following a page they went to in its preview): focus stays there.
    if (document.activeElement instanceof HTMLIFrameElement) return;
    // Nor from Find, opened again while the page was on its way.
    if (document.activeElement?.closest(".find-box")) return;
    // Nor from a comment's thread, which goes on from one page to the next.
    if (document.activeElement?.closest("[data-comment-thread]")) return;
    let tries = 0;
    let timer: ReturnType<typeof setTimeout> | undefined;
    const focus = () => {
      const main = mainRef.current;
      if (!main || document.activeElement?.closest("[data-comment-thread]")) return;
      const heading = main.querySelector<HTMLElement>("h1");
      if (!heading && tries++ < 20) {
        timer = setTimeout(focus, 25);
        return;
      }
      // A list come back to has the row that was opened (useCameFrom).
      const target = main.querySelector<HTMLElement>("[data-came-from]") ?? heading ?? main;
      if (target === heading && !heading.hasAttribute("tabindex")) heading.setAttribute("tabindex", "-1");
      target.focus();
    };
    focus();
    return () => clearTimeout(timer);
  }, [pathname, firstPath, mainRef, pageFocuses]);
}

/**
 * While the panel lies over the page: Escape closes it, and so does another page showing (the person's menu and Find
 * go to pages without a link in the panel).
 */
function useClosingPanel(covers: boolean, pathname: string, setOpen: (open: boolean) => void, close: () => void) {
  const latest = useRef({ covers, setOpen, close });
  latest.current = { covers, setOpen, close };
  const shownAt = useRef(pathname);
  useEffect(() => {
    if (shownAt.current === pathname) return;
    const from = shownAt.current;
    shownAt.current = pathname;
    // `/admin` goes on to the site's first page by itself: a panel opened meanwhile stays.
    if (!isStart(from) && latest.current.covers) latest.current.setOpen(false);
  }, [pathname]);
  useEffect(() => {
    if (!covers) return;
    const onKey = (event: KeyboardEvent) => {
      // A menu or a dialog opened from the panel takes its own Escape.
      if (event.key !== "Escape" || event.defaultPrevented || floats(event.target)) return;
      event.preventDefault();
      latest.current.close();
    };
    document.addEventListener("keydown", onKey);
    return () => document.removeEventListener("keydown", onKey);
  }, [covers]);
}

/** A window made narrower (or zoomed) closes the panel that stood beside the page: focus in it goes to the button that opens it. */
function useNarrowedPanel(panel: PanelState, panelRef: RefObject<HTMLElement | null>, toggleRef: RefObject<HTMLElement | null>) {
  const was = useRef(panel);
  useLayoutEffect(() => {
    const before = was.current;
    was.current = panel;
    if (before.open && !panel.open && before.beside && !panel.beside && panelRef.current?.contains(document.activeElement)) toggleRef.current?.focus();
  });
}

/** Whether something floats over the frame where the key was pressed (a dialog, a menu): drawn outside `.app`. */
function floats(target: EventTarget | null): boolean {
  return target instanceof Element && target !== document.body && target.closest(".app") === null;
}

const FOCUSABLE = 'a[href], button:not([disabled]), input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex="0"]';

/** The entry's drawer, while it is open: it is inside the page, and a part of its own. */
const DRAWER = ".editor-drawer:not([hidden])";

/**
 * F6 goes to the frame's next part (the panel, the page, the bar, the entry's drawer) and Shift+F6 to the one before,
 * past a part that is closed or covered. A part takes the focus where it last had it, else at its first control, the page
 * at its heading.
 */
function usePartKeys(panel: RefObject<HTMLElement | null>, main: RefObject<HTMLElement | null>, bar: RefObject<HTMLElement | null>) {
  useEffect(() => {
    const last = new Map<HTMLElement, HTMLElement>();
    const parts = () => [panel.current, main.current, bar.current, main.current?.querySelector<HTMLElement>(DRAWER) ?? null];
    // The innermost part a node is in: the drawer's rather than the page's around it.
    const partOf = (node: EventTarget | null) => parts().findLastIndex((part) => node instanceof Node && part !== null && part.contains(node));
    const onFocus = (event: FocusEvent) => {
      const part = parts()[partOf(event.target)];
      if (part && event.target instanceof HTMLElement) last.set(part, event.target);
    };
    const focus = (part: HTMLElement): boolean => {
      const before = last.get(part);
      const candidates = [before && part.contains(before) ? before : null, part.querySelector<HTMLElement>("h1[tabindex]"), part.querySelector<HTMLElement>('[role="tab"][aria-selected="true"]'), part.matches("main") ? part : null, ...part.querySelectorAll<HTMLElement>(FOCUSABLE)];
      const page = part.matches("main");
      // The drawer over the page: the page has nothing to give the focus to.
      if (page && part.querySelector(".editor-stage[inert]") !== null) return false;
      return candidates.some((el) => {
        if (el === null || el.closest("[hidden], [inert]") !== null || (page && el.closest(DRAWER) !== null)) return false;
        el.focus();
        return document.activeElement === el;
      });
    };
    const onKey = (event: KeyboardEvent) => {
      if (event.key !== "F6" || event.defaultPrevented || event.ctrlKey || event.altKey || event.metaKey || floats(event.target)) return;
      event.preventDefault();
      const all = parts();
      const step = event.shiftKey ? -1 : 1;
      // From outside every part (the page just loaded): forwards to the first, backwards to the last.
      const from = partOf(document.activeElement);
      const at = from < 0 ? (event.shiftKey ? 0 : -1) : from;
      for (let i = 1; i <= all.length; i++) {
        const part = all[(at + step * i + all.length * 2) % all.length];
        if (part && part.closest("[inert]") === null && focus(part)) return;
      }
    };
    document.addEventListener("focusin", onFocus);
    document.addEventListener("keydown", onKey);
    return () => {
      document.removeEventListener("focusin", onFocus);
      document.removeEventListener("keydown", onKey);
    };
  }, [panel, main, bar]);
}

/** A path under /admin the router doesn't know. */
export function NotFound() {
  const { t } = useI18n();
  return (
    <section className="not-found">
      <h1>{t("notFound.title")}</h1>
      <p>{t("notFound.text")}</p>
      <p>
        <Link to="/" className="text-link">
          {t("notFound.home")}
        </Link>
      </p>
    </section>
  );
}

