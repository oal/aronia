// The admin's own components, exposed to extension sections (ADR 0047, docs/spec/13-admin.md#extensions). Each
// wrapper keeps the admin's look and behavior; the props are the extension contract's own.
import { Fragment, useRef, type ReactNode } from "react";
import { Dialog as AriaDialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import type {
  BadgeProps,
  DialogProps,
  DocumentPageProps,
  DocumentPartProps,
  DrawerProps,
  EmptyDocumentProps,
  IconProps,
  LoadingProps,
  ProblemNoticeProps,
  SectionTabsProps,
  SiteNameProps,
  TextAreaFieldProps,
  ToastProps,
} from "@aronia-cms/admin-extensions";
import { useSite } from "../../app.js";
import { DocumentPage as AdminDocumentPage, DocumentPart as AdminDocumentPart, EmptyDocument as AdminEmptyDocument } from "../../components/DocumentPage.js";
import { Icon as AdminIcon, type IconName } from "../../components/icons.js";
import { Loading as AdminLoading, ProblemNotice as AdminProblemNotice } from "../../components/Problem.js";
import { NotFound as AdminNotFound } from "../../components/Shell.js";
import { SiteMark } from "../../components/SiteMark.js";
import { Toast as AdminToast } from "../../components/Toast.js";
import {
  Badge as AdminBadge,
  TextAreaField as AdminTextAreaField,
} from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { siteLabelOf } from "../../model/site.js";
import { useOverlayFocus } from "./focus.js";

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

/** A document page: its heading, title, trail, status and main action, then what it shows. */
export function DocumentPage({ trail, ...rest }: DocumentPageProps): ReactNode {
  // The admin's bar takes its own page paths; a section's trail names its steps in words.
  const plainTrail = trail?.map((crumb) => ({ label: crumb.label }));
  return <AdminDocumentPage {...rest} {...(plainTrail !== undefined ? { trail: plainTrail } : {})} />;
}

/** A part of a document in a card, under its own heading. */
export function DocumentPart({ id, title, text, mark, tools, bare, children }: DocumentPartProps): ReactNode {
  return (
    <AdminDocumentPart
      id={id}
      title={title}
      {...(text !== undefined ? { text } : {})}
      {...(mark !== undefined ? { mark } : {})}
      {...(tools !== undefined ? { tools } : {})}
      {...(bare !== undefined ? { bare } : {})}
    >
      {children}
    </AdminDocumentPart>
  );
}

/** What a page says when it has nothing to show: why, in a card. */
export function EmptyDocument({ icon, title, children }: EmptyDocumentProps): ReactNode {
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

/** A section's tabs, with counts. Each tab is drawn by the given link adapter inside the extension's own section. */
export function SectionTabs({ label, tabs, link }: SectionTabsProps): ReactNode {
  const { number } = useI18n();
  return (
    <nav className="tabs" aria-label={label} data-testid="section-tabs">
      {tabs.map((tab, index) => (
        <Fragment key={`${tab.label}-${index}`}>
          {link({
            path: tab.path ?? [],
            search: tab.search ?? {},
            current: tab.current ?? false,
            ...(tab.testId !== undefined ? { testId: tab.testId } : {}),
            children: (
              <>
                {tab.label}
                {tab.count !== undefined && tab.count !== null ? (
                  <span className="tab-count" data-testid={tab.countTestId}>
                    {number(tab.count)}
                  </span>
                ) : null}
              </>
            ),
          })}
        </Fragment>
      ))}
    </nav>
  );
}

/** The admin's toast, in its place, announced. */
export function Toast({ message, onClose }: ToastProps): ReactNode {
  return <AdminToast message={message} onClose={onClose} />;
}

/** The admin's dialog, over the page (or over a drawer), drawn while it is mounted. */
export function Dialog({ title, children, actions, onClose, role = "dialog", testId, isDismissable = true }: DialogProps): ReactNode {
  const dialog = useRef<HTMLElement>(null);
  useOverlayFocus(dialog);
  return (
    <ModalOverlay
      className="modal-overlay"
      isOpen
      onOpenChange={(open) => {
        if (!open) onClose();
      }}
      isDismissable={isDismissable}
      isKeyboardDismissDisabled={!isDismissable}
    >
      <Modal className="modal">
        <AriaDialog ref={dialog} role={role} className="dialog" {...(testId !== undefined ? { "data-testid": testId } : {})}>
          <Heading slot="title" className="dialog-title">
            {title}
          </Heading>
          {children !== undefined ? <div className="dialog-body">{children}</div> : null}
          {actions !== undefined ? <div className="dialog-actions">{actions}</div> : null}
        </AriaDialog>
      </Modal>
    </ModalOverlay>
  );
}

/** The admin's drawer, from the page's edge, drawn while it is mounted. */
export function Drawer({ labelledBy, children, onClose, testId, isDismissable = true }: DrawerProps): ReactNode {
  const dialog = useRef<HTMLElement>(null);
  useOverlayFocus(dialog);
  return (
    <ModalOverlay
      className="modal-overlay drawer-overlay"
      isOpen
      onOpenChange={(open) => {
        if (!open) onClose();
      }}
      isDismissable={isDismissable}
      isKeyboardDismissDisabled={!isDismissable}
    >
      <Modal className="drawer extension-drawer">
        <AriaDialog
          ref={dialog}
          className="extension-drawer-dialog"
          aria-labelledby={labelledBy}
          {...(testId !== undefined ? { "data-testid": testId } : {})}
        >
          {children}
        </AriaDialog>
      </Modal>
    </ModalOverlay>
  );
}
