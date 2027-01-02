// The admin's page for a section from an admin extension (ADR 0047, docs/spec/13-admin.md#extensions). One route serves
// every section, `/$section/$`: the extension's name is the first segment and the rest is the extension's own path.
// Until the extension draws its page, and when it can't, the page is a DocumentPage of the admin's with the section's title, so
// the heading stays where it is when the extension's own takes over. What went wrong in technical words is only in the console.
import { Link, useNavigate } from "@tanstack/react-router";
import { Component, useCallback, useContext, useEffect, useLayoutEffect, useRef, useState, type ReactNode } from "react";
import { useApp, useAccess } from "../../app.js";
import { DocumentPage } from "../../components/DocumentPage.js";
import { whenFocusIsLost } from "../../components/focus.js";
import { PANEL_BESIDE, ShellContext } from "../../components/frame.js";
import { LeaveQuestion } from "../../components/LeaveQuestion.js";
import { ProblemNotice } from "../../components/Problem.js";
import { NotFound } from "../../components/Shell.js";
import { useMediaQuery } from "../../editor/preview/layout.js";
import { sectionShown, sectionTitle } from "../../components/sections.js";
import { Button, Notice } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { upgraded } from "../../lazyPage.js";
import type { AdminExtensionConfig } from "../../config.js";
import { useExtension } from "../loader.js";
import { ADMIN_EXTENSIONS_API_VERSION } from "../version.js";
import { LeaveRequestContext, SectionNameContext, SectionNavigateContext, SectionPathContext, type LeaveRequest } from "./context.js";
import { CreateDialogs } from "./CreateDialogs.js";
import { sectionSplat } from "./path.js";
import { searchFromText } from "./search.js";
import { SectionLoading } from "./SectionLoading.js";

export { LOADING_SIGN_MS, SectionLoading } from "./SectionLoading.js";

/** How long the extension's first page has to draw a heading that can take the focus. */
const HEADING_TRIES = 40;
const HEADING_MS = 50;

const NO_LEAVE_TEXTS = { title: "", text: "", stay: "", leave: "" };
const noop = () => undefined;

/** The decoded path segments after the section's name. The router gives `_splat` decoded already. */
export function sectionPath(splat: string | undefined): string[] {
  if (!splat) return [];
  return splat.split("/").filter((part) => part.length > 0);
}

/** The page's heading, ready to take the focus. */
function headingIn(page: HTMLElement | null): HTMLElement | null {
  const heading = page?.querySelector<HTMLElement>("h1") ?? null;
  if (heading !== null && !heading.hasAttribute("tabindex")) heading.setAttribute("tabindex", "-1");
  return heading;
}

/** Whether the focus is nowhere a person put it. */
function focusIsFree(): boolean {
  const active = document.activeElement;
  return active === null || active === document.body || active === document.getElementById("main");
}

export interface SectionPageProps {
  name: string;
  splat: string | undefined;
  search: Readonly<Record<string, string>>;
}

export function SectionPage({ name, splat, search }: SectionPageProps): ReactNode {
  const { config } = useApp();
  const { lang, t } = useI18n();
  const access = useAccess();
  const extension = config.extensions.find((entry) => entry.name === name);
  const section = extension?.section;
  if (extension === undefined || section === undefined) return <NotFound />;
  const title = sectionTitle(section, lang, extension.name);
  if (access.isError && access.data === undefined) {
    return (
      <div data-testid="section-access-failed">
        <DocumentPage title={title}>
          <ProblemNotice error={access.error}>
            <div className="buttons">
              <Button onPress={() => void access.refetch()} data-testid="section-access-retry">
                {t("common.retry")}
              </Button>
            </div>
          </ProblemNotice>
        </DocumentPage>
      </div>
    );
  }
  const allowed = sectionShown(section, access.data);
  if (!allowed && !access.isPending) return <NotFound />;
  return <SectionHost key={extension.name} config={extension} allowed={allowed} title={title} path={splat ?? ""} search={search} />;
}

/** Why the section isn't there: `load` its script didn't come, `render` it threw, `version` it is for another API, `missing` its script has no section. */
export type SectionFailureKind = "load" | "render" | "version" | "missing";

