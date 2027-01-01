// The admin's page for a section from an admin extension (docs/plans/admin-sections.md, ADR 0047). One route serves
// every section, `/$section/$`: the extension's name is the first segment and the rest is the extension's own path.
// While the script loads (up to 10 seconds) a page with the section's title as its heading takes the focus and is
// announced. When the extension's first page shows, focus moves to its heading, unless the person moved it meanwhile.
// A script that is gone after an upgrade loads the admin again once per build (lazyPage's check). A failure gets a
// plain page under the section's title with Reload; another API version gets one without the button. A throw while
// drawing or in an effect gets the failure page, and the rest of the admin goes on.
import { Component, useCallback, useEffect, useLayoutEffect, useRef, useState, type ReactNode } from "react";
import { Dialog as AriaDialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import { useApp, useAccess } from "../../app.js";
import { Loading } from "../../components/Problem.js";
import { NotFound } from "../../components/Shell.js";
import { sectionShown, sectionTitle } from "../../components/sections.js";
import { Button } from "../../components/ui.js";
import { useDocumentTitle, useI18n } from "../../i18n/i18n.js";
import { upgraded } from "../../lazyPage.js";
import type { AdminExtensionConfig } from "../../config.js";
import { useExtension } from "../loader.js";
import { ADMIN_EXTENSIONS_API_VERSION } from "../runtime.js";
import { LeaveRequestContext, SectionNameContext, type LeaveRequest } from "./context.js";

/** The decoded path segments after the section's name. The router gives `_splat` decoded already. */
export function sectionPath(splat: string | undefined): string[] {
  if (!splat) return [];
  return splat.split("/").filter((part) => part.length > 0);
}

/** Focuses an element, making it programmatically focusable first. */
function focusHeading(element: HTMLElement | null): void {
  if (element === null) return;
  if (!element.hasAttribute("tabindex")) element.setAttribute("tabindex", "-1");
  element.focus();
}

/** Whether the admin itself had the focus (not something the person moved to). */
function adminHadFocus(allowed: HTMLElement | null): boolean {
  const active = document.activeElement;
  return active === null || active === document.body || active === allowed || active === document.getElementById("main");
}

function errorText(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}

export interface SectionPageProps {
  name: string;
  splat: string | undefined;
  search: Readonly<Record<string, string>>;
}

export function SectionPage({ name, splat, search }: SectionPageProps): ReactNode {
  const { config } = useApp();
  const { t, lang } = useI18n();
  const access = useAccess();
  const headingRef = useRef<HTMLHeadingElement | null>(null);
  const loggedVersion = useRef(false);
  const extension = config.extensions.find((entry) => entry.name === name && entry.section !== undefined);
  const section = extension?.section;
  const title = extension !== undefined && section !== undefined ? sectionTitle(section, lang, extension.name) : name;
  const wrongVersion = extension !== undefined && section !== undefined && extension.api !== ADMIN_EXTENSIONS_API_VERSION;
  useEffect(() => {
    if (!wrongVersion || extension === undefined || loggedVersion.current || !sectionShown(section!, access.data)) return;
    loggedVersion.current = true;
    console.error(`Admin extension '${extension.name}' section cannot be used: it was built for API ${extension.api}, and this admin provides API ${ADMIN_EXTENSIONS_API_VERSION}.`);
  }, [wrongVersion, extension, section, access.data]);
  if (extension === undefined || section === undefined) return <NotFound />;
  if (access.data === undefined) {
    if (access.isPending) return <SectionLoading title={title} headingRef={headingRef} focus />;
    return <NotFound />;
  }
  if (!sectionShown(section, access.data)) return <NotFound />;
  if (wrongVersion) {
    return (
      <SectionFailure
        title={title}
        message={t("section.failed.version", { api: extension.api, supported: ADMIN_EXTENSIONS_API_VERSION })}
        reload={false}
        headingRef={headingRef}
        focus
      />
    );
  }
  return <SectionHost key={extension.name} config={extension} title={title} path={sectionPath(splat)} search={search} />;
}

function SectionLoading({
  title,
  headingRef,
  focus = false,
}: {
  title: string;
  headingRef: { current: HTMLHeadingElement | null };
  focus?: boolean;
}): ReactNode {
  const { t } = useI18n();
  useDocumentTitle(title);
  useEffect(() => {
    if (focus && adminHadFocus(null)) focusHeading(headingRef.current);
  }, [focus, headingRef]);
  return (
    <div className="document" data-testid="section-loading">
      <h1 ref={headingRef} tabIndex={-1}>
        {title}
      </h1>
      <Loading label={t("common.loading")} />
    </div>
  );
}

function SectionFailure({
  title,
  message,
  reload,
  headingRef,
  focus = false,
}: {
  title: string;
  message: string;
  reload: boolean;
  headingRef: { current: HTMLHeadingElement | null };
  focus?: boolean;
}): ReactNode {
  const { t } = useI18n();
  useDocumentTitle(title);
  useEffect(() => {
    if (focus && adminHadFocus(null)) focusHeading(headingRef.current);
  }, [focus, headingRef]);
  return (
    <div className="document" data-testid="section-failed">
      <h1 ref={headingRef} tabIndex={-1}>
        {title}
      </h1>
      <p role="alert" data-testid="section-failed-message">
        {message}
      </p>
      {reload ? (
        <div className="buttons">
          <Button variant="primary" data-testid="section-reload" onPress={() => window.location.reload()}>
            {t("section.reload")}
          </Button>
        </div>
      ) : null}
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

function SectionHost({
  config,
  title,
  path,
  search,
}: {
  config: AdminExtensionConfig;
  title: string;
  path: readonly string[];
  search: Readonly<Record<string, string>>;
}): ReactNode {
  const { t } = useI18n();
  const state = useExtension(config);
  const [boundaryError, setBoundaryError] = useState<unknown>(null);
  const [failedShown, setFailedShown] = useState<string | null>(null);
  const [leaveRequest, setLeaveRequest] = useState<LeaveRequest | null>(null);
  const sectionRef = useRef<HTMLDivElement | null>(null);
  const loadingHeading = useRef<HTMLHeadingElement | null>(null);
  const failureHeading = useRef<HTMLHeadingElement | null>(null);
  const userMoved = useRef(false);
  const section = state.status === "ready" ? state.module.section : undefined;
  const noSection = state.status === "ready" && (section === undefined || typeof section.component !== "function");
  const ready = state.status === "ready" && !noSection && boundaryError === null;
  const reason = state.status === "failed" ? state.reason : null;

  // The person moved the focus (or interacted) while the script loaded: the extension's heading must not take it.
  useEffect(() => {
    if (state.status !== "loading") return;
    userMoved.current = false;
    const onUser = () => {
      userMoved.current = true;
    };
    document.addEventListener("pointerdown", onUser, true);
    document.addEventListener("keydown", onUser, true);
    document.addEventListener("touchstart", onUser, true);
    return () => {
      document.removeEventListener("pointerdown", onUser, true);
      document.removeEventListener("keydown", onUser, true);
      document.removeEventListener("touchstart", onUser, true);
    };
  }, [state.status, config.name]);

  // A script that is gone after an upgrade loads the admin again once for this build (lazyPage's check).
  useEffect(() => {
    if (reason === null) return;
    let live = true;
    void upgraded(window.location.pathname).then((reload) => {
      if (!live) return;
      if (reload) {
        window.location.reload();
        return;
      }
      setFailedShown(reason);
    });
    return () => {
      live = false;
    };
  }, [reason]);

  useEffect(() => {
    if (!noSection) return;
    console.error(`Admin extension '${config.name}' has no section of its own.`);
  }, [noSection, config.name]);

  const onBoundaryError = useCallback(
    (error: unknown) => {
      console.error(`Admin section '${config.name}' failed to render.`, error);
      setBoundaryError(error);
    },
    [config.name],
  );

  // The extension's first page: focus its heading, unless the person moved the focus meanwhile.
  useLayoutEffect(() => {
    if (!ready) return;
    if (userMoved.current) return;
    if (!adminHadFocus(loadingHeading.current)) return;
    focusHeading(sectionRef.current?.querySelector<HTMLElement>("h1") ?? null);
  }, [ready]);

  // A failure takes the focus only if the person has not moved it and the admin had it.
  const failed = boundaryError !== null || noSection || failedShown !== null;
  useLayoutEffect(() => {
    if (!failed) return;
    if (userMoved.current) return;
    if (!adminHadFocus(loadingHeading.current)) return;
    focusHeading(failureHeading.current);
  }, [failed]);

  if (boundaryError !== null) {
    return (
      <SectionFailure
        title={title}
        message={t("section.failed.render", { reason: errorText(boundaryError) })}
        reload
        headingRef={failureHeading}
        focus={false}
      />
    );
  }
  if (noSection) {
    return <SectionFailure title={title} message={t("section.failed.missing")} reload headingRef={failureHeading} focus={false} />;
  }
  if (failedShown !== null) {
    return (
      <SectionFailure
        title={title}
        message={t("section.failed.load", { reason: failedShown })}
        reload
        headingRef={failureHeading}
        focus={false}
      />
    );
  }
  if (ready) {
    const ExtensionComponent = section!.component;
    return (
      <SectionNameContext.Provider value={config.name}>
        <LeaveRequestContext.Provider value={{ request: leaveRequest, setRequest: setLeaveRequest }}>
          <SectionErrorBoundary key={config.name} onError={onBoundaryError}>
            <div ref={sectionRef} data-testid="section-root">
              <ExtensionComponent path={path} search={search} />
            </div>
          </SectionErrorBoundary>
          <LeaveQuestionDialog request={leaveRequest} />
        </LeaveRequestContext.Provider>
      </SectionNameContext.Provider>
    );
  }
  return <SectionLoading title={title} headingRef={loadingHeading} focus />;
}

/** The admin's own dialog for the question before leaving unsaved work. */
function LeaveQuestionDialog({ request }: { request: LeaveRequest | null }): ReactNode {
  if (request === null) return null;
  return (
    <ModalOverlay className="modal-overlay" isOpen onOpenChange={(open) => (open ? undefined : request.stay())}>
      <Modal className="modal">
        <AriaDialog role="alertdialog" className="dialog" data-testid="section-leave-dialog">
          <Heading slot="title" className="dialog-title">
            {request.texts.title}
          </Heading>
          <div className="dialog-body">
            <p>{request.texts.text}</p>
          </div>
          <div className="dialog-actions">
            <Button variant="primary" autoFocus onPress={request.stay} data-testid="section-leave-stay">
              {request.texts.stay}
            </Button>
            <Button variant="danger" onPress={request.leave} data-testid="section-leave-go">
              {request.texts.leave}
            </Button>
          </div>
        </AriaDialog>
      </Modal>
    </ModalOverlay>
  );
}
