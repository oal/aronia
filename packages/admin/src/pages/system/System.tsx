// The System section (docs/spec/13-admin.md#system): webhooks, jobs, event handlers and the event log, a page for each permission held,
// and the sites as the host's configuration has them. Every rule is the core's: forms are checked by dry runs, refusals
// show as they come, and a destructive job's step-up is asked for by the core.
import { Navigate, Outlet } from "@tanstack/react-router";
import type { ReactNode } from "react";
import { systemTabs, useAccess, type SystemTab } from "../../app.js";
import { DocumentSection, NoAccess } from "../../components/DocumentPage.js";
import type { Crumb, PagePath } from "../../components/frame.js";
import { Loading } from "../../components/Problem.js";
import { useI18n } from "../../i18n/i18n.js";
import type { PlainKey } from "../../i18n/types.js";

type SystemPage = SystemTab | "sites";

const PAGES: { readonly [page in SystemPage]: { to: PagePath; label: PlainKey } } = {
  webhooks: { to: "/system/webhooks", label: "system.tab.webhooks" },
  jobs: { to: "/system/jobs", label: "system.tab.jobs" },
  handlers: { to: "/system/handlers", label: "system.tab.handlers" },
  events: { to: "/system/events", label: "system.tab.events" },
  sites: { to: "/system/sites", label: "system.tab.sites" },
};

/** The section: a tab for each permission the actor holds, and Sites, which asks for none. */
export function SystemSection({ children = <Outlet /> }: { children?: ReactNode }) {
  const { t } = useI18n();
  const access = useAccess();
  const pages: SystemPage[] = [...systemTabs(access.data), "sites"];
  return (
    <DocumentSection label={t("system.sections")} tabs={pages.map((page) => ({ to: PAGES[page].to, label: t(PAGES[page].label) }))}>
      {children}
    </DocumentSection>
  );
}

/**
 * The steps before a System page in the bar: the section, which leads to its first page (so it is no link on that one),
 * and for a page `below` a list, the list.
 */
export function useSystemTrail(page: SystemPage, below = false): Crumb[] {
  const { t } = useI18n();
  const first = systemTabs(useAccess().data)[0] ?? "sites";
  const section: Crumb = { label: t("nav.system"), to: page === first ? undefined : "/system" };
  return below ? [section, { label: t(PAGES[page].label), to: PAGES[page].to }] : [section];
}

/** /system: the first page the actor holds. */
export function SystemIndex() {
  const { t } = useI18n();
  const access = useAccess();
  const first = systemTabs(access.data)[0];
  if (access.data === undefined) return <Loading label={t("common.loading")} />;
  if (first === undefined) return <NoAccess title={t("nav.system")} text={t("system.noAccess")} />;
  return <Navigate to={PAGES[first].to} replace />;
}

/** A page whose permission the actor lacks (an address typed by hand). */
export function NoTabAccess({ page }: { page: SystemTab }) {
  const { t } = useI18n();
  return <NoAccess title={t(PAGES[page].label)} trail={useSystemTrail(page)} text={t("system.noTabAccess")} />;
}

/** A JSON value shown as code, kept short (a run's input or result, a delivery's payload). */
export function JsonText({ value, testId }: { value: unknown; testId?: string }) {
  if (value === null || value === undefined) return null;
  return (
    <code className="json-inline" data-testid={testId}>
      {JSON.stringify(value)}
    </code>
  );
}
