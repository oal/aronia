// The System section (docs/spec/13-admin.md#system): webhooks, jobs, event handlers and the event log, for whoever
// holds their permissions, a tab for each one held. Every rule is the core's: forms are checked by dry runs, refusals
// show as they come, and a destructive job's step-up is asked for by the core.
import { Link, Navigate, Outlet } from "@tanstack/react-router";
import { systemTabs, useAccess, type SystemTab } from "../../app.js";
import { Icon, type IconName } from "../../components/icons.js";
import { Loading } from "../../components/Problem.js";
import { EmptyState, PageHeader } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import type { PlainKey } from "../../i18n/types.js";

const TABS: { readonly [tab in SystemTab]: { to: "/system/webhooks" | "/system/jobs" | "/system/handlers" | "/system/events"; label: PlainKey; icon: IconName } } = {
  webhooks: { to: "/system/webhooks", label: "system.tab.webhooks", icon: "link" },
  jobs: { to: "/system/jobs", label: "system.tab.jobs", icon: "clock" },
  handlers: { to: "/system/handlers", label: "system.tab.handlers", icon: "bolt" },
  events: { to: "/system/events", label: "system.tab.events", icon: "history" },
};

/** The section's frame: its heading and a tab for each permission the actor holds; the tab's page below. */
export function SystemLayout() {
  const { t } = useI18n();
  const access = useAccess();
  const tabs = systemTabs(access.data);
  return (
    <div className="system">
      <PageHeader title={t("nav.system")} lede={t("system.lede")} />
      {access.data !== undefined && tabs.length === 0 ? (
        <div className="card">
          <EmptyState icon="system" title={t("system.noAccess")} />
        </div>
      ) : (
        <>
          <nav className="tabs" aria-label={t("system.sections")}>
            {tabs.map((tab) => (
              <Link key={tab} to={TABS[tab].to} className="tab" activeOptions={{ exact: false }} activeProps={{ "aria-current": "page" }}>
                <Icon name={TABS[tab].icon} />
                {t(TABS[tab].label)}
              </Link>
            ))}
          </nav>
          <div className="system-page">
            <Outlet />
          </div>
        </>
      )}
    </div>
  );
}

/** /system: the first tab the actor holds. */
export function SystemIndex() {
  const { t } = useI18n();
  const access = useAccess();
  const first = systemTabs(access.data)[0];
  if (access.data === undefined) return <Loading label={t("common.loading")} />;
  if (first === undefined) return null;
  return <Navigate to={TABS[first].to} replace />;
}

/** A tab's notice when the actor lacks its permission (an address typed by hand). */
export function NoTabAccess() {
  const { t } = useI18n();
  return (
    <div className="card">
      <EmptyState icon="system" title={t("system.noTabAccess")} />
    </div>
  );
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
