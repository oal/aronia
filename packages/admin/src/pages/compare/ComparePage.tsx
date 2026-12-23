// The compare route (M24, docs/spec/13-admin.md#comparing-on-the-pages-m24): an open changeset's pages as they are
// published now (Before, a published-only token) and as they will be (After, the changeset's stack), or a published
// changeset's as they were before it and as it published them (each side a version overlay, M24-B2), side by side or one
// at a time (flip), scrolling together on the changed regions, which are outlined in both. The rail lists the changeset's
// entries with the reviewer's own ticks (Reviewed, or Looked at for a published one) and the selected entry's pages; the
// drawer shows its field changes; the bar decides (Approve…, Reject…), or says when and by whom it was published. The
// address is its state (`search.ts`). The shell leaves it bare. A site's second frame loads only once its first said its
// overlay compares; an older overlay is shown one side at a time (`editor/preview/support.ts`). Holds no rule: the core
// decides every call.
import { useQueries, useQuery } from "@tanstack/react-query";
import { Link, useNavigate } from "@tanstack/react-router";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { mayRun, useAccess, useAnyPreview, useApp, usePreviewTemplates, useSessionInfo, useSite } from "../../app.js";
import { EmptyState, Notice, StateBadge, useKindLabel, type Tone } from "../../components/ui.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { useReferenceTitles } from "../../components/useTitles.js";
import { useDocumentTitle, useI18n } from "../../i18n/i18n.js";
import type { PlainKey } from "../../i18n/types.js";
import { changeKey } from "../../model/diff.js";
import { readForm, typeLabel } from "../../model/form.js";
import { siteLabelOf } from "../../model/site.js";
import { actorName, changesetTitle, reviewActions } from "../../model/review.js";
import { usesByEntry } from "../../model/uses.js";
import { useMediaQuery } from "../../editor/preview/layout.js";
import { entryPlaces } from "../../editor/preview/changesetPage.js";
import { supportKey, usePreviewSupport } from "../../editor/preview/support.js";
import { PreviewChannel, previewOrigin, samePath, sitePath, type FocusRequest, type OutlineSet, type ScrollPosition } from "../../editor/preview/link.js";
import { comparable } from "../ChangesetReview.js";
import { EntryChanges } from "../changeset/EntryChanges.js";
import { useChangesetDecision, useChangesetDiff } from "../changeset/decision.js";
import { CompareBar, ReviewBadges } from "./CompareBar.js";
import { CompareDrawer } from "./CompareDrawer.js";
import { CompareFrame, type FrameStatus, type RevealRequest } from "./CompareFrame.js";
import { CompareNotes } from "./CompareNotes.js";
import { ComparePicker, CompareRail, type RailEntry, type RailPage } from "./CompareRail.js";
import { CompareToolbar } from "./CompareToolbar.js";
import { changedPathsOf, isTakenDown, publishedFingerprint, publishedPlace, useChangesetComparison, usePublishedDiff, type ComparedEntry, type Comparison } from "./published.js";
import { entryFingerprint, isReviewed, useReviewed } from "./reviewed.js";
import { relayScroll, type CompareSide } from "./scroll.js";
import { compareHref, type CompareDevice, type CompareSearch } from "./search.js";

/** Below this width there is room for one frame: flip mode. */
export const FLIP_QUERY = "(max-width: 1099px)";

/** A phone's screen: the rail is two selects above the frames, and the frames are drawn at a phone's width unless chosen otherwise. */
export const PHONE_QUERY = "(max-width: 759px)";

/** A short screen: the drawer starts folded, so the frames keep their room. */
export const SHORT_QUERY = "(max-height: 899px)";

/** Where this tab keeps whether the drawer is open (the person's last choice). */
const DRAWER_KEY = "aronia:compare:drawer";

function readDrawer(): boolean | null {
  try {
    const kept = sessionStorage.getItem(DRAWER_KEY);
    return kept === "open" ? true : kept === "closed" ? false : null;
  } catch {
    return null;
  }
}

function writeDrawer(open: boolean): void {
  try {
    sessionStorage.setItem(DRAWER_KEY, open ? "open" : "closed");
  } catch {
    // Storage refused: the choice lasts for the page's life.
  }
}

