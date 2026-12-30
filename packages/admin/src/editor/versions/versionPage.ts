// The page of an entry as an earlier version of it was published (docs/spec/13-admin.md#saving). The core shows two such
// pages: what is published now, and either side of a published changeset (a version overlay). So a version has a page when
// it is the published one, when a changeset published it, or when a changeset replaced it; a saved draft, and a version
// published and replaced on its own, have none. The page shows the shared fields and the language's text together, so it is
// this version's only where both are. Holds no rule: which version each side has is the core's answer.
import { useQuery } from "@tanstack/react-query";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { useApp, usePreviewTemplates, useSite } from "../../app.js";
import { useChangesetComparison } from "../../pages/compare/published.js";
import { sitePath } from "../preview/link.js";
import type { EditorTarget } from "../session.js";
import { isLive, partsOf } from "./parts.js";

export type Version = AuthoringResult<"entries.versions">["items"][number];

export interface VersionPage {
  /** The published page itself, or a side of a changeset. */
  from: "published" | "before" | "after";
  /** The changeset whose side it is; empty for the published page. */
  changeset: string;
  site: string;
  template: string;
  linkLocale: string | null;
  path: string;
}

/** `saved`: a draft kept in the history has no page; `none`: no page shows this version. */
export type VersionPlace = { is: "pending" } | { is: "saved" } | { is: "none" } | { is: "page"; page: VersionPage };

/** The changeset that shows a version, and on which side: the one that published it, else the one that replaced it. */
export function changesetOf(version: Version, versions: readonly Version[]): { changeset: string; side: "before" | "after" } | null {
  if (version.kind !== "published") return null;
  if (version.changeset) return { changeset: version.changeset, side: "after" };
  // The list is newest first.
  const at = versions.findIndex((v) => v.id === version.id);
  // The next publish of the entry in this language: of either part, since a page has both.
  const next = versions.slice(0, Math.max(0, at)).findLast((v) => v.kind === "published" && (version.whole !== undefined || v.locale === version.locale));
  return next?.changeset ? { changeset: next.changeset, side: "before" } : null;
}

/** `site`: the site the entry's page is previewed on; null where there is no preview of it. */
export function useVersionPage(version: Version | null, versions: readonly Version[], target: EditorTarget, site: string | null): VersionPlace {
  const { api } = useApp();
  const { sites } = useSite();
  const templateOf = usePreviewTemplates();
  const asks = version !== null && site !== null;
  const live = asks && isLive(version);
  const shown = asks && !live ? changesetOf(version, versions) : null;
  // Its address as published: the draft may have another.
  const published = useQuery({
    queryKey: ["history", target.entry, "address", target.locale],
    enabled: live,
    retry: false,
    queryFn: () => api.call("entries.get", { entry: target.entry, locale: target.locale }),
  });
  const comparison = useChangesetComparison(shown?.changeset ?? "", shown !== null);
  if (version === null) return { is: "pending" };
  if (version.kind !== "published") return { is: "saved" };
  const at = (path: string | null | undefined, locale: string | null, from: VersionPage["from"], changeset: string): VersionPlace => {
    const linkLocale = sites.find((s) => s.id === site)?.urlStrategy === "hostPerLocale" ? locale : null;
    const template = templateOf(site, linkLocale);
    return !path || site === null || template === null ? { is: "none" } : { is: "page", page: { from, changeset, site, template, linkLocale, path: sitePath(path) } };
  };
  if (live) return published.isPending ? { is: "pending" } : at(published.data?.sys.url, target.locale, "published", "");
  if (shown === null) return { is: "none" };
  const entry = comparison.data?.entries.find((e) => e.entry === target.entry);
  if (entry === undefined) return comparison.error !== null || comparison.data?.complete ? { is: "none" } : { is: "pending" };
  // Every part of this version the changeset published or replaced is on that side, and it did so to one of them.
  const sides = partsOf(version).flatMap((part) => entry.parts.filter((p) => p.locale === part.locale).map((p) => p[shown.side] === part.id));
  if (sides.length === 0 || sides.includes(false)) return { is: "none" };
  const pages = entry.pages.filter((p) => p.site === site && p.path !== null);
  const page = pages.find((p) => p.locale === target.locale) ?? (target.locale === null || version.locale === null ? pages[0] : undefined);
  return at(page?.path, page?.locale ?? null, shown.side, shown.changeset);
}
