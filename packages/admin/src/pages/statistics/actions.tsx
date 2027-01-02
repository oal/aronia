// What a finding or a missing address can be answered with (docs/spec/13-admin.md#statistics), through what the admin
// has already: Content's create step with the title filled in, and an ordinary redirect. Offered only to whoever may
// create; the core decides when it is made.
import { useState, type ReactNode } from "react";
import { mayRun, useAccess, useWorkingIn } from "../../app.js";
import { useI18n } from "../../i18n/i18n.js";
import { typeLabel, type FormModel, type TypeDef } from "../../model/form.js";
import type { Finding } from "../../model/statistics.js";
import { useContentModel, useSiteLocale } from "../content/ContentLayout.js";
import { NewEntryDialog } from "../content/NewEntry.js";
import { RedirectDialog } from "../content/RedirectDialog.js";
import { contentGroups, redirectType } from "../content/rules.js";

/** An address to redirect: as it was asked for, in which locale (null when the address says it), and the closest page. */
export interface MissingAddress {
  path: string;
  locale: string | null;
  suggestion?: Finding["suggestion"];
}

export interface StatisticsActions {
  createPage: ((term: string, locale: string | null) => void) | null;
  createRedirect: ((address: MissingAddress) => void) | null;
  /** The dialogs, rendered once by the page. */
  dialogs: ReactNode;
}

function pageTypes(model: FormModel, site: string): TypeDef[] {
  return contentGroups(model, (key) => typeLabel(model, key), site).pages;
}

export function useStatisticsActions(site: string | null): StatisticsActions {
  const { t } = useI18n();
  const access = useAccess();
  const { changeset } = useWorkingIn();
  const siteLocale = useSiteLocale();
  const { model } = useContentModel();
  const [page, setPage] = useState<{ term: string; locale: string | null; open: boolean } | null>(null);
  const [redirect, setRedirect] = useState<(MissingAddress & { open: boolean }) | null>(null);
  const may = access.data !== undefined && mayRun(access.data, "entries.create") && model !== null && site !== null;
  const types = may ? pageTypes(model, site) : [];
  const redirects = may ? redirectType(model) : null;
  return {
    createPage: types.length > 0 ? (term, locale) => setPage({ term, locale, open: true }) : null,
    createRedirect: redirects ? (address) => setRedirect({ ...address, open: true }) : null,
    dialogs: (
      <>
        {page && model ? (
          <NewEntryDialog
            isOpen={page.open}
            onClose={() => setPage({ ...page, open: false })}
            types={types}
            scope={{ model, site, changeset, locale: page.locale ?? siteLocale }}
            title={page.term}
            heading={t("stats.create.heading", { term: page.term })}
          />
        ) : null}
        {redirect && model && site ? (
          <RedirectDialog
            key={redirect.path}
            isOpen={redirect.open}
            onClose={() => setRedirect({ ...redirect, open: false })}
            model={model}
            site={site}
            address={{
              path: redirect.path,
              locale: redirect.locale,
              suggestion: redirect.suggestion ? { id: redirect.suggestion.id, type: redirect.suggestion.type, title: redirect.suggestion.title, note: t("stats.redirect.suggested") } : null,
            }}
          />
        ) : null}
      </>
    ),
  };
}
