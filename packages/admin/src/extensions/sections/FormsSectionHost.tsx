// Hosts the Forms section inside the admin until Forms moves to its own package (docs/plans/admin-sections.md, step 5):
// it gives Forms the same section contexts a real extension's section gets, with the admin's own title and tests
// around it. It lives outside pages/forms, so nothing in Forms reaches into the admin.
import { useNavigate } from "@tanstack/react-router";
import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { AppProvider, showsForms, useAccess, useApp } from "../../app.js";
import { LeaveQuestion } from "../../components/LeaveQuestion.js";
import { Loading } from "../../components/Problem.js";
import { NotFound } from "../../components/Shell.js";
import type { AdminConfig, AdminExtensionConfig } from "../../config.js";
import { catalogs, useI18n } from "../../i18n/i18n.js";
import { FormsSection } from "../../pages/forms/FormsSection.js";
import { ADMIN_EXTENSIONS_API_VERSION } from "../version.js";
import { LeaveRequestContext, SectionNameContext, SectionNavigateContext, SectionPathContext, type LeaveRequest } from "./context.js";
import { sectionSplat } from "./path.js";
import { searchFromText } from "./search.js";

const NO_LEAVE_TEXTS = { title: "", text: "", stay: "", leave: "" };
const noop = () => undefined;

/** The section's title in each UI language, as DocumentPage's trail reads it. */
const FORMS_TITLES: Readonly<Record<string, string>> = Object.fromEntries(
  Object.entries(catalogs).map(([language, catalog]) => [language, catalog["nav.forms"]]),
);

const FORMS_SECTION: AdminExtensionConfig = {
  name: "forms",
  api: ADMIN_EXTENSIONS_API_VERSION,
  base: "/",
  script: "",
  styles: [],
  editors: [],
  section: { titles: FORMS_TITLES, icon: "inbox", operations: ["forms.list"] },
};

function withFormsTitle(config: AdminConfig): AdminConfig {
  if (config.extensions.some((entry) => entry.name === "forms")) return config;
  return { ...config, extensions: [...config.extensions, FORMS_SECTION] };
}

export default function FormsSectionHost({ splat, search }: { splat: string | undefined; search: Readonly<Record<string, string>> }): ReactNode {
  const services = useApp();
  const access = useAccess();
  const { t } = useI18n();
  const [leaveRequest, setLeaveRequest] = useState<LeaveRequest | null>(null);
  const [target, setTarget] = useState<{ splat: string; search: Record<string, unknown> } | null>(null);
  const navigate = useNavigate();
  const lastLeave = useRef<LeaveRequest | null>(null);
  if (leaveRequest !== null) lastLeave.current = leaveRequest;
  const shownLeave = leaveRequest ?? lastLeave.current;
  const config = useMemo(() => withFormsTitle(services.config), [services.config]);
  const path = (splat ?? "").split("/").filter((part) => part.length > 0);
  useEffect(() => {
    if (target === null) return;
    let live = true;
    queueMicrotask(() => {
      if (!live) return;
      setTarget((current) => (current === target ? null : current));
      void navigate({ to: "/$section/$", params: { section: "forms", _splat: target.splat }, search: target.search as never });
    });
    return () => {
      live = false;
    };
  }, [navigate, target]);
  const go = useCallback((next: Parameters<typeof sectionSplat>[0], nextSearch: Parameters<typeof searchFromText>[0]) => {
    setTarget({ splat: sectionSplat(next), search: searchFromText(nextSearch) });
  }, []);
  if (access.isPending) return <Loading label={t("common.loading")} />;
  if (!showsForms(access.data)) return <NotFound />;
  return (
    <AppProvider services={{ ...services, config }}>
      <SectionNavigateContext.Provider value={go}>
        <SectionNameContext.Provider value="forms">
          <SectionPathContext.Provider value={path}>
            <LeaveRequestContext.Provider value={{ request: leaveRequest, setRequest: setLeaveRequest }}>
              <FormsSection path={path} search={search} />
              <LeaveQuestion
                isOpen={leaveRequest !== null}
                {...(shownLeave?.texts ?? NO_LEAVE_TEXTS)}
                onStay={shownLeave?.stay ?? noop}
                onLeave={shownLeave?.leave ?? noop}
                testId="recipients-leave"
              />
            </LeaveRequestContext.Provider>
          </SectionPathContext.Provider>
        </SectionNameContext.Provider>
      </SectionNavigateContext.Provider>
    </AppProvider>
  );
}