/** How many entries that use the selected one the rail looks at (one step out). */
export const USES_LIMIT = 50;

/** How often the page reads the changeset again (as its page does). */
const REFRESH_MS = 30_000;

type Changeset = NonNullable<ReturnType<typeof useChangesetQuery>["data"]>;
type ChangesetEntry = Changeset["entries"][number];

function useChangesetQuery(id: string) {
  const { api } = useApp();
  return useQuery({
    queryKey: ["changeset", id, "get"],
    queryFn: () => api.call("changesets.get", { changeset: id }),
    staleTime: REFRESH_MS,
    refetchInterval: REFRESH_MS,
    refetchIntervalInBackground: false,
    refetchOnWindowFocus: "always",
  });
}

/** Whether a changeset takes an entry's page down (deletes or unpublishes it): its After has none. */
function takesDown(entry: { changes: readonly { kind: string }[] }): boolean {
  return entry.changes.some((c) => c.kind === "delete" || c.kind === "unpublish");
}

/** A page as the frames show it: its address on each side (null where it doesn't exist), and its site and locale where known. */
interface ComparedPage extends RailPage {
  before: string | null;
  after: string | null;
  site: string | null;
  locale: string | null;
}

/** Whether a page is at an address, on either side. */
function isAt(page: ComparedPage, path: string): boolean {
  return (page.after !== null && samePath(page.after, path)) || (page.before !== null && samePath(page.before, path));
}

/** A page the person went to inside a frame: shown on both sides. */
function pageAt(path: string, site: string | null, locale: string | null): ComparedPage {
  return { key: `path:${path}`, label: path, via: null, before: path, after: path, site, locale };
}

/** What a published changeset did to an entry (changesets.compare's kind), in words. */
const KIND_LABELS: { readonly [kind: string]: PlainKey } = {
  changed: "compare.kind.changed",
  created: "compare.kind.created",
  deleted: "compare.kind.deleted",
  unpublished: "compare.kind.unpublished",
  moved: "compare.kind.moved",
};

/** A published changeset as the route reads it: every entry changesets.compare lists, and when and by whom it published. */
type PublishedComparison = Comparison & { complete: boolean };

/**
 * An entry the route compares, from either source: an open changeset's (changesets.get) or a published one's
 * (changesets.compare, `compared`).
 */
interface CompareRow {
  id: string;
  type: string;
  title: string | null;
  created: boolean;
  /** The changeset takes (or took) its page down: no After. */
  down: boolean;
  compared: ComparedEntry | null;
}

export function ComparePage({ id, search }: { id: string; search: CompareSearch }) {
  const { t } = useI18n();
  const access = useAccess();
  // Some site has a preview address here; each page is compared on its own site's (sites.list), chosen below.
  const anyPreview = useAnyPreview();
  const changeset = useChangesetQuery(id);
  // A published changeset's entries (M24-B2): changesets.get builds from drafts, which publishing removed.
  const comparison = useChangesetComparison(id, changeset.data?.state === "published");
  useDocumentTitle(changeset.data ? t("compare.documentTitle", { title: changesetTitle(changeset.data, { t }) }) : t("compare.short"));
  const missing = (title: string, text: string) => (
    <main className="compare-missing" id="main">
      <h1 className="visually-hidden">{title}</h1>
      <EmptyState icon="swap" title={title}>
        <p>{text}</p>
        <p>
          <Link to="/changesets/$id" params={{ id }} search={{}}>
            {t("compare.back")}
          </Link>
        </p>
      </EmptyState>
    </main>
  );
  if (!anyPreview || (access.data !== undefined && !mayRun(access.data, "preview.createToken"))) return missing(t("compare.noPreview.title"), t("compare.noPreview.text"));
  if (changeset.isPending) return <Loading label={t("review.loading")} />;
  if (changeset.isError) {
    return (
      <main className="compare-missing" id="main">
        <h1 className="visually-hidden">{t("compare.short")}</h1>
        <ProblemNotice error={changeset.error} />
      </main>
    );
  }
  if (changeset.data.state === "published") {
    if (comparison.error) {
      return (
        <main className="compare-missing" id="main">
          <h1 className="visually-hidden">{t("compare.short")}</h1>
          <ProblemNotice error={comparison.error} />
        </main>
      );
    }
    if (comparison.isPending || !comparison.data?.complete) return <Loading label={t("review.loading")} />;
    if (comparison.data.entries.length === 0) return missing(t("compare.empty.title"), t("compare.published.listEmpty"));
    return <Compare id={id} search={search} changeset={changeset.data} published={comparison.data} />;
  }
  if (!comparable(changeset.data.state)) return missing(t("compare.closed.title"), t("compare.closed.text"));
  if (changeset.data.entries.length === 0) return missing(t("compare.empty.title"), t("compare.empty.text"));
  return <Compare id={id} search={search} changeset={changeset.data} published={null} />;
}

