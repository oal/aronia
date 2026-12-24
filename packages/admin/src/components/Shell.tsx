import { Link, Outlet, useRouterState } from "@tanstack/react-router";
import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { ShellContext, type Crumb } from "./frame.js";
import { Button as AriaButton } from "react-aria-components";
import { useAccess, useWorkingIn } from "../app.js";
import { refusedProvider } from "../api.js";
import { useI18n } from "../i18n/i18n.js";
import { Icon, Mark } from "./icons.js";
import { SECTIONS, type SectionPath } from "./sections.js";
import { initials, PersonMenu, SignOutProblem, usePersonName, useSignOut } from "./PersonMenu.js";
import { SiteSwitcher } from "./SiteSwitcher.js";
import { WorkingInClosed, WorkingInLeft, WorkingInSwitch, useWorkingState } from "./WorkingIn.js";
import { GlobalSearch } from "./CommandPalette.js";
import { Button } from "./ui.js";
import { AssistantButton, AssistantPanel } from "../assistant/AssistantPanel.js";
import { useAssistant } from "../assistant/AssistantProvider.js";

export { initials } from "./PersonMenu.js";
export { useBreadcrumbs, useFoldedRail, type Crumb } from "./frame.js";

/** The section a path is in (the longest match), for the default breadcrumb. */
function sectionOf(pathname: string) {
  const path = pathname.replace(/^\/admin/, "") || "/";
  return [...SECTIONS].sort((a, b) => b.to.length - a.to.length).find((s) => (s.to === "/" ? path === "/" : path === s.to || path.startsWith(`${s.to}/`)));
}

/**
 * The frame of every page (docs/spec/13-admin.md#look-and-layout): a skip link; the blackberry sidebar with the mark, the site
 * switcher, the sections and the person at its foot (an icon rail when a page folds it; on a phone, the sections as a
 * tab bar at the bottom with More for the rest); the top line with the breadcrumbs, the working-in switch as the
 * changeset frame, global search and the assistant's button; the page itself in `main`; the assistant's panel docked on
 * the right when it is open (docs/spec/13-admin.md#the-assistant-m22).
 */
/** The routes drawn without the admin's frame. */
const BARE_ROUTES: ReadonlySet<string> = new Set(["/preview", "/changesets/$id/compare"]);

export function Shell() {
  // The full-screen preview (M22-A) and the compare route (M24) draw nothing of the admin's frame: the site and their bars only.
  // By the route drawn, not the address: as the person leaves, the address is the next page's while the preview is still
  // drawn, and putting the shell around it then would mount it a second time.
  const bare = useRouterState({ select: (s) => BARE_ROUTES.has(s.matches.at(-1)?.routeId ?? "") });
  if (bare) return <Outlet />;
  return (
    <Frame>
      <Outlet />
    </Frame>
  );
}