/** What happened, what the person can do and whom to tell. `start`: the section's first page, where another of its pages failed. */
export function SectionFailure({ title, kind, start = null }: { title: string; kind: SectionFailureKind; start?: string | null }): ReactNode {
  const { t } = useI18n();
  const page = useRef<HTMLDivElement | null>(null);
  const closed = useRef(false);
  const wasCovered = useRef(false);
  const { picked, shown } = useContext(ShellContext).panel;
  const beside = useMediaQuery(PANEL_BESIDE);
  const covers = shown !== null && !beside;
  useEffect(() => {
    if (kind !== "render" || closed.current) return;
    closed.current = true;
    if (covers) wasCovered.current = true;
    picked();
  }, [kind, covers, picked]);
  // A render failure gives its heading the focus when the focus is free, once the panel that covered it has closed.
  // What had the focus may have gone with the section, a dialog of its own included. Elsewhere in the admin it stays.
  useEffect(() => {
    if (kind === "render" && covers) return;
    if (kind === "render" && wasCovered.current) {
      wasCovered.current = false;
      let tries = 0;
      let timer: ReturnType<typeof setTimeout> | undefined;
      const look = () => {
        if (focusIsFree()) {
          headingIn(page.current)?.focus();
          return;
        }
        if (tries++ < 20) timer = setTimeout(look, 25);
      };
      look();
      return () => clearTimeout(timer);
    }
    if (!focusIsFree()) return;
    if (document.activeElement?.id === "main") return void headingIn(page.current)?.focus();
    return whenFocusIsLost(() => headingIn(page.current));
  }, [kind, covers]);
  const again = kind === "load" || kind === "render";
  return (
    <div ref={page} data-testid="section-failed" data-kind={kind}>
      <DocumentPage title={title}>
        <Notice tone="danger" role="alert" title={t(again ? `section.failed.${kind}.title` : "section.failed.unusable.title")} testId="section-failed-message">
          <p>{t(`section.failed.${kind}.text`)}</p>
          {again ? (
            <div className="buttons">
              <Button variant="primary" data-testid="section-reload" onPress={() => window.location.reload()}>
                {t("pageError.reload")}
              </Button>
              {start === null ? null : (
                <Link to="/$section/$" params={{ section: start, _splat: "" }} search={{}} className="button button-secondary" data-testid="section-start">
                  {t("palette.goTo", { section: title })}
                </Link>
              )}
            </div>
          ) : null}
        </Notice>
      </DocumentPage>
    </div>
  );
}

interface BoundaryProps {
  children: ReactNode;
  onError: (error: unknown) => void;
}

/** Keeps a throw in an extension's render or effect from reaching the rest of the admin. */
class SectionErrorBoundary extends Component<BoundaryProps, { failed: boolean }> {
  override state = { failed: false };

  static getDerivedStateFromError(): { failed: boolean } {
    return { failed: true };
  }

  override componentDidCatch(error: unknown): void {
    this.props.onError(error);
  }

  override render(): ReactNode {
    return this.state.failed ? null : this.props.children;
  }
}

/** Says in the console, once, why a section can't be shown. */
function useReason(reason: string | null) {
  useEffect(() => {
    if (reason !== null) console.error(reason);
  }, [reason]);
}