function Compare({ id, search, changeset, published }: { id: string; search: CompareSearch; changeset: Changeset; published: PublishedComparison | null }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const access = useAccess();
  const kindLabel = useKindLabel();
  const { sites } = useSite();
  const navigate = useNavigate();
  const user = useSessionInfo()?.user.id ?? null;
  // One channel per side for the route's life: each frame gives it the origin of its page's site (a changeset touching
  // two sites compares each page on its own site's preview address).
  const before = useMemo(() => new PreviewChannel(), []);
  const after = useMemo(() => new PreviewChannel(), []);
  const templateOf = usePreviewTemplates();

  const searchRef = useRef(search);
  searchRef.current = search;
  const replace = useCallback((next: CompareSearch) => void navigate({ to: "/changesets/$id/compare", params: { id }, search: next, replace: true }), [navigate, id]);

  // The diff (the drawer, the outlines and the hash Approve sends), every page of it, as the changeset's page reads it.
  const { pages: diffPages, loaded, complete } = useChangesetDiff(id);
  const { resume, ...stay } = search;
  const backHere = compareHref(id, stay);
  const decision = useChangesetDecision({
    id,
    view: complete,
    fetching: diffPages.isFetching,
    resume: resume ?? null,
    onResumed: () => {
      const { resume: _done, ...rest } = searchRef.current;
      replace(rest);
    },
    back: backHere,
  });
  const schema = useQuery({ queryKey: ["schema"], queryFn: () => api.call("schema.get"), staleTime: 5 * 60_000 });
  const model = useMemo(() => readForm(schema.data?.manifest, i18n.lang), [schema.data, i18n.lang]);
  const diffOf = useMemo(() => new Map((loaded?.entries ?? []).map((e) => [e.entry, e])), [loaded]);

  // The entries, in the changeset's order (a published one's in entry id order), from the source its state reads.
  const rows = useMemo(
    (): CompareRow[] =>
      published
        ? published.entries.map((e) => ({ id: e.entry, type: e.type, title: e.title, created: e.kind === "created", down: isTakenDown(e), compared: e }))
        : changeset.entries.map((e: ChangesetEntry) => ({ id: e.id, type: e.type, title: e.title, created: e.created, down: takesDown(e), compared: null })),
    [published, changeset.entries],
  );
  // The rail's entries and the ticks kept for this person (Looked at, for a published changeset, bound to the versions it published).
  const { ticks, set: setTick } = useReviewed(user, id);
  const entries = useMemo(
    (): RailEntry[] =>
      published
        ? published.entries.map((entry) => {
            const badges: { tone: Tone; label: string }[] = [];
            if (entry.kind === "created") badges.push({ tone: "success", label: t("review.newEntry") });
            if (isTakenDown(entry)) badges.push({ tone: "danger", label: t("compare.takenDown") });
            if (entry.changedAgain) badges.push({ tone: "warning", label: t("compare.badge.again") });
            if (entry.beforeMissing) badges.push({ tone: "neutral", label: t("compare.badge.missing") });
            if (entry.kind === "moved") badges.push({ tone: "neutral", label: t("compare.badge.moved") });
            return {
              id: entry.entry,
              title: entry.title ?? t("entry.untitled"),
              meta: `${typeLabel(model, entry.type)} · ${t(KIND_LABELS[entry.kind] ?? "compare.kind.changed")}`,
              badges,
              fingerprint: publishedFingerprint(entry),
            };
          })
        : changeset.entries.map((entry: ChangesetEntry) => {
            const kinds = entry.changes.map((c) => changeKey(c.kind)).filter((k) => k !== null);
            const fields = [...new Set(entry.parts.flatMap((p) => p.changedFields))];
            const what = kinds.length > 0 ? kinds.map((k) => t(k)).join(", ") : fields.length > 0 ? t("compare.fields", { count: fields.length }) : t("compare.noFields");
            const down = takesDown(entry);
            return {
              id: entry.id,
              title: entry.title ?? t("entry.untitled"),
              meta: `${typeLabel(model, entry.type)} · ${what}`,
              badges: entry.created ? [{ tone: "success", label: t("review.newEntry") }] : down ? [{ tone: "danger", label: t("compare.takenDown") }] : [],
              fingerprint: entryFingerprint(entry),
            };
          }),
    [published, changeset.entries, model, t],
  );
  const reviewed = useMemo(() => new Set(entries.filter((e) => isReviewed(ticks, e.id, e.fingerprint)).map((e) => e.id)), [entries, ticks]);
  const wording = published ? "looked" : "reviewed";

  const selectedId = search.entry !== undefined && rows.some((e) => e.id === search.entry) ? search.entry : (rows[0]?.id ?? null);
  const selected = rows.find((e) => e.id === selectedId) ?? null;
  const selectedRail = entries.find((e) => e.id === selectedId) ?? null;
  const down = selected !== null && selected.down;

  // The selected entry's own page, before and after (a published changeset's from changesets.compare), and the pages that use
  // it one step out (in the changeset; for a published one, as published now).
  const places = useQuery({
    queryKey: ["compare-places", id, selectedId, down],
    enabled: selectedId !== null && published === null,
    retry: false,
    queryFn: () => entryPlaces(api, id, selectedId!, null, down, selected?.created === true),
  });
  const publishedOwn = useMemo(() => (selected?.compared ? publishedPlace(selected.compared) : null), [selected]);
  const ownPlace = published ? publishedOwn : (places.data ?? null);
  const placesPending = published ? false : places.isPending;
  const placeLocale = ownPlace?.locale ?? null;
  const uses = useQuery({
    queryKey: ["compare-uses", id, selectedId, published !== null],
    enabled: selectedId !== null,
    retry: false,
    queryFn: () => api.call("entries.whereUsed", published ? { entry: selectedId!, published: true, limit: USES_LIMIT } : { entry: selectedId!, changeset: id, limit: USES_LIMIT }),
  });
  const { railPages, withoutPage, own } = useMemo(() => {
    const out: ComparedPage[] = [];
    if (ownPlace && (ownPlace.before !== null || ownPlace.after !== null)) {
      out.push({ key: "own", label: ownPlace.after ?? ownPlace.before ?? "/", via: null, before: ownPlace.before, after: ownPlace.after, site: ownPlace.site, locale: ownPlace.locale });
    }
    const items = uses.data?.items ?? [];
    const urlOf = (item: (typeof items)[number]) => item.summary?.url ?? item.from.sys.url ?? null;
    const all = usesByEntry(items, placeLocale);
    const withPage = usesByEntry(items, placeLocale, (item) => !!urlOf(item));
    for (const item of withPage.values()) {
      if (item.from.id === selectedId) continue;
      const path = sitePath(urlOf(item)!);
      out.push({ key: `use:${item.from.id}`, label: path, via: item.summary?.title ?? item.from.sys.title ?? t("entry.untitled"), before: path, after: path, site: item.summary?.site ?? null, locale: item.summary?.locale ?? null });
    }
    return { railPages: placesPending || uses.isPending ? null : out, withoutPage: [...all.keys()].filter((key) => !withPage.has(key) && key !== selectedId).length, own: ownPlace };
  }, [ownPlace, placesPending, uses.data, uses.isPending, placeLocale, selectedId, t]);

  // The selected entry's page: the address's, else its first; null while its pages are read, and when it has none.
  const chosen = useMemo(() => {
    if (railPages === null) return null;
    if (search.path !== undefined) return railPages.find((p) => isAt(p, search.path!)) ?? pageAt(search.path, search.site ?? own?.site ?? null, search.locale ?? null);
    return railPages[0] ?? null;
  }, [railPages, search.path, search.site, search.locale, own]);
  // The page both frames show, and the entry it was chosen for. While a newly picked entry's pages are read, the frames keep
  // the page they show (only the rail says it is loading), or go where the person went inside one of them meanwhile.
  const kept = useRef<{ page: ComparedPage; entry: string | null; site: string | null; locale: string | null } | null>(null);
  if (chosen !== null) {
    kept.current = { page: chosen, entry: selectedId, site: chosen.site ?? search.site ?? own?.site ?? sites[0]?.id ?? null, locale: chosen.locale ?? search.locale ?? placeLocale };
  } else if (railPages !== null) {
    kept.current = null;
  }
  const last = kept.current;
  const went = chosen === null && last !== null && search.path !== undefined && !isAt(last.page, search.path) ? search.path : null;
  const wentSite = search.site ?? last?.site ?? null;
  const wentPage = useMemo(() => (went === null ? null : pageAt(went, wentSite, null)), [went, wentSite]);
  const shown = wentPage ?? last?.page ?? null;
  const site = wentPage ? wentSite : last ? last.site : (search.site ?? own?.site ?? sites[0]?.id ?? null);
  const locale = last ? last.locale : (search.locale ?? placeLocale);
  const linkLocale = sites.find((s) => s.id === site)?.urlStrategy === "hostPerLocale" ? locale : null;
  // The page's site's preview address (a host per locale: the locale's), or null when that site has none here.
  const template = site === null ? null : templateOf(site, linkLocale);
  const origin = template ? previewOrigin(template) : null;

  const onPage = (page: RailPage) => {
    const at = railPages?.find((p) => p.key === page.key);
    if (selectedId !== null) revealEntry(selectedId);
    replace({ ...searchRef.current, path: page.key === "own" ? (at?.after ?? at?.before ?? undefined) : (at?.after ?? undefined), ...(at?.site ? { site: at.site } : {}), ...(at?.locale ? { locale: at.locale } : {}) });
  };

  // Side by side or flip (always below about 1100 px), the side flip shows (F toggles it), the width, the outlines and the scrolling.
  const narrow = useMediaQuery(FLIP_QUERY);
  const phone = useMediaQuery(PHONE_QUERY);
  const short = useMediaQuery(SHORT_QUERY);
  const [flipChosen, setFlipChosen] = useState(false);
  // Whether the site's overlay keeps two frames apart (07, "Two sessions in one tab"): an older one keeps one slot state
  // per tab, so its two frames would read one slot. Until a frame said so, only one loads; for an older one, flip mode with
  // the side shown loaded alone.
  const support = usePreviewSupport(site === null || template === null ? null : supportKey(template, site));
  const older = support === "older";
  const flip = narrow || flipChosen || older;
  const [side, setSide] = useState<CompareSide>("after");
  const first: CompareSide = shown !== null && shown.before === null ? "after" : "before";
  const live = (at: CompareSide) => support === "compares" || (support === undefined ? at === first : at === side);
  const device: CompareDevice = search.device ?? (phone ? "phone" : "desktop");
  const [outlined, setOutlined] = useState(true);
  const [together, setTogether] = useState(true);
  // The drawer: as this tab last left it, else folded on a short screen.
  const [drawerChosen, setDrawerChosen] = useState<boolean | null>(readDrawer);
  const drawerOpen = drawerChosen ?? !short;
  const onDrawer = useCallback((open: boolean) => {
    setDrawerChosen(open);
    writeDrawer(open);
  }, []);
  // A pick in the rail (and the first page) brings the selected entry's first outlined region into view in both frames.
  const [reveal, setReveal] = useState<RevealRequest | null>(selectedId === null ? null : { entry: selectedId, seq: 0 });
  const revealEntry = useCallback((entry: string) => setReveal((r) => ({ entry, seq: (r?.seq ?? 0) + 1 })), []);
  const onSelect = (entry: string) => {
    revealEntry(entry);
    replace({ entry, ...(search.device ? { device: search.device } : {}) });
  };
  useEffect(() => {
    if (!flip) return;
    const onKey = (event: KeyboardEvent) => {
      if (event.key !== "f" && event.key !== "F") return;
      if (event.altKey || event.ctrlKey || event.metaKey || event.defaultPrevented) return;
      const at = event.target instanceof HTMLElement ? event.target : null;
      if (at !== null && (at.isContentEditable || at.closest("input, textarea, select, [role=dialog]") !== null)) return;
      event.preventDefault();
      setSide((s) => (s === "before" ? "after" : "before"));
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [flip]);

  // What the frames say of themselves: a page shown by an overlay that doesn't compare isn't scrolled along.
  const [status, setStatus] = useState<Record<CompareSide, FrameStatus | null>>({ before: null, after: null });
  const onStatus = useCallback((at: CompareSide, next: FrameStatus | null) => setStatus((s) => (s[at]?.ready === next?.ready && s[at]?.compares === next?.compares ? s : { ...s, [at]: next })), []);
  const unsynced = (status.before?.ready === true && !status.before.compares) || (status.after?.ready === true && !status.after.compares);
  const togetherRef = useRef(together && !unsynced);
  togetherRef.current = together && !unsynced;
  const onScroll = useCallback((from: CompareSide, position: ScrollPosition) => void relayScroll(from, position, { before, after }, togetherRef.current), [before, after]);
  const onShowing = useCallback(
    (from: CompareSide, path: string, own: boolean) => {
      // A page the person went to inside a frame: both frames show it.
      const now = from === "before" ? shown?.before : shown?.after;
      if (own || (now !== null && now !== undefined && samePath(now, path))) return;
      replace({ ...searchRef.current, path, ...(site ? { site } : {}) });
    },
    [shown, replace, site],
  );
  const onFocus = useCallback(
    (focus: FocusRequest) => {
      // A region of another of the changeset's entries clicked in a frame selects it, on the same page.
      if (focus.entry === selectedId || !rows.some((e) => e.id === focus.entry)) return;
      replace({ ...searchRef.current, entry: focus.entry, path: searchRef.current.path ?? shown?.after ?? shown?.before ?? undefined });
    },
    [selectedId, rows, replace, shown],
  );

  // Each side labels an entry with its own title: After with the changeset's, Before with the one it has outside the
  // changeset (read as the review page reads references; an entry the changeset creates isn't on Before, so isn't read). A
  // published changeset's Before reads each entry at the version it replaced (`id@version`, M24-C), its After keeps the title
  // changesets.compare gives.
  const outsideRefs = useMemo(
    (): { entry: string; ref: string }[] =>
      published
        ? published.entries.flatMap((e) => {
            const replaced = e.kind === "created" ? null : (e.parts.find((p) => p.before !== null)?.before ?? null);
            return replaced === null ? [] : [{ entry: e.entry, ref: `${e.entry}@${replaced}` }];
          })
        : changeset.entries.filter((e) => !e.created).map((e) => ({ entry: e.id, ref: e.id })),
    [published, changeset.entries],
  );
  const outside = useQueries({
    queries: outsideRefs.map(({ ref }) => ({
      queryKey: ["entry", ref],
      queryFn: async () => {
        try {
          const read = await api.call("entries.get", { entry: ref });
          return { title: read.sys.title, type: read.type };
        } catch {
          return null;
        }
      },
      staleTime: 60_000,
    })),
  });
  const beforeTitles = useMemo(() => new Map(outsideRefs.map(({ entry }, i) => [entry, outside[i]?.data?.title ?? null])), [outsideRefs, outside]);

  // A published changeset's selected entry: its field changes between the versions of each part (entries.diff).
  const publishedDiff = usePublishedDiff(published ? (selected?.compared ?? null) : null);
  const selectedDiff = published ? (publishedDiff.diff ?? undefined) : selectedId === null ? undefined : diffOf.get(selectedId);

  // The outlines: every changed entry, the changed fields only where they are read (every entry's in an open changeset, the
  // selected one's in a published one), each labelled with its type and its title on that side.
  const outlines = useMemo((): { before: OutlineSet; after: OutlineSet } | null => {
    if (!outlined) return null;
    const after: Record<string, string> = {};
    const before: Record<string, string> = {};
    const list = rows.map((e) => {
      const type = typeLabel(model, e.type);
      after[e.id] = `${type}: ${e.title ?? t("entry.untitled")}`;
      const was = beforeTitles.get(e.id);
      before[e.id] = was ? `${type}: ${was}` : type;
      const paths = changedPathsOf(published ? (e.id === selectedId ? selectedDiff : undefined) : diffOf.get(e.id));
      return paths ? { entry: e.id, paths } : { entry: e.id };
    });
    return { before: { entries: list, style: "dashed", labels: before }, after: { entries: list, style: "solid", labels: after } };
  }, [outlined, rows, diffOf, t, model, beforeTitles, published, selectedId, selectedDiff]);

  const changedValues = useMemo(() => (selectedDiff?.parts ?? []).flatMap((part) => part.changes.flatMap((change) => [change.before, change.after])), [selectedDiff]);
  const titles = useReferenceTitles(changedValues);

  const actions = reviewActions(changeset.state, changeset.review);
  const mayApprove = access.data === undefined || (access.data.approve && mayRun(access.data, "changesets.approve"));
  const busy = decision.approve.isPending || decision.reject.isPending || diffPages.isFetching || complete === undefined;
  const title = changesetTitle(changeset, i18n);
  const none = { title: t("compare.placeholder.none"), text: t("compare.placeholder.noneText") };
  // Why a side has no page is said of the entry the page shown is of, which a new pick isn't yet.
  const ownShown = shown?.key === "own" ? (rows.find((e) => e.id === last?.entry) ?? null) : null;
  const placeholderBefore =
    ownShown?.created ? (published ? { title: t("compare.placeholder.createdTitle"), text: t("compare.placeholder.createdText") } : { title: t("compare.placeholder.newTitle"), text: t("compare.placeholder.newText") }) : none;
  const placeholderAfter =
    ownShown?.down
      ? published
        ? { title: t("compare.placeholder.tookDownTitle"), text: t("compare.placeholder.tookDownText", { path: shown?.before ?? shown?.label ?? "/" }) }
        : { title: t("compare.placeholder.downTitle"), text: t("compare.placeholder.downText") }
      : none;
  const labels = published ? { before: t("compare.published.before"), after: t("compare.published.after") } : { before: t("compare.before"), after: t("compare.after") };
  const publishedMeta = published?.publishedAt
    ? published.publishedBy
      ? t("compare.published.meta", { when: i18n.dateTime(published.publishedAt), who: actorName(published.publishedBy, i18n) })
      : t("compare.published.metaWhen", { when: i18n.dateTime(published.publishedAt) })
    : null;
  const moved = published && publishedOwn?.previous ? { from: publishedOwn.previous, to: publishedOwn.after ?? publishedOwn.before ?? "/" } : null;

  let frames;
  if (site === null || (railPages !== null && chosen === null)) {
    frames = (
      <div className="compare-frames compare-frames-empty">
        <EmptyState icon="preview" title={t("compare.noPage.title")}>
          <p>{t("compare.noPage.text")}</p>
        </EmptyState>
      </div>
    );
  } else if (shown === null) {
    frames = <Loading label={t("compare.pages.loading")} />;
  } else if (template === null || origin === null) {
    const label = siteLabelOf(sites, site, i18n.lang);
    frames = (
      <div className="compare-frames compare-frames-empty">
        <EmptyState icon="preview" title={t("compare.noPreviewOn.title", { site: label })}>
          <p data-testid="compare-no-preview">{t("compare.noPreviewOn.text", { site: label, key: `Aronia:Sites:${site}:PreviewUrl` })}</p>
        </EmptyState>
      </div>
    );
  } else {
    // A pick is brought into view once it is the entry selected and its page is known, never on the page kept meanwhile.
    // Another site's preview (or another locale's host) is a frame of its own, or it would open at the path the last one showed.
    const common = { template, site, changeset: id, linkLocale, device, fallback: selectedId, reveal: chosen !== null && reveal?.entry === selectedId ? reveal : null, onScroll, onShowing, onFocus, onStatus, versions: published !== null };
    frames = (
      <div key={`${site} ${linkLocale ?? ""}`} className="compare-frames" data-flip={flip ? "true" : undefined} data-device={device}>
        <CompareFrame {...common} side="before" label={labels.before} channel={before} path={shown.before} placeholder={placeholderBefore} hidden={flip && side !== "before"} live={live("before")} outline={outlines?.before ?? null} />
        <CompareFrame {...common} side="after" label={labels.after} channel={after} path={shown.after} placeholder={placeholderAfter} hidden={flip && side !== "after"} live={live("after")} outline={outlines?.after ?? null} />
      </div>
    );
  }

  return (
    <main className="compare" id="main" data-testid="compare" data-flip={flip ? "true" : undefined} aria-labelledby="compare-title">
      <CompareBar
        id={id}
        title={title}
        badges={
          <>
            <StateBadge state={changeset.state} testId="state" />
            {changeset.kind !== "named" ? <span className="chip">{kindLabel(changeset.kind)}</span> : null}
            <ReviewBadges approved={changeset.review.approved && changeset.state !== "approved"} stale={changeset.review.approvalStale} />
          </>
        }
        decision={decision}
        canApprove={!published && actions.canApprove && mayApprove}
        canReject={!published && actions.canReject && mayRun(access.data, "changesets.reject")}
        busy={busy}
        meta={publishedMeta}
      />
      {decision.done || decision.problem ? (
        <div className="compare-notices">
          {decision.done ? (
            <Notice tone="success" role="status" testId="compare-done">
              <p>{decision.done}</p>
            </Notice>
          ) : null}
          {decision.problem ? <ProblemNotice problem={decision.problem} changeset={id} /> : null}
        </div>
      ) : null}
      <div className="compare-body">
        {phone ? null : (
          <CompareRail
            entries={entries}
            selected={selectedId}
            onSelect={onSelect}
            reviewed={reviewed}
            wording={wording}
            onReviewed={(entry, value) => setTick(entry.id, entry.fingerprint, value)}
            pages={railPages}
            withoutPage={withoutPage}
            current={chosen?.key ?? null}
            onPage={onPage}
          />
        )}
        <section className="compare-main" aria-label={t("compare.pagesRegion")}>
          {phone ? <ComparePicker entries={entries} selected={selectedId} onSelect={onSelect} reviewed={reviewed} wording={wording} pages={railPages} current={chosen?.key ?? null} onPage={onPage} /> : null}
          <CompareToolbar
            flip={flip}
            canSideBySide={!narrow && !older}
            onFlip={setFlipChosen}
            side={side}
            onSide={setSide}
            device={device}
            onDevice={(next) => replace({ ...searchRef.current, device: next })}
            outline={outlined}
            onOutline={setOutlined}
            together={together}
            onTogether={setTogether}
            unsynced={unsynced}
            older={older}
            labels={labels}
          />
          {selected?.compared ? <CompareNotes entry={selected.compared} moved={moved} /> : null}
          {selected && selectedRail ? (
            <button type="button" className="compare-skip" onClick={() => document.getElementById("compare-drawer-toggle")?.focus()} data-testid="compare-skip">
              {t("compare.skipToChanges")}
            </button>
          ) : null}
          {frames}
          {selected && selectedRail ? (
            <CompareDrawer
              title={selectedRail.title}
              type={typeLabel(model, selected.type)}
              open={drawerOpen}
              onOpen={onDrawer}
              reviewed={reviewed.has(selected.id)}
              wording={wording}
              onReviewed={(value) => setTick(selectedRail.id, selectedRail.fingerprint, value)}
            >
              {selectedDiff ? (
                <EntryChanges entry={selectedDiff} changeset={id} model={model} titles={titles} />
              ) : (published ? publishedDiff.pending : loaded === undefined) ? (
                <Loading label={t("review.loading")} />
              ) : (
                <p className="muted">{t("review.noFieldChanges")}</p>
              )}
            </CompareDrawer>
          ) : null}
        </section>
      </div>
    </main>
  );
}