/** The frame around a page (the router's root renders it around the matched page). */
export function Frame({ children }: { children: ReactNode }) {
  const { t } = useI18n();
  const access = useAccess();
  const { changeset } = useWorkingIn();
  const { writable } = useWorkingState();
  const assistant = useAssistant();
  const [moreOpen, setMoreOpen] = useState(false);
  const [folds, setFolds] = useState(0);
  const [crumbs, setCrumbs] = useState<readonly Crumb[] | null>(null);
  const pathname = useRouterState({ select: (s) => s.location.pathname });
  // An entry opened at a field (`?field=`, a click in the preview) focuses that field itself.
  const namesField = useRouterState({ select: (s) => typeof (s.location.search as { field?: unknown }).field === "string" });
  const settled = useRouterState({ select: (s) => s.status === "idle" && !s.isLoading });
  const toggleRef = useRef<HTMLButtonElement>(null);
  const sheetRef = useRef<HTMLElement>(null);
  const mainRef = useRef<HTMLElement>(null);
  const firstPath = useRef(pathname);
  useEffect(() => setMoreOpen(false), [pathname]);
  useMainHeadingFocus(settled ? pathname : null, firstPath, mainRef, namesField);
  usePhoneMenu(moreOpen, setMoreOpen, toggleRef, sheetRef);
  const foldRail = useCallback(() => {
    setFolds((n) => n + 1);
    return () => setFolds((n) => n - 1);
  }, []);
  const controls = useMemo(() => ({ foldRail, setCrumbs }), [foldRail]);
  const sections = SECTIONS.filter((section) => section.shows?.(access.data) ?? true);
  const section = sectionOf(pathname);
  const trail: readonly Crumb[] = crumbs ?? (section ? [{ label: t(section.label) }] : []);
  // A page outside the sections' paths (an entry's editor) belongs to the section its first breadcrumb names.
  const owner = section ? null : (SECTIONS.find((s) => s.to === crumbs?.[0]?.to) ?? null);
  const current = section ?? owner;
  // The current section is only in the More sheet (People, Settings): More is marked current in the tab bar.
  const inSheet = current !== null && !current.phone;
  // Where edits go is the frame's colour: neutral for the shared draft, the changeset's teal, and attention once that
  // changeset no longer takes edits (its alert under the top line says so).
  const layer = changeset === null ? "shared" : writable ? "changeset" : "closed";
  return (
    <ShellContext.Provider value={controls}>
      <div className="app" data-rail={folds > 0 ? "folded" : undefined} data-layer={layer} data-assistant={assistant.open ? "open" : undefined}>
        <a className="skip-link" href="#main">
          {t("shell.skip")}
        </a>
        <aside className="app-rail" aria-label={t("shell.sidebar")}>
          <Link to="/" className="brand">
            <Mark />
            <span className="brand-name">{t("app.name")}</span>
          </Link>
          <SiteSwitcher className="rail-site" />
          <nav id="app-nav" className="app-nav" aria-label={t("shell.sections")}>
            <ul className="nav-list">
              {sections.map((s) => (
                <li key={s.to} className={s.phone ? undefined : "nav-extra"}>
                  <Link to={s.to} className="nav-link" activeOptions={{ exact: s.exact }} activeProps={{ "aria-current": "page" }} {...(owner?.to === s.to ? { "aria-current": "true" as const } : {})} title={folds > 0 ? t(s.label) : undefined}>
                    <Icon name={s.icon} />
                    <span className="nav-label">{t(s.label)}</span>
                  </Link>
                </li>
              ))}
            </ul>
            <AriaButton
              ref={toggleRef}
              className="nav-link nav-more"
              aria-expanded={moreOpen}
              aria-controls="app-more"
              {...(inSheet ? { "aria-current": "page" as const } : {})}
              onPress={() => setMoreOpen((open) => !open)}
            >
              <Icon name={moreOpen ? "close" : "more"} />
              <span className="nav-label">{t("shell.more")}</span>
            </AriaButton>
          </nav>
          <div className="rail-foot">
            <PersonMenu />
          </div>
        </aside>
        <div className="app-column">
          <header className="app-header">
            <Breadcrumbs crumbs={trail} />
            <div className="header-end">
              <WorkingInSwitch />
              <GlobalSearch />
              <AssistantButton />
            </div>
            <WorkingInClosed />
            <WorkingInLeft />
          </header>
          <RolesNotCounting />
          <main ref={mainRef} id="main" className="app-main" tabIndex={-1}>
            {children}
          </main>
        </div>
        <AssistantPanel />
        {moreOpen ? <MoreSheet ref={sheetRef} extra={sections.filter((s) => !s.phone)} /> : null}
      </div>
    </ShellContext.Provider>
  );
}

/**
 * Roles from an identity provider that don't count in this session, because the person's last sign-in through it is too long ago
 * (docs/spec/09-security.md#mapped-roles-and-connections): what is missing here, and the way to have it again. When nothing else lets them
 * in, access.mine itself is refused and names the provider. It is under the top line and not in it: the top line stays while the page scrolls,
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

/** Where the page is: the section (a link back) and the page. */
function Breadcrumbs({ crumbs }: { crumbs: readonly Crumb[] }) {
  const { t } = useI18n();
  if (crumbs.length === 0) return <span className="crumbs" />;
  return (
    <nav className="crumbs" aria-label={t("shell.breadcrumb")} data-testid="breadcrumbs">
      <ol className="crumbs-list">
        {crumbs.map((crumb, i) => {
          const last = i === crumbs.length - 1;
          return (
            <li key={i} className="crumb">
              {crumb.to && !last ? (
                <Link to={crumb.to} className="crumb-link">
                  {crumb.label}
                </Link>
              ) : (
                <span className={last ? "crumb-current" : undefined} aria-current={last ? "page" : undefined}>
                  {crumb.label}
                </span>
              )}
              {last ? null : (
                <span className="crumb-sep" aria-hidden="true">
                  /
                </span>
              )}
            </li>
          );
        })}
      </ol>
    </nav>
  );
}

