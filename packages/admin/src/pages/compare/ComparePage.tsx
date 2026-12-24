// The compare route (M24, docs/spec/13-admin.md#comparing-on-the-pages-m24): an open changeset's pages as they are
// published now (Before, a published-only token) and as they will be (After, the changeset's stack), or a published
// changeset's as they were before it and as it published them (each side a version overlay, M24-B2). Three views live
// in the address (`view=`: Text, Text and page, Pages; an entry that only changed text opens on text where there is
// room, anything else on Pages); change by change (`k`/`j`) marks the current field or changed block, scrolls the diff
// or drawer and moves the frames, whose selected entry is outlined with its changed blocks. The rail lists the entries
// with the reviewer's own ticks (Reviewed, or Checked for a published one) and the selected entry's uses disclosure;
// the bar decides (Approve…, Reject…), or says when and by whom it was published. The shell leaves it bare. A site's
// second frame loads only once its first said its overlay compares; an older overlay is shown one side at a time
// (`editor/preview/support.ts`). Holds no rule: the core decides every call.
import { RolesNotCounting } from "../../components/Shell.js";
import { useQueries, useQuery } from "@tanstack/react-query";
import { Link, useNavigate } from "@tanstack/react-router";
import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode, type UIEvent } from "react";
import { mayRun, useAccess, useAnyPreview, useApp, usePreviewTemplates, useSessionInfo, useSite } from "../../app.js";
import { EmptyState, Notice, StateBadge, useKindLabel, type Tone } from "../../components/ui.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { useReferenceTitles } from "../../components/useTitles.js";
import { useDocumentTitle, useI18n } from "../../i18n/i18n.js";
import { readForm, typeLabel } from "../../model/form.js";
import { siteLabelOf } from "../../model/site.js";
import { actorName, changesetTitle, reviewActions } from "../../model/review.js";
import { usesByEntry } from "../../model/uses.js";
import { useMediaQuery } from "../../editor/preview/layout.js";
import { entryPlaces } from "../../editor/preview/changesetPage.js";
import { supportKey, usePreviewSupport } from "../../editor/preview/support.js";
import { PreviewChannel, previewOrigin, samePath, sitePath, MAX_OUTLINE_BLOCKS, type FocusRequest, type OutlineBlock, type OutlineSet, type ScrollPosition } from "../../editor/preview/link.js";
import { defaultCompareView, listEntryChanges, outlineBlocks, outlineWindow } from "../../model/changes.js";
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
import { compareHref, type CompareDevice, type CompareSearch, type CompareView } from "./search.js";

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

/** Whether any dialog is open: the compare route's shortcuts stay quiet then, wherever focus is. */
function dialogOpen(): boolean {
  return document.querySelector('[role="dialog"], [role="alertdialog"], dialog[open], [aria-modal="true"]') !== null;
}

