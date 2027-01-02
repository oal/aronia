// The admin's own components, exposed to extension sections (ADR 0047, docs/spec/13-admin.md#extensions). Each
// wrapper keeps the admin's look and behavior; the props are the extension contract's own.
import { createContext, Fragment, useContext, useId, useRef, type ReactNode } from "react";
import { createPortal } from "react-dom";
import { Dialog as AriaDialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import type {
  BadgeProps,
  DialogProps,
  DocumentCrumb,
  DocumentPageProps,
  DocumentPartProps,
  DrawerProps,
  EmptyDocumentProps,
  IconProps,
  LoadingProps,
  ProblemNoticeProps,
  SectionTab,
  SectionTabsProps,
  SiteNameProps,
  TextAreaFieldProps,
  ToastProps,
} from "@aronia-cms/admin-extensions";
import { useApp, useSite } from "../../app.js";
import { DocumentPage as AdminDocumentPage, DocumentPart as AdminDocumentPart, EmptyDocument as AdminEmptyDocument, useCurrentTabInView } from "../../components/DocumentPage.js";
import { sectionTitle } from "../../components/sections.js";
import { Icon as AdminIcon, type IconName } from "../../components/icons.js";
import { Loading as AdminLoading, ProblemNotice as AdminProblemNotice } from "../../components/Problem.js";
import { NotFound as AdminNotFound } from "../../components/Shell.js";
import { SiteMark } from "../../components/SiteMark.js";
import { Toast as AdminToast } from "../../components/Toast.js";
import {
  Badge as AdminBadge,
  Button as AdminButton,
  EmptyState,
  TextAreaField as AdminTextAreaField,
} from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { siteLabelOf } from "../../model/site.js";
import { SectionNameContext } from "../sections/context.js";
import { SectionLink, useSectionPath } from "../sections/runtime.js";
import { useOpenDrawer, useOverlayFocus } from "./focus.js";

/** The admin's badge: a small label with a tone. */
export function Badge({ tone, children, testId }: BadgeProps): ReactNode {
  return (
    <AdminBadge {...(tone !== undefined ? { tone } : {})} {...(testId !== undefined ? { testId } : {})}>
      {children}
    </AdminBadge>
  );
}

/** The admin's text area, with its label, description and error. */
export function TextAreaField({
  label,
  value,
  onChange,
  description,
  errorMessage,
  isInvalid,
  isRequired,
  isDisabled,
  maxLength,
  rows,
  autoFocus,
}: TextAreaFieldProps): ReactNode {
  return (
    <AdminTextAreaField
      label={label}
      value={value}
      onChange={onChange}
      {...(description !== undefined ? { description } : {})}
      {...(errorMessage !== undefined ? { errorMessage } : {})}
      {...(isInvalid !== undefined ? { isInvalid } : {})}
      {...(isRequired !== undefined ? { isRequired } : {})}
      {...(isDisabled !== undefined ? { isDisabled } : {})}
      {...(maxLength !== undefined ? { maxLength } : {})}
      {...(rows !== undefined ? { rows } : {})}
      {...(autoFocus !== undefined ? { autoFocus } : {})}
    />
  );
}

/** The admin's quiet loading line, announced politely. */
export function Loading({ label }: LoadingProps): ReactNode {
  return <AdminLoading label={label} />;
}

/** A problem as the admin draws it: what happened, what to do and any links it carries. */
export function ProblemNotice({ error, children }: ProblemNoticeProps): ReactNode {
  return <AdminProblemNotice error={error}>{children}</AdminProblemNotice>;
}

/** The admin's icon, by name. */
export function Icon({ name }: IconProps): ReactNode {
  return <AdminIcon name={name as IconName} />;
}

/** A site's name in the UI language, with its mark before it. Nothing while the sites are not read. */
export function SiteName({ site }: SiteNameProps): ReactNode {
  const { sites, ready } = useSite();
  const { lang } = useI18n();
  if (site === null || !ready) return null;
  const found = sites.find((entry) => entry.id === site);
  const label = siteLabelOf(sites, site, lang);
  return (
    <span className="site-name">
      {found !== undefined ? <SiteMark site={found} label={label} size="chip" /> : null}
      {label}
    </span>
  );
}

/** Whether what is drawn here is in a part's card already. */
export const InCardContext = createContext(false);

/** The name of the extension's section shown now, which a section's page is drawn in. */
function useSection(): string {
  const section = useContext(SectionNameContext);
  if (section.length === 0) throw new Error("DocumentPage and SectionTabs can only be used inside an admin section.");
  return section;
}

/** The section's title in the admin's UI language, from the host's config. */
function useSectionTitle(section: string): string {
  const { config } = useApp();
  const { lang } = useI18n();
  const extension = config.extensions.find((entry) => entry.name === section);
  return extension?.section === undefined ? section : sectionTitle(extension.section, lang, extension.name);
}

/** A document page: its heading, its place in the bar and its main action, then what it shows. */
export function DocumentPage({ title, trail, description, badge, tools, mainAction, children }: DocumentPageProps): ReactNode {
  const section = useSection();
  const path = useSectionPath(section);
  const titleOfSection = useSectionTitle(section);
  // The section's title is the trail's first step, linked to the section's first page; on that page it is already the heading.
  const steps: readonly DocumentCrumb[] = [
    ...(path.length > 0 ? [{ label: titleOfSection, path: [] }] : []),
    ...(trail ?? []),
  ];
  const crumbs = steps.map((crumb) =>
    crumb.path === undefined
      ? { label: crumb.label }
      : { label: crumb.label, section, path: crumb.path, ...(crumb.search !== undefined ? { search: crumb.search } : {}) },
  );
  return (
    <AdminDocumentPage
      title={title}
      trail={crumbs}
      lede={description}
      mark={badge}
      tools={tools}
      action={
        mainAction !== undefined && mainAction !== null ? (
          <>
            {mainAction}
            {/* Tells the bar whose action it is, without standing between the slot and its button. */}
            <span className="bar-part extension-main-action" hidden />
          </>
        ) : null
      }
    >
      {children}
    </AdminDocumentPage>
  );
}

/** A part of a document in a card, under its own heading. */
export function DocumentPart({ id, title, description, badge, tools, bare = false, children }: DocumentPartProps): ReactNode {
  const ownId = useId();
  return (
    <AdminDocumentPart id={id ?? ownId} title={title} text={description} mark={badge} tools={tools} bare={bare}>
      <InCardContext value={!bare}>{children}</InCardContext>
    </AdminDocumentPart>
  );
}

/** What a page says when it has nothing to show: why, in a card, or in the card it is already in. */
export function EmptyDocument({ icon, title, children }: EmptyDocumentProps): ReactNode {
  const inCard = useContext(InCardContext);
  if (inCard) {
    return (
      <div data-testid="document-empty">
        <EmptyState icon={icon as IconName} title={title}>
          {children}
        </EmptyState>
      </div>
    );
  }
  return (
    <AdminEmptyDocument icon={icon as IconName} title={title}>
      {children}
    </AdminEmptyDocument>
  );
}

/** The admin's "not found" page. */
export function NotFound(): ReactNode {
  return <AdminNotFound />;
}

/** The index of the tab shown at `path`: the exact match or the longest one the path is below, else none. */
function currentTab(tabs: readonly SectionTab[], path: readonly string[]): number {
  let found = -1;
  let length = -1;
  tabs.forEach((tab, index) => {
    const tabPath = tab.path ?? [];
    if (tabPath.length > path.length || !tabPath.every((segment, at) => segment === path[at])) return;
    if (tab.exact === true && tabPath.length !== path.length) return;
    if (tabPath.length > length) {
      found = index;
      length = tabPath.length;
    }
  });
  return found;
}

/** A section's tabs, with counts, linked into the extension's own section. The current one follows the address, not the search. */
export function SectionTabs({ label, tabs }: SectionTabsProps): ReactNode {
  const { number } = useI18n();
  const nav = useRef<HTMLElement>(null);
  const section = useSection();
  const path = useSectionPath(section);
  const current = currentTab(tabs, path);
  useCurrentTabInView(nav, current, tabs.length);
  return (
    <nav ref={nav} className="tabs extension-tabs" aria-label={label} data-testid="section-tabs">
      {tabs.map((tab, index) => (
        <Fragment key={`${tab.label}-${index}`}>
          <SectionLink
            path={tab.path ?? []}
            search={tab.search ?? {}}
            className="tab"
            trackActive={false}
            {...(index === current ? { "aria-current": "page" as const } : {})}
            {...(tab.testId !== undefined ? { "data-testid": tab.testId } : {})}
          >
            {tab.label}
            {tab.count !== undefined && tab.count !== null ? (
              <span className="tab-count" data-testid={tab.testId !== undefined ? `${tab.testId}-count` : undefined}>
                {number(tab.count)}
              </span>
            ) : null}
          </SectionLink>
        </Fragment>
      ))}
    </nav>
  );
}

/**
 * The admin's toast, in its place, announced. The page's live region stays mounted, empty while a drawer is open, so a
 * toast said as the drawer closes is announced in it. While a drawer is open the toast is also drawn in the drawer,
 * wherever the section draws it: in sight, in the Tab order, and no press outside the drawer.
 */
export function Toast({ message, onClose }: ToastProps): ReactNode {
  const drawer = useOpenDrawer();
  const page = <AdminToast message={drawer === null ? message : null} onClose={onClose} />;
  if (drawer === null) return page;
  return (
    <>
      {page}
      {createPortal(
        // React passes a portal's keys to where the toast was drawn, not to the drawer.
        <div
          className="extension-toast"
          onKeyDown={(event) => {
            if (event.key !== "Escape") return;
            event.stopPropagation();
            drawer.dismiss();
          }}
        >
          <AdminToast message={message} onClose={onClose} />
        </div>,
        drawer.element,
      )}
    </>
  );
}

/** What a Dialog and a Drawer share: over the page, closed by Escape or a press outside unless it must stay. */
function Overlay({ className, modalClassName, onClose, isDismissable, children }: { className: string; modalClassName: string; onClose: () => void; isDismissable: boolean; children: ReactNode }) {
  return (
    <ModalOverlay
      className={className}
      isOpen
      onOpenChange={(open) => {
        if (!open) onClose();
      }}
      isDismissable={isDismissable}
      isKeyboardDismissDisabled={!isDismissable}
    >
      <Modal className={modalClassName}>{children}</Modal>
    </ModalOverlay>
  );
}

/** The admin's dialog, over the page (or over a drawer), drawn while it is mounted. */
export function Dialog({ title, children, actions, onClose, role = "dialog", testId, isDismissable = true }: DialogProps): ReactNode {
  const dialog = useRef<HTMLElement>(null);
  useOverlayFocus(dialog, "dialog", () => {
    if (isDismissable) onClose();
  });
  return (
    <Overlay className="modal-overlay" modalClassName="modal extension-modal" onClose={onClose} isDismissable={isDismissable}>
      <AriaDialog ref={dialog} role={role} className="dialog" data-testid={testId}>
        <Heading slot="title" className="dialog-title">
          {title}
        </Heading>
        {children !== undefined && children !== null ? <div className="dialog-body">{children}</div> : null}
        {actions !== undefined && actions !== null ? <div className="dialog-actions">{actions}</div> : null}
      </AriaDialog>
    </Overlay>
  );
}

/** The admin's drawer, from the page's edge, drawn while it is mounted. */
export function Drawer({ title, description, actions, labelledBy, children, onClose, testId, isDismissable = true }: DrawerProps): ReactNode {
  const { t } = useI18n();
  const dialog = useRef<HTMLElement>(null);
  useOverlayFocus(dialog, "drawer", () => {
    if (isDismissable) onClose();
  });
  return (
    <Overlay className="modal-overlay drawer-overlay" modalClassName="drawer extension-drawer" onClose={onClose} isDismissable={isDismissable}>
      {labelledBy !== undefined ? (
        <AriaDialog ref={dialog} className="extension-drawer-bare" aria-labelledby={labelledBy} data-testid={testId}>
          {children}
        </AriaDialog>
      ) : (
        <AriaDialog ref={dialog} className="extension-drawer-dialog" data-testid={testId}>
          <header className="panel-header extension-drawer-head">
            <div className="extension-drawer-heading">
              <Heading slot="title" className="panel-title">
                {title}
              </Heading>
              {description !== undefined && description !== null ? <p className="extension-drawer-description">{description}</p> : null}
            </div>
            <AdminButton
              size="sm"
              variant="quiet"
              icon="close"
              aria-label={t("common.close")}
              isDisabled={!isDismissable}
              onPress={onClose}
              data-testid={testId !== undefined ? `${testId}-close` : undefined}
            />
          </header>
          <div className="extension-drawer-body">{children}</div>
          {actions !== undefined && actions !== null ? <div className="extension-drawer-actions">{actions}</div> : null}
        </AriaDialog>
      )}
    </Overlay>
  );
}
