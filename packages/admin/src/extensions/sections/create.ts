// The create hooks of an admin extension's section (ADR 0047, docs/spec/13-admin.md#extensions): useNewEntry and
// useNewRedirect open the admin's own dialogs through the section's CreateDialogs provider. They say whether the person
// may create and which types they may make; the admin picks the layer and opens what was made.
import { useContext, useEffect, useMemo, useRef } from "react";
import type { MadeEntry, NewEntryValues, NewRedirectValues, OpenNewEntry, OpenNewRedirect } from "@aronia-cms/admin-extensions";
import { mayRun, useAccessIn, useSite, useWorkingIn } from "../../app.js";
import { allowedIn, typeLabel, type TypeDef } from "../../model/form.js";
import { mayCreate } from "../../model/rights.js";
import { useContentModel } from "../../pages/content/ContentLayout.js";
import { contentGroups, redirectTargets, redirectType } from "../../pages/content/rules.js";
import { useChosenSite } from "./choices.js";
import { useSectionName } from "./context.js";
import { CreateDialogsContext, LazyRedirectDialog, type CreateDialogsApi } from "./CreateDialogs.js";

type Sites = ReturnType<typeof useSite>["sites"];

function localeIn(sites: Sites, site: string, asked: string | null | undefined): string | null {
  const here = sites.find((entry) => entry.id === site);
  return asked && here?.locales.includes(asked) ? asked : (here?.defaultLocale ?? null);
}

/** Makes an entry of one of these types (`"pages"`: every type with a page) in the chosen site. Components, assets, singletons and redirect types are left out of a list (redirects have `useNewRedirect`), as are unknown keys and types the person can't make. Null where the person can't, and until that is known. Only in a section. */
export function useNewEntry(types: "pages" | readonly string[]): OpenNewEntry | null {
  useSectionName("useNewEntry");
  const dialogs = useContext(CreateDialogsContext);
  const { model } = useContentModel();
  const chosen = useChosenSite();
  const { changeset } = useWorkingIn();
  const access = useAccessIn(changeset).data;
  const { sites } = useSite();
  const site = chosen.ready ? chosen.site : null;
  const key = typeof types === "string" ? "pages" : JSON.stringify(types);
  const offered = useMemo((): TypeDef[] => {
    if (model === null || site === null || access === undefined || !mayRun(access, "entries.create")) return [];
    if (typeof types === "string") {
      return contentGroups(model, (type) => typeLabel(model, type), site).pages.filter((type) => mayCreate(access, site, type));
    }
    const seen = new Set<string>();
    return types.flatMap((key) => {
      if (seen.has(key)) return [];
      seen.add(key);
      const type = model.types.get(key);
      if (type === undefined) {
        console.error(`useNewEntry: the model has no type '${key}'.`);
        return [];
      }
      if (type.kind === "component" || type.kind === "asset" || type.assetKind !== null || type.singleton || type.redirects) return [];
      return allowedIn(type, site) && mayCreate(access, site, type) ? [type] : [];
    });
    // The caller's list is compared by content: a new array with the same keys keeps the function.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [model, site, access, key]);
  const signature = dialogs !== null && site !== null && offered.length > 0 ? `${site}\u0000${offered.map((type) => type.key).join("\u0000")}` : null;
  const latest = useRef<{
    offered: readonly TypeDef[];
    model: typeof model;
    site: string | null;
    changeset: string | null;
    sites: Sites;
    dialogs: CreateDialogsApi | null;
  }>({ offered, model, site, changeset, sites, dialogs });
  latest.current = { offered, model, site, changeset, sites, dialogs };
  return useMemo(() => {
    if (signature === null) return null;
    return (values: NewEntryValues): Promise<MadeEntry | null> => {
      const now = latest.current;
      if (now.dialogs === null || now.model === null || now.site === null || now.offered.length === 0) {
        console.error("useNewEntry: the person can no longer create any of these types.");
        return Promise.resolve(null);
      }
      if (now.dialogs.isBusy()) {
        console.error("useNewEntry: another create dialog is already open.");
        return Promise.resolve(null);
      }
      return now.dialogs.open({
        kind: "entry",
        values,
        types: now.offered,
        model: now.model,
        site: now.site,
        changeset: now.changeset,
        locale: localeIn(now.sites, now.site, values.locale),
      });
    };
  }, [signature]);
}

/** The same for a redirect. Null too where the model has no redirect type. */
export function useNewRedirect(): OpenNewRedirect | null {
  useSectionName("useNewRedirect");
  const dialogs = useContext(CreateDialogsContext);
  const { model } = useContentModel();
  const chosen = useChosenSite();
  const { changeset } = useWorkingIn();
  const access = useAccessIn(changeset).data;
  const site = chosen.ready ? chosen.site : null;
  const type = model !== null && site !== null ? redirectType(model) : null;
  const available = dialogs !== null && model !== null && site !== null && access !== undefined && type !== null && mayRun(access, "entries.create") && allowedIn(type, site) && mayCreate(access, site, type);
  useEffect(() => {
    if (available) LazyRedirectDialog.warm();
  }, [available]);
  const signature = available && site !== null && type !== null ? `${site}\u0000${type.key}` : null;
  const latest = useRef<{ available: boolean; model: typeof model; site: string | null; dialogs: CreateDialogsApi | null }>({ available, model, site, dialogs });
  latest.current = { available, model, site, dialogs };
  return useMemo(() => {
    if (signature === null) return null;
    return (values: NewRedirectValues): Promise<MadeEntry | null> => {
      const now = latest.current;
      if (!now.available || now.dialogs === null || now.model === null || now.site === null) {
        console.error("useNewRedirect: the person can no longer create a redirect here.");
        return Promise.resolve(null);
      }
      if (!values.path.startsWith("/")) return Promise.reject(new TypeError("A redirect's path must start with '/'."));
      if (now.dialogs.isBusy()) {
        console.error("useNewRedirect: another create dialog is already open.");
        return Promise.resolve(null);
      }
      let suggestion = values.suggestion ?? null;
      if (suggestion !== null) {
        const asked = suggestion;
        const targets = redirectTargets(now.model, now.site);
        if (!targets.some((target) => target.key === asked.type)) {
          console.error(`useNewRedirect: the type '${asked.type}' is not a page of the site, so the suggestion is dropped.`);
          suggestion = null;
        }
      }
      return now.dialogs.open({ kind: "redirect", values: { ...values, suggestion }, model: now.model, site: now.site });
    };
  }, [signature]);
}