/** A page the person went to inside a frame: shown on both sides. */
function pageAt(path: string, site: string | null, locale: string | null): ComparedPage {
  return { key: `path:${path}`, label: path, via: null, before: path, after: path, site, locale };
}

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
      <RolesNotCounting />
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
  // The rail's entries and the ticks kept for this person (Checked, for a published changeset, bound to the versions it published).
  const { ticks, set: setTick } = useReviewed(user, id);
  const entries = useMemo(
    (): RailEntry[] =>
      published
        ? published.entries.map((entry) => {
            const badges: { tone: Tone; label: string }[] = [];
            if (entry.kind === "created") badges.push({ tone: "success", label: t("review.newEntry") });
            if (isTakenDown(entry)) badges.push({ tone: "danger", label: t("compare.takenDown") });
            if (entry.kind === "moved") badges.push({ tone: "neutral", label: t("compare.badge.moved") });
            if (entry.changedAgain) badges.push({ tone: "warning", label: t("compare.badge.again") });
            return {
              id: entry.entry,
              title: entry.title ?? t("entry.untitled"),
              type: typeLabel(model, entry.type),
              badges,
              fingerprint: publishedFingerprint(entry),
            };
          })
        : changeset.entries.map((entry: ChangesetEntry) => {
            const down = takesDown(entry);
            const badges: { tone: Tone; label: string }[] = [];
            if (entry.created) badges.push({ tone: "success", label: t("review.newEntry") });
            if (down) badges.push({ tone: "danger", label: t("compare.takenDown") });
            if (entry.changes.some((c) => c.kind === "move")) badges.push({ tone: "neutral", label: t("compare.badge.moved") });
            return {
              id: entry.id,
              title: entry.title ?? t("entry.untitled"),
              type: typeLabel(model, entry.type),
              badges,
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
  // the page they show (only the rail says it is loading), or go where the person goes inside one of them meanwhile.
  const kept = useRef<(ComparedPage & { entry: string | null }) | null>(null);
  if (railPages !== null) {
    kept.current = chosen && { ...chosen, entry: selectedId, site: chosen.site ?? search.site ?? own?.site ?? sites[0]?.id ?? null, locale: chosen.locale ?? search.locale ?? placeLocale };
  } else if (kept.current !== null && search.path !== undefined && !isAt(kept.current, search.path)) {
    kept.current = { ...kept.current, ...pageAt(search.path, search.site ?? kept.current.site, kept.current.locale) };
  }
  const shown = kept.current;
  const site = shown ? shown.site : (search.site ?? own?.site ?? sites[0]?.id ?? null);
  const locale = shown ? shown.locale : (search.locale ?? placeLocale);
  const linkLocale = sites.find((s) => s.id === site)?.urlStrategy === "hostPerLocale" ? locale : null;
  // The page's site's preview address (a host per locale: the locale's), or null when that site has none here.
  const template = site === null ? null : templateOf(site, linkLocale);
  const origin = template ? previewOrigin(template) : null;

  // Side by side or flip (always below about 1100 px), the side flip shows (F toggles it), the width, the outlines and the scrolling.
  const narrow = useMediaQuery(FLIP_QUERY);
  const phone = useMediaQuery(PHONE_QUERY);
  const short = useMediaQuery(SHORT_QUERY);
  const touch = useMediaQuery("(pointer: coarse), (hover: none)");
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
      replace({ ...searchRef.current, entry: focus.entry, path: searchRef.current.path ?? shown?.after ?? shown?.before ?? undefined, ...(site ? { site } : {}) });
    },
    [selectedId, rows, replace, shown, site],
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

  // A published changeset's selected entry: its field changes between the versions of each part (entries.diff). While
  // those are pending, its diff is unknown (not a diff without parts), so the previous view is kept.
  const publishedDiff = usePublishedDiff(published ? (selected?.compared ?? null) : null);
  const publishedPending = published !== null && selected !== null && publishedDiff.pending;
  const selectedDiff = published ? (publishedPending ? undefined : (publishedDiff.diff ?? undefined)) : selectedId === null ? undefined : diffOf.get(selectedId);

  // Change by change (M24): the entry's changes in reading order, the one being reviewed, and the view that leads.
  const entryChanges = useMemo(() => (selectedDiff ? listEntryChanges(selectedDiff, model) : []), [selectedDiff, model]);
  const entryKey = selectedId ?? "";
  const [changeState, setChangeState] = useState<{ entry: string; key: string | null; edge: "first" | "last" | null }>({ entry: entryKey, key: null, edge: null });
  const changeAt = changeState.entry === entryKey ? changeState : { entry: entryKey, key: null, edge: null as "first" | "last" | null };
  const currentIndex =
    entryChanges.length === 0 ? -1 : changeAt.edge === "last" ? entryChanges.length - 1 : changeAt.edge === "first" ? 0 : Math.max(0, entryChanges.findIndex((c) => c.key === changeAt.key));
  const current = currentIndex >= 0 ? entryChanges[currentIndex]! : null;
  const currentKey = current?.key ?? null;
  const currentKeyRef = useRef(currentKey);
  currentKeyRef.current = currentKey;
  const entryChangesRef = useRef(entryChanges);
  entryChangesRef.current = entryChanges;
  const rowIndex = rows.findIndex((r) => r.id === selectedId);

  // How the route leads: Text, Text and page, or Pages. With no choice in the address the entry decides: only text and
  // rich-text (without components) field changes open on Text and page where there is room, else Text; anything else on
  // Pages. A diff still loading or a published diff still pending chooses nothing yet: the previous view stays (so the
  // view never flashes between defaults, nor goes both -> pages -> both as a published entry's parts arrive).
  const room = !narrow && !phone;
  const diffKnown = published ? selected !== null && !publishedDiff.pending : selectedDiff !== undefined || complete !== undefined;
  const viewEntry = selected === null ? null : (selectedDiff ?? (diffKnown ? { type: selected.type, created: selected.created, parts: [], changes: [] } : null));
  const defaultView = viewEntry === null ? null : defaultCompareView(viewEntry, model, room, phone);
  const noPage = railPages !== null && chosen === null;
  const lastView = useRef<CompareView | null>(null);
  if (!noPage && (search.view !== undefined || defaultView !== null)) lastView.current = search.view ?? defaultView;
  const rawView: CompareView | null = noPage ? "text" : (search.view ?? defaultView ?? lastView.current);
  const view: CompareView | null = rawView === null ? null : phone ? (rawView === "pages" ? "pages" : "text") : rawView;
  const showText = view === "text" || view === "both";
  const showFrames = view === "pages" || view === "both";
  // In Text and page one frame shows (both are kept loaded); in Pages flip mode shows one.
  const singleFrame = view === "both" || (view === "pages" && flip);
  const showSideToggle = view === "both" || (view === "pages" && flip);

  // The selected paragraph's change in the frames: its block where it has one, else its field, else the entry.
  const frameTargets = useMemo(() => {
    if (selectedId === null) return { before: null, after: null };
    const base = (block: OutlineBlock | undefined, path: string | undefined) => ({
      entry: selectedId,
      ...(path !== undefined && path.length > 0 ? { path } : {}),
      ...(block !== undefined ? { block } : {}),
    });
    if (current === null) return { before: { entry: selectedId }, after: { entry: selectedId } };
    if (current.kind === "block" || current.kind === "tableRow") {
      const before = current.scrollBefore ?? current.before;
      const after = current.scrollAfter ?? current.after;
      return {
        before: base(before, current.beforeComponent ?? current.path),
        after: base(after, current.afterComponent ?? current.path),
      };
    }
    return { before: base(undefined, current.path.length > 0 ? current.path : undefined), after: base(undefined, current.path.length > 0 ? current.path : undefined) };
  }, [selectedId, current]);

  // A new request whenever the entry, the change or the view changes; a page pick asks again for the same change.
  const [revealSeq, setRevealSeq] = useState(0);
  const lastRevealed = useRef("");
  useEffect(() => {
    const token = `${selectedId ?? ""}|${currentKey ?? ""}|${view ?? ""}`;
    if (lastRevealed.current === token) return;
    lastRevealed.current = token;
    setRevealSeq((s) => s + 1);
  }, [selectedId, currentKey, view]);
  const revealBefore: RevealRequest | null = frameTargets.before === null ? null : { ...frameTargets.before, seq: revealSeq };
  const revealAfter: RevealRequest | null = frameTargets.after === null ? null : { ...frameTargets.after, seq: revealSeq };

  // Scrolling the diff (the text column, or the drawer in Pages) moves the current change and the page; choosing a change
  // scrolls the diff to it. A programmatic scroll that lands on its target is not the person's.
  const textDiffRef = useRef<HTMLElement | null>(null);
  const drawerRef = useRef<HTMLElement | null>(null);
  const scrolledFromDiff = useRef(false);
  const ignoringScroll = useRef(false);
  const ignoringTimer = useRef<ReturnType<typeof setTimeout> | null>(null);
  const changeNode = (container: HTMLElement, key: string): HTMLElement | null => {
    for (const el of container.querySelectorAll<HTMLElement>("[data-change-key]")) if (el.dataset["changeKey"] === key) return el;
    return null;
  };
  const scrollChangeIntoView = (container: HTMLElement | null, key: string | null) => {
    if (container === null || key === null) return;
    const el = changeNode(container, key);
    if (el === null) return;
    // A field's first change keeps the field's label in sight; later changes of it may scroll the block to the top.
    let target = el;
    const field = el.closest<HTMLElement>(".field-diff");
    if (field !== null && field !== el && field.querySelector<HTMLElement>("[data-change-key]") === el) {
      target = field.querySelector<HTMLElement>(".field-name") ?? el;
    }
    const containerRect = container.getBoundingClientRect();
    const inView = (rect: DOMRect) => rect.height > 0 && rect.top >= containerRect.top - 1 && rect.bottom <= containerRect.bottom + 1;
    // Opening a change already in view leaves the view where it is (so its field label isn't scrolled past).
    if (inView(el.getBoundingClientRect()) && (target === el || inView(target.getBoundingClientRect()))) return;
    const topOffset = view === "pages" ? 60 : 12;
    const max = Math.max(0, container.scrollHeight - container.clientHeight);
    const next = Math.max(0, Math.min(Math.round(container.scrollTop + target.getBoundingClientRect().top - containerRect.top - topOffset), max));
    if (Math.abs(container.scrollTop - next) < 1) return;
    // Ignore the scroll events this move causes (and no more): a change near the bottom clamps at the end, where the
    // element we scrolled to cannot reach the reading line, so reading the scroll event as the person's would loop.
    ignoringScroll.current = true;
    if (ignoringTimer.current !== null) clearTimeout(ignoringTimer.current);
    ignoringTimer.current = setTimeout(() => {
      ignoringScroll.current = false;
      ignoringTimer.current = null;
    }, 120);
    container.scrollTop = next;
  };
  useEffect(() => {
    const fromScroll = scrolledFromDiff.current;
    scrolledFromDiff.current = false;
    const container = view === "pages" ? drawerRef.current : showText ? textDiffRef.current : null;
    if (!fromScroll) scrollChangeIntoView(container, currentKey);
  }, [selectedId, currentKey, view, showText, drawerOpen]);

  const onDiffScroll = (event: UIEvent<HTMLElement>) => {
    const container = event.currentTarget;
    const items = [...container.querySelectorAll<HTMLElement>("[data-change-key]")];
    if (items.length === 0) return;
    const line = container.getBoundingClientRect().top + (view === "pages" ? 80 : 32);
    let key: string | null = null;
    for (const el of items) {
      const rect = el.getBoundingClientRect();
      if (rect.height > 0 && rect.top <= line) key = el.dataset["changeKey"] ?? null;
    }
    if (key === null) key = items[0]?.dataset["changeKey"] ?? null;
    if (key === null || key === currentKeyRef.current) return;
    if (ignoringScroll.current) return;
    scrolledFromDiff.current = true;
    setChangeState({ entry: entryKey, key, edge: null });
  };

  const selectRow = (entry: string, edge: "first" | "last" | null = null) => {
    scrolledFromDiff.current = false;
    setChangeState({ entry, key: null, edge });
    if (entry === selectedId) setRevealSeq((s) => s + 1);
    replace({ entry, ...(searchRef.current.device ? { device: searchRef.current.device } : {}), ...(searchRef.current.view ? { view: searchRef.current.view } : {}) });
  };
  const onSelect = (entry: string) => selectRow(entry, null);
  const onPage = (page: RailPage) => {
    const at = railPages?.find((p) => p.key === page.key);
    setRevealSeq((s) => s + 1);
    replace({ ...searchRef.current, path: page.key === "own" ? (at?.after ?? at?.before ?? undefined) : (at?.after ?? undefined), ...(at?.site ? { site: at.site } : {}), ...(at?.locale ? { locale: at.locale } : {}) });
  };
  const moveChange = (delta: number) => {
    const list = entryChangesRef.current;
    const key = currentKeyRef.current;
    const at = key === null ? -1 : list.findIndex((c) => c.key === key);
    if (at >= 0) {
      const next = at + delta;
      if (next >= 0 && next < list.length) {
        scrolledFromDiff.current = false;
        setChangeState({ entry: entryKey, key: list[next]!.key, edge: null });
        return;
      }
    }
    const nextRow = rows[rowIndex + delta];
    if (nextRow) selectRow(nextRow.id, delta > 0 ? "first" : "last");
  };
  const canPreviousChange = currentIndex > 0 || rowIndex > 0;
  const canNextChange = (currentIndex >= 0 && currentIndex < entryChanges.length - 1) || rowIndex < rows.length - 1;
  const onReviewedNext = () => {
    if (selectedId === null) return;
    if (selectedRail) setTick(selectedRail.id, selectedRail.fingerprint, true);
    const start = rows.findIndex((r) => r.id === selectedId);
    for (let q = 1; q < rows.length; q++) {
      const cand = rows[(start + q) % rows.length]!;
      if (cand.id === selectedId) continue;
      if (!reviewed.has(cand.id)) {
        selectRow(cand.id, "first");
        return;
      }
    }
  };
  const onView = (next: CompareView) => replace({ ...searchRef.current, view: next });
  useEffect(() => {
    if (!showSideToggle) return;
    const onKey = (event: KeyboardEvent) => {
      if (event.key !== "f" && event.key !== "F") return;
      if (event.altKey || event.ctrlKey || event.metaKey || event.defaultPrevented || dialogOpen()) return;
      const at = event.target instanceof HTMLElement ? event.target : null;
      if (at !== null && (at.isContentEditable || at.closest("input, textarea, select, [role=dialog], [role=menu], [role=listbox]") !== null)) return;
      event.preventDefault();
      setSide((s) => (s === "before" ? "after" : "before"));
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [showSideToggle]);
  useEffect(() => {
    const onKey = (event: KeyboardEvent) => {
      const key = event.key.toLowerCase();
      if (key !== "j" && key !== "k") return;
      if (event.altKey || event.ctrlKey || event.metaKey || event.shiftKey || event.defaultPrevented || dialogOpen()) return;
      const at = event.target instanceof HTMLElement ? event.target : null;
      if (at !== null && (at.isContentEditable || at.closest("input, textarea, select, [role=dialog], [role=menu], [role=listbox]") !== null)) return;
      event.preventDefault();
      moveChange(key === "j" ? 1 : -1);
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [selectedId, currentKey, view]);

  // The outlines: only the selected entry (both an open changeset and a published one), its changed fields where they
  // are read, and its changed blocks inside the rich text fields; labelled with its type and its title on that side.
  // A click on another entry's region still selects it.
  const outlineInfo = useMemo(
    () => (selectedDiff ? outlineBlocks(entryChanges, currentKey) : { before: [], after: [], beforeComponents: [], afterComponents: [] }),
    [selectedDiff, entryChanges, currentKey],
  );
  const outlines = useMemo((): { before: OutlineSet; after: OutlineSet } | null => {
    if (!outlined || selected === null) return null;
    const type = typeLabel(model, selected.type);
    const after = { [selected.id]: `${type}: ${selected.title ?? t("entry.untitled")}` };
    const was = beforeTitles.get(selected.id);
    const before = { [selected.id]: was ? `${type}: ${was}` : type };
    // A rich-text change with blocks or components names them instead of its whole field: a field with a one-sided
    // block gets no field outline on the side that lacks it, and a component gets its own address (`body[k:q]`).
    const changed = selectedDiff ? changedPathsOf(selectedDiff) : undefined;
    const richPaths = [...new Set(entryChanges.filter((c) => c.kind === "block" || c.kind === "tableRow").map((c) => c.path))];
    const side = (blocks: OutlineBlock[], components: string[], current: number | undefined, currentComponent: string | undefined) => {
      const window = outlineWindow(blocks, current, MAX_OUTLINE_BLOCKS);
      return {
        entry: selected.id,
        ...(changed !== undefined ? { paths: [...changed], coveredPaths: [...richPaths] } : {}),
        ...(components.length > 0 ? { componentPaths: [...components] } : {}),
        ...(window.items.length > 0 ? { blocks: window.items } : {}),
        ...(window.current !== undefined ? { current: window.current } : {}),
        ...(currentComponent !== undefined ? { currentPath: currentComponent } : {}),
      };
    };
    return {
      before: { entries: [side(outlineInfo.before, outlineInfo.beforeComponents, outlineInfo.currentBefore, outlineInfo.currentComponentBefore)], style: "dashed", labels: before },
      after: { entries: [side(outlineInfo.after, outlineInfo.afterComponents, outlineInfo.currentAfter, outlineInfo.currentComponentAfter)], style: "solid", labels: after },
    };
  }, [outlined, selected, selectedDiff, entryChanges, outlineInfo, t, model, beforeTitles]);

  const changedValues = useMemo(() => (selectedDiff?.parts ?? []).flatMap((part) => part.changes.flatMap((change) => [change.before, change.after])), [selectedDiff]);
  const titles = useReferenceTitles(changedValues);

  const actions = reviewActions(changeset.state, changeset.review);
  const mayApprove = access.data === undefined || (access.data.approve && mayRun(access.data, "changesets.approve"));
  const busy = decision.approve.isPending || decision.reject.isPending || diffPages.isFetching || complete === undefined;
  const title = changesetTitle(changeset, i18n);
  const none = { title: t("compare.placeholder.none"), text: t("compare.placeholder.noneText") };
  // Why a side has no page is said of the entry the page shown is of, which a new pick isn't yet.
  const ownShown = shown?.key === "own" ? (rows.find((e) => e.id === shown.entry) ?? null) : null;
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

  let frames: ReactNode = null;
  if (showFrames) {
    if (site === null) {
      frames = (
        <div key="compare-frames" className="compare-frames compare-frames-empty">
          <EmptyState icon="preview" title={t("compare.noPage.title")}>
            <p>{t("compare.noPage.text")}</p>
          </EmptyState>
        </div>
      );
    } else if (shown === null) {
      frames = <Loading key="compare-frames" label={t("compare.pages.loading")} />;
    } else if (template === null || origin === null) {
      const label = siteLabelOf(sites, site, i18n.lang);
      frames = (
        <div key="compare-frames" className="compare-frames compare-frames-empty">
          <EmptyState icon="preview" title={t("compare.noPreviewOn.title", { site: label })}>
            <p data-testid="compare-no-preview">{t("compare.noPreviewOn.text", { site: label, key: `Aronia:Sites:${site}:PreviewUrl` })}</p>
          </EmptyState>
        </div>
      );
    } else {
      // A pick is brought into view once it is the entry selected and its page is known, never on the page kept meanwhile.
      // Another site's preview (or another locale's host) is a frame of its own, or it would open at the path the last one showed.
      const common = { template, site, changeset: id, linkLocale, device, fallback: selectedId, onScroll, onShowing, onFocus, onStatus, versions: published !== null };
      const revealReady = chosen !== null;
      frames = (
        <div key={`compare-frames:${site}:${linkLocale ?? ""}`} className="compare-frames" data-single={singleFrame ? "true" : undefined} data-flip={flip ? "true" : undefined} data-device={device}>
          <CompareFrame
            {...common}
            side="before"
            label={labels.before}
            channel={before}
            path={shown.before}
            placeholder={placeholderBefore}
            hidden={singleFrame && side !== "before"}
            live={live("before")}
            outline={outlines?.before ?? null}
            reveal={revealReady ? revealBefore : null}
          />
          <CompareFrame
            {...common}
            side="after"
            label={labels.after}
            channel={after}
            path={shown.after}
            placeholder={placeholderAfter}
            hidden={singleFrame && side !== "after"}
            live={live("after")}
            outline={outlines?.after ?? null}
            reveal={revealReady ? revealAfter : null}
          />
        </div>
      );
    }
  }

  const diffPending = published ? publishedDiff.pending : loaded === undefined;
  const diffPane =
    selected !== null && selectedRail !== null ? (
      <section key="compare-diff" className="compare-diff-pane" ref={textDiffRef} onScroll={onDiffScroll} aria-label={t("compare.drawer.title", { title: selectedRail.title })} data-testid="compare-diff">
        <div className="compare-diff-body">
          <h2 className="visually-hidden">{t("compare.drawer.title", { title: selectedRail.title })}</h2>
          {selectedDiff ? (
            <EntryChanges entry={selectedDiff} changeset={id} model={model} titles={titles} currentChange={currentKey} />
          ) : diffPending ? (
            <Loading label={t("review.loading")} />
          ) : (
            <p className="muted">{t("review.noFieldChanges")}</p>
          )}
        </div>
      </section>
    ) : null;
  const workspace =
    view === null ? (
      <div key="compare-workspace" className="compare-workspace" data-loading="true">
        <Loading label={t("compare.pages.loading")} />
      </div>
    ) : (
      <div key="compare-workspace" className="compare-workspace" data-view={view} data-single={singleFrame ? "true" : undefined}>
        {showText ? diffPane : null}
        {showFrames ? frames : null}
      </div>
    );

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
            view={view}
            onView={onView}
            showView={!noPage}
            phone={phone}
            touch={touch}
            changeIndex={Math.max(0, currentIndex)}
            changeCount={entryChanges.length}
            canPreviousChange={canPreviousChange}
            canNextChange={canNextChange}
            onPreviousChange={() => moveChange(-1)}
            onNextChange={() => moveChange(1)}
            onReviewedNext={onReviewedNext}
            reviewedWording={wording}
            canReviewedNext={selected !== null && selectedRail !== null && reviewed.size < entries.length}
            allReviewed={entries.length > 0 && reviewed.size === entries.length}
            flip={flip}
            canSideBySide={!narrow && !older}
            onFlip={setFlipChosen}
            showSideToggle={showSideToggle}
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
          {selected && selectedRail && view === "pages" ? (
            <button type="button" className="compare-skip" onClick={() => document.getElementById("compare-drawer-toggle")?.focus()} data-testid="compare-skip">
              {t("compare.skipToChanges")}
            </button>
          ) : null}
          {workspace}
          {selected && selectedRail && view === "pages" ? (
            <CompareDrawer
              title={selectedRail.title}
              type={typeLabel(model, selected.type)}
              open={drawerOpen}
              onOpen={onDrawer}
              reviewed={reviewed.has(selected.id)}
              wording={wording}
              onReviewed={(value) => setTick(selectedRail.id, selectedRail.fingerprint, value)}
              scrollRef={drawerRef}
              onScroll={onDiffScroll}
            >
              {selectedDiff ? (
                <EntryChanges entry={selectedDiff} changeset={id} model={model} titles={titles} currentChange={currentKey} />
              ) : diffPending ? (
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