function SectionHost({
  config,
  allowed,
  title,
  path,
  search,
}: {
  config: AdminExtensionConfig;
  /** False while it isn't known yet whether the person has the section: its script waits. */
  allowed: boolean;
  title: string;
  path: string;
  search: Readonly<Record<string, string>>;
}): ReactNode {
  const { t } = useI18n();
  const otherVersion = config.api !== ADMIN_EXTENSIONS_API_VERSION;
  const state = useExtension(allowed && !otherVersion ? config : null);
  const address = JSON.stringify([path, search]);
  // The address the section threw at: another page of it, or the same one come back to, gets a new try.
  const [thrownAt, setThrownAt] = useState<string | null>(null);
  const [notLoaded, setNotLoaded] = useState(false);
  const [leaveRequest, setLeaveRequest] = useState<LeaveRequest | null>(null);
  const [target, setTarget] = useState<{ splat: string; search: Record<string, unknown>; replace: boolean } | null>(null);
  const navigate = useNavigate();
  const lastLeave = useRef<LeaveRequest | null>(null);
  if (leaveRequest !== null) lastLeave.current = leaveRequest;
  const shownLeave = leaveRequest ?? lastLeave.current;
  const sectionRef = useRef<HTMLDivElement | null>(null);
  const userMoved = useRef(false);
  const Page = state.status === "ready" ? state.module.section?.component : undefined;
  const missing = state.status === "ready" && typeof Page !== "function";
  const ready = state.status === "ready" && !missing;
  const failed = state.status === "failed";

  // The blocker reads `unsaved` from the last render. Navigating after this render lets a handler that saved (and
  // cleared its unsaved flag) go without the leave question, while a page that is still unsaved still asks. The host
  // holds the target so that the page that called it may unmount first.
  useEffect(() => {
    if (target === null) return;
    let live = true;
    queueMicrotask(() => {
      if (!live) return;
      setTarget((current) => (current === target ? null : current));
      void navigate({ to: "/$section/$", params: { section: config.name, _splat: target.splat }, search: target.search as never, replace: target.replace });
    });
    return () => {
      live = false;
    };
  }, [navigate, config.name, target]);
  const go = useCallback((path: Parameters<typeof sectionSplat>[0], search: Parameters<typeof searchFromText>[0], options?: { replace?: boolean | undefined }) => {
    setTarget({ splat: sectionSplat(path), search: searchFromText(search), replace: options?.replace ?? false });
  }, []);

  // The section's name until its page gives the document one of its own: before the page's effects, which then win.
  useLayoutEffect(() => {
    document.title = `${title} · ${t("app.name")}`;
  }, [title, t]);

  // The person did something while the script loaded: the extension's heading must not take the focus.
  useEffect(() => {
    if (state.status !== "loading") return;
    userMoved.current = false;
    const onUser = () => {
      userMoved.current = true;
    };
    const acts = ["pointerdown", "keydown", "touchstart"] as const;
    for (const act of acts) document.addEventListener(act, onUser, true);
    return () => {
      for (const act of acts) document.removeEventListener(act, onUser, true);
    };
  }, [state.status]);

  // A script that is gone after an upgrade loads the admin again, once for this build (lazyPage's check).
  useEffect(() => {
    if (!failed) return;
    let live = true;
    void upgraded(window.location.pathname).then((reload) => {
      if (!live) return;
      if (reload) window.location.reload();
      else setNotLoaded(true);
    });
    return () => {
      live = false;
    };
  }, [failed]);

  useReason(allowed && otherVersion ? `Admin extension '${config.name}' section cannot be used: it was built for API ${config.api}, and this admin provides API ${ADMIN_EXTENSIONS_API_VERSION}.` : null);
  useReason(missing ? `Admin extension '${config.name}' has no section: its default export names no section.component, though the host declares one.` : null);

  useEffect(() => setThrownAt((at) => (at === address ? at : null)), [address]);
  const onThrow = useCallback(
    (error: unknown) => {
      console.error(`Admin section '${config.name}' failed to render.`, error);
      setThrownAt(address);
    },
    [config.name, address],
  );

  // The extension's first page: its heading gets the focus the loading page had, as soon as there is one.
  useLayoutEffect(() => {
    if (!ready || userMoved.current) return;
    let tries = 0;
    let timer: ReturnType<typeof setTimeout> | undefined;
    const look = () => {
      if (!focusIsFree()) return;
      const heading = headingIn(sectionRef.current);
      if (heading !== null) heading.focus();
      else if (tries++ < HEADING_TRIES) timer = setTimeout(look, HEADING_MS);
    };
    look();
    return () => clearTimeout(timer);
  }, [ready]);

  if (allowed && otherVersion) return <SectionFailure title={title} kind="version" />;
  if (missing) return <SectionFailure title={title} kind="missing" />;
  if (failed && notLoaded) return <SectionFailure title={title} kind="load" />;
  if (thrownAt === address) return <SectionFailure key={address} title={title} kind="render" start={address === '["",{}]' ? null : config.name} />;
  if (!ready || Page === undefined) return <SectionLoading title={title} />;
  const decodedPath = sectionPath(path);
  return (
    <SectionNavigateContext.Provider value={go}>
      <SectionNameContext.Provider value={config.name}>
        <SectionPathContext.Provider value={decodedPath}>
          <LeaveRequestContext.Provider value={{ request: leaveRequest, setRequest: setLeaveRequest }}>
            <SectionErrorBoundary onError={onThrow}>
              <CreateDialogs>
                <div ref={sectionRef} data-testid="section-root">
                  <Page path={decodedPath} search={search} />
                </div>
              </CreateDialogs>
            </SectionErrorBoundary>
            <LeaveQuestion
              isOpen={leaveRequest !== null}
              {...(shownLeave?.texts ?? NO_LEAVE_TEXTS)}
              onStay={shownLeave?.stay ?? noop}
              onLeave={shownLeave?.leave ?? noop}
              testId="section-leave"
            />
          </LeaveRequestContext.Provider>
        </SectionPathContext.Provider>
      </SectionNameContext.Provider>
    </SectionNavigateContext.Provider>
  );
}