/**
 * On a phone, More (the tab bar's last tab) opens a sheet over the page with what the bar leaves out: the site
 * switcher, the other sections (People, Settings) and the person, with Sign out.
 */
function MoreSheet({ ref, extra }: { ref: React.Ref<HTMLElement>; extra: readonly (typeof SECTIONS)[number][] }) {
  const { t } = useI18n();
  const { name, email } = usePersonName();
  const { signOut, problem } = useSignOut();
  return (
    <nav ref={ref} id="app-more" className="more-sheet" data-open="" aria-label={t("shell.more")}>
      <SiteSwitcher className="more-site" />
      <ul className="more-list">
        {extra.map((s) => (
          <li key={s.to}>
            <Link to={s.to} className="more-link" activeOptions={{ exact: s.exact }} activeProps={{ "aria-current": "page" }}>
              <Icon name={s.icon} />
              <span>{t(s.label)}</span>
            </Link>
          </li>
        ))}
      </ul>
      <div className="more-person">
        <span className="avatar" aria-hidden="true">
          {initials(name)}
        </span>
        <span className="person-text">
          <span className="person-name">{name}</span>
          {email ? <span className="person-detail">{email}</span> : null}
        </span>
        <Button size="sm" icon="signOut" onPress={() => void signOut()}>
          {t("shell.signOut")}
        </Button>
      </div>
      <SignOutProblem problem={problem} />
    </nav>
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
    let tries = 0;
    let timer: ReturnType<typeof setTimeout> | undefined;
    const focus = () => {
      const main = mainRef.current;
      if (!main) return;
      const heading = main.querySelector<HTMLElement>("h1");
      if (!heading && tries++ < 20) {
        timer = setTimeout(focus, 25);
        return;
      }
      const target = heading ?? main;
      if (heading && !heading.hasAttribute("tabindex")) heading.setAttribute("tabindex", "-1");
      target.focus();
    };
    focus();
    return () => clearTimeout(timer);
  }, [pathname, firstPath, mainRef, pageFocuses]);
}

/**
 * The phone's More sheet: opening it moves focus to its first control (the site switcher with two sites, else its first
 * link); Tab and Shift+Tab move between More and the sheet's controls; Escape or a press outside it closes it, and focus
 * goes back to the button that opened it (a press outside leaves focus where it lands, unless it landed nowhere).
 */
function usePhoneMenu(open: boolean, setOpen: (open: boolean) => void, toggleRef: { current: HTMLButtonElement | null }, sheetRef: { current: HTMLElement | null }) {
  useEffect(() => {
    if (!open) return;
    sheetRef.current?.querySelector<HTMLElement>("a, button")?.focus();
    const focusables = () => [...(sheetRef.current?.querySelectorAll<HTMLElement>("a[href], button:not([disabled])") ?? [])];
    const onKey = (event: KeyboardEvent) => {
      if (event.key === "Tab") {
        // The sheet sits apart from More in the page: Tab moves between them, so focus never leaves the open sheet for
        // the page behind it (More, then the sheet's controls, then More again).
        const all = focusables();
        const active = document.activeElement;
        const to =
          active === toggleRef.current
            ? event.shiftKey
              ? all[all.length - 1]
              : all[0]
            : (event.shiftKey && active === all[0]) || (!event.shiftKey && active === all[all.length - 1])
              ? toggleRef.current
              : undefined;
        if (to) {
          event.preventDefault();
          to.focus();
        }
        return;
      }
      if (event.key !== "Escape") return;
      event.preventDefault();
      setOpen(false);
      toggleRef.current?.focus();
    };
    const onPointer = (event: PointerEvent) => {
      const target = event.target as Node | null;
      if (target && (sheetRef.current?.contains(target) || toggleRef.current?.contains(target))) return;
      // A select's list floats outside the sheet (the site switcher's popover).
      if (target instanceof Element && target.closest(".popover")) return;
      setOpen(false);
      requestAnimationFrame(() => {
        if (document.activeElement === null || document.activeElement === document.body) toggleRef.current?.focus();
      });
    };
    document.addEventListener("keydown", onKey);
    document.addEventListener("pointerdown", onPointer);
    return () => {
      document.removeEventListener("keydown", onKey);
      document.removeEventListener("pointerdown", onPointer);
    };
  }, [open, setOpen, toggleRef, sheetRef]);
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

