// A changeset under review (docs/spec/13-admin.md#comparing-on-the-pages-m24): the selected entry's page on the stage (as it
// will be, before and after side by side, or beside its text) with what the changeset changes outlined, or its changes as a
// document where no page shows it; the entries and their changes in the panel; the steps, the view and the actions in the
// bar. The frames are mounted the first time a page shows and stay, whatever the change, the view or the panel does. What is
// shown is in the address. Holds no rule: what changed, what stops it and what a press does are the core's answers.
import { useQueries } from "@tanstack/react-query";
import { Link, useNavigate } from "@tanstack/react-router";
import { useCallback, useMemo, useRef, useState, type MouseEvent, type ReactNode } from "react";
import { mayRun, useAccess, useAnyPreview, useApp, useHasPreview, useSite, type ChangesetRecord } from "../../app.js";
import { approversText } from "../../components/Approvers.js";
import { builtInLabel } from "../../components/fieldLabels.js";
import { BarSlot, PanelSlot, useCompactBar, useLentPanel } from "../../components/frame.js";
import { fieldNameOf } from "../../components/FieldDiff.js";
import { Icon } from "../../components/icons.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { Button, EmptyState, HashDetails, Notice } from "../../components/ui.js";
import { entryTitleQuery, useReferenceTitles } from "../../components/useTitles.js";
import { entriesWithPages } from "../../editor/preview/changesetPage.js";
import { useMediaQuery } from "../../editor/preview/layout.js";
import { PreviewChannel, samePath, type FocusRequest, type ScrollPosition } from "../../editor/preview/link.js";
import { supportKey, usePreviewSupport } from "../../editor/preview/support.js";
import type { EditorSearch } from "../../editor/search.js";
import { useI18n } from "../../i18n/i18n.js";
import { defaultCompareView, listEntryChanges } from "../../model/changes.js";
import { topField } from "../../model/diff.js";
import type { FormModel } from "../../model/form.js";
import { actorName, changesetOffers, changesetTitle, reviewActions, reviewMain } from "../../model/review.js";
import { siteAddress, siteLabelOf } from "../../model/site.js";
import { openLocale, summaryOf, type Held } from "../changeset/ChangesetEntries.js";
import type { EntryDiff, LoadedDiff } from "../changeset/decision.js";
import { EntryChanges } from "../changeset/EntryChanges.js";
import type { FrameStatus, RevealRequest } from "../compare/CompareFrame.js";
import { CompareNotes } from "../compare/CompareNotes.js";
import { usePublishedDiff, type Comparison } from "../compare/published.js";
import { relayScroll, type CompareSide } from "../compare/scroll.js";
import type { CompareDevice, CompareSearch, CompareView, SinceShow } from "../compare/search.js";
import { useReviewRows, useTicks, type ReviewRow } from "./entries.js";
import { reviewLocale, useReviewPages, type ReviewPage } from "./pages.js";
import { ReviewActions, type Decision, type ReviewDialog } from "./ReviewActions.js";
import { ChangeSteps, DisplayItems, DisplayMenu, ReviewStrip, ViewControl, type ChangeStepsProps, type DisplayMenuProps } from "./ReviewBar.js";
import { ReviewChanges, ReviewEntries, ReviewPages } from "./ReviewEntries.js";
import { ReviewFrames } from "./ReviewFrames.js";
import { ReviewHistory } from "./ReviewHistory.js";
import { ReviewMessage } from "./ReviewMessage.js";
import { REVIEW_TITLE_ID, ReviewPanel } from "./ReviewPanel.js";
import { conflictSearch, isStopped, PROBLEMS_ID, ReviewProblems } from "./ReviewProblems.js";
import { sinceDiff, sinceMarks, useSinceReview } from "./since.js";
import { SinceNote } from "./SinceNote.js";
import { useAutoNavigate } from "../../navigation.js";
import { useLetterKeys, useStepScroll, useStepState } from "./steps.js";
import { changeTargets, useOutlines } from "./targets.js";

/** Below this width there is room for one page at a time. */
export const NARROW_QUERY = "(max-width: 1099px)";

/** A phone's screen: a page or its text, and the page drawn at a phone's width unless chosen otherwise. */
export const PHONE_QUERY = "(max-width: 759px)";

/** What is done with all of the changeset, so the core asks for the right to every entry in it. */
const WHOLE: ReadonlySet<string> = new Set(["changesets.requestReview", "changesets.publish", "changesets.schedule", "changesets.abandon"]);
/** Whether the panel shows the wording of the changes beside a page: this tab's last choice. */
const WORDING_KEY = "aronia:review:wording";

function readWording(): boolean {
  try {
    return sessionStorage.getItem(WORDING_KEY) !== "off";
  } catch {
    return true;
  }
}

/** How many changes an entry has. Kept with its diff and the model it was listed by, each another object once it is read again. */
const counted = new WeakMap<FormModel, WeakMap<EntryDiff, number>>();
function countChanges(diff: EntryDiff, model: FormModel): number {
  const known = counted.get(model) ?? new WeakMap<EntryDiff, number>();
  counted.set(model, known);
  const count = known.get(diff) ?? listEntryChanges(diff, model).length;
  known.set(diff, count);
  return count;
}

/** The states whose pages can be shown as they will be: until it is published or abandoned. */
function hasPages(state: string): boolean {
  return state === "open" || state === "in_review" || state === "approved" || state === "scheduled" || state === "failed";
}

export interface ReviewProps {
  view: ChangesetRecord;
  /** What it published, once it has. */
  published: (Comparison & { complete: boolean }) | null;
  loaded: LoadedDiff;
  /** Every page of the changes is here. */
  complete: boolean;
  fetching: boolean;
  /** Why the rest of the changes couldn't be read. */
  error: Error | null;
  /** Reads the changes again. */
  onRetry: () => void;
  validation: { result: Parameters<typeof ReviewProblems>[0]["result"]; error: Error | null; pending: boolean };
  model: FormModel;
  decision: Decision;
  search: CompareSearch;
  onSearch: (next: CompareSearch) => void;
}

export function Review({ view, published, loaded, complete, fetching, error, onRetry, validation, model, decision, search, onSearch }: ReviewProps) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const access = useAccess();
  const { sites } = useSite();
  const navigate = useNavigate();
  const autoNavigate = useAutoNavigate();
  const hasPreview = useHasPreview();
  const anyPreview = useAnyPreview();
  const id = view.id;
  const title = changesetTitle(view, i18n);
  const panel = useLentPanel("today");
  const panelShows = panel.shown === "today";
  const narrow = useMediaQuery(NARROW_QUERY);
  const phone = useMediaQuery(PHONE_QUERY);
  // A phone's bar: the steps and the sides are over it, and how the pages are shown is in its menu.
  const compact = useCompactBar() !== null;
  const hints = !useMediaQuery("(pointer: coarse), (hover: none)");

  const searchRef = useRef(search);
  searchRef.current = search;
  // The change to begin at is said once, on the way back from the editor.
  const replace = useCallback(
    (next: CompareSearch) => {
      const { change: _change, ...rest } = next;
      onSearch(rest);
    },
    [onSearch],
  );
  // A change of the address that the page makes by itself (a frame's message): not while the router is on its way to another path.
  const autoReplace = useCallback(
    (next: CompareSearch) => {
      const { change: _change, ...rest } = next;
      void autoNavigate({ to: "/changesets/$id", params: { id }, search: rest, replace: true });
    },
    [autoNavigate, id],
  );

  // The entries, the selected one and its changes.
  const allRows = useReviewRows(view, published?.entries ?? null, loaded, model);
  const { ticked, tick } = useTicks(id, allRows);
  // Reviewed before: only what changed since then, or everything with that marked.
  const since = useSinceReview(loaded, allRows, search, published === null && view.state !== "abandoned");
  const onlyChanged = since?.show === "changed";
  const rows = useMemo(() => (since === null || !onlyChanged ? allRows : allRows.filter((r) => since.changed.has(r.id)).map((r) => (r.diff === null ? r : { ...r, diff: sinceDiff(r.diff) }))), [allRows, since, onlyChanged]);
  const done = rows.filter((r) => ticked.has(r.id)).length;
  const toTick = rows.filter((r) => !r.unreadable).length;
  const wording = published ? "looked" : "reviewed";
  const row = rows.find((r) => r.id === search.entry) ?? rows[0] ?? null;
  const selected = row?.id ?? "";
  const at = rows.findIndex((r) => r.id === selected);
  const hidden = row?.unreadable === true;
  const publishedDiff = usePublishedDiff(row === null || row.unreadable ? null : row.compared);
  // An entry whose changes couldn't be read has some, which nothing here says are none.
  const retry = published ? publishedDiff.retry : row !== null && row.diff === null && error !== null ? onRetry : null;
  const diffPending = retry === null && row !== null && (published ? publishedDiff.pending : row.diff === null);
  const diff = diffPending || retry !== null ? undefined : ((published ? publishedDiff.diff : row?.diff) ?? undefined);
  const changes = useMemo(() => (diff ? listEntryChanges(diff, model) : []), [diff, model]);
  const marks = useMemo(() => (since !== null && !onlyChanged && diff ? sinceMarks(diff, changes, model) : null), [since, onlyChanged, diff, changes, model]);
  const values = useMemo(() => (diff?.parts ?? []).flatMap((part) => part.changes.flatMap((c) => [c.before, c.after])), [diff]);
  const titles = useReferenceTitles(values, id);

  // Change by change: where the person is is read before the pages, since its change's locale is the page to ask for.
  const textRef = useRef<HTMLElement>(null);
  const panelRef = useRef<HTMLDivElement>(null);
  const enterRef = useRef<(entry: string, edge: "first" | "last" | null) => void>(() => {});
  const start = useRef(search.change ?? null).current;
  const steps = useStepState({
    entry: selected,
    asked: search.entry ?? null,
    changes,
    start,
    neighbour: (delta) => rows[at + delta]?.id ?? null,
    onEntry: (entry, edge) => enterRef.current(entry, edge),
  });
  const locale = reviewLocale(diff, steps.current);

  // Its page, and how it is shown.
  const mayPreview = anyPreview && mayRun(access.data, "preview.createToken");
  const pagesOn = mayPreview && !hidden && (published !== null || hasPages(view.state));
  const pages = useReviewPages({ id, row, published: published !== null, search, enabled: pagesOn, locale });
  const page = pages.shown;
  const support = usePreviewSupport(page ? supportKey(page.template, page.site ?? "") : null);
  const older = support === "older";
  const roomForSides = !narrow && !older;
  const isNew = pages.isNew === true;
  const viewEntry = row === null || diffPending || retry !== null || pages.isNew === null ? null : (diff ?? { type: row.type, created: row.created, parts: [], changes: [] });
  // A page that is new has nothing to stand beside.
  const fallbackView: CompareView | null = retry !== null ? "text" : viewEntry === null ? null : isNew ? "page" : defaultCompareView(viewEntry, model, !narrow, phone);
  const sinceView = onlyChanged && fallbackView === "pages" ? "page" : fallbackView;
  const lastView = useRef<CompareView | null>(null);
  const wanted = search.view ?? sinceView ?? lastView.current;
  if (wanted !== null && pages.none === null && retry === null) lastView.current = wanted;
  const fits = (v: CompareView): CompareView => (v === "pages" && !roomForSides ? "page" : v === "both" && phone ? "text" : v);
  const shows: CompareView | null = pages.none !== null ? "text" : wanted === null ? null : fits(wanted);
  const showsText = shows === "text" || shows === "both";
  const showsPage = shows !== null && shows !== "text";
  const single = shows !== "pages";
  const views: CompareView[] = ["page", ...(roomForSides ? (["pages"] as const) : []), ...(phone ? [] : (["both"] as const)), "text"];
  const [showsWording, setShowsWording] = useState(readWording);
  const onShowWording = (next: boolean) => {
    setShowsWording(next);
    try {
      sessionStorage.setItem(WORDING_KEY, next ? "on" : "off");
    } catch {
      // Storage refused: the choice lasts for the page's life.
    }
  };
  const wordingInPanel = !showsText && showsWording;
  useStepScroll(
    steps.follow,
    () => (showsText ? textRef.current : (panelRef.current?.closest<HTMLElement>(".side-panel-body") ?? null)),
    `${showsText ? "text" : wordingInPanel ? "panel" : "none"}:${panelShows ? "open" : "closed"}`,
  );

  // Change by change.
  const [asked, setAsked] = useState(0);
  const select = (entry: string) => {
    if (entry === selected) setAsked((n) => n + 1);
    const { device, view: chosen, show } = searchRef.current;
    replace({ entry, ...(show ? { show } : {}), ...(device ? { device } : {}), ...(chosen ? { view: chosen } : {}) });
  };
  enterRef.current = (entry, edge) => {
    steps.enter(entry, edge);
    select(entry);
  };
  const pick = (entry: string) => {
    enterRef.current(entry, null);
    panel.picked();
  };
  const go = (key: string) => {
    steps.go(key);
    setAsked((n) => n + 1);
    panel.picked();
  };
  // Every change of the changeset is counted, so none of it is left behind unseen: the last one of an entry isn't the last.
  // A published one's are read entry by entry, and counted so.
  const counts = useMemo(() => (published !== null || rows.some((r) => r.diff === null) ? null : rows.map((r) => countChanges(r.diff!, model))), [published, rows, model]);
  const total = counts === null || changes.length === 0 ? changes.length : counts.reduce((sum, n) => sum + n, 0);
  const position = (counts === null ? 0 : counts.slice(0, Math.max(0, at)).reduce((sum, n) => sum + n, 0)) + Math.max(0, steps.index);
  const before = steps.index > 0 || at > 0;
  const after = (steps.index >= 0 && steps.index < changes.length - 1) || (at >= 0 && at < rows.length - 1);
  const [side, setSide] = useState<CompareSide>("after");
  useLetterKeys({
    j: () => (after ? steps.move(1) : undefined),
    k: () => (before ? steps.move(-1) : undefined),
    ...(showsPage && single && page ? { f: () => setSide((s) => (s === "before" ? "after" : "before")) } : {}),
  });
  const onNext = () => {
    if (row === null) return;
    tick(row, true);
    for (let step = 1; step < rows.length; step++) {
      const next = rows[(at + step) % rows.length]!;
      if (!next.unreadable && !ticked.has(next.id)) return enterRef.current(next.id, "first");
    }
  };

  // The frames: a channel for each side, for as long as the review shows.
  const channels = useMemo(() => ({ before: new PreviewChannel(), after: new PreviewChannel() }), []);
  const mounted = useRef(false);
  if (showsPage && page !== null) mounted.current = true;
  const device: CompareDevice = search.device ?? (phone ? "phone" : "desktop");
  const [outlined, setOutlined] = useState(true);
  const [together, setTogether] = useState(true);
  const [status, setStatus] = useState<Record<CompareSide, FrameStatus | null>>({ before: null, after: null });
  const onStatus = useCallback((of: CompareSide, next: FrameStatus | null) => setStatus((s) => (s[of]?.ready === next?.ready && s[of]?.compares === next?.compares ? s : { ...s, [of]: next })), []);
  const unsynced = (status.before?.ready === true && !status.before.compares) || (status.after?.ready === true && !status.after.compares);
  const togetherRef = useRef(true);
  togetherRef.current = together && !unsynced;
  const onScroll = useCallback((from: CompareSide, position: ScrollPosition) => void relayScroll(from, position, channels, togetherRef.current), [channels]);
  // A page the person went to inside a frame: both sides show it.
  const onShowing = useCallback(
    (from: CompareSide, path: string, own: boolean) => {
      const now = page?.[from] ?? null;
      if (own || (now !== null && samePath(now, path))) return;
      autoReplace({ ...searchRef.current, path, ...(page?.site ? { site: page.site } : {}) });
    },
    [page, autoReplace],
  );
  // A region of another of the changeset's entries pressed in a frame selects it, on the same page.
  const onFocus = useCallback(
    (focus: FocusRequest) => {
      if (focus.entry === selected || !rows.some((r) => r.id === focus.entry)) return;
      autoReplace({ ...searchRef.current, entry: focus.entry, path: searchRef.current.path ?? page?.after ?? page?.before ?? undefined, ...(page?.site ? { site: page.site } : {}) });
    },
    [selected, rows, autoReplace, page],
  );
  // Until a frame said that its site's overlay compares, one loads; for an older one, the side shown.
  const first: CompareSide = page !== null && page.before === null ? "after" : "before";
  const live = (of: CompareSide) => support === "compares" || (support === undefined ? of === first : of === side);

  // What the frames are asked to show. The entry's title before is the one it has outside the changeset, or had in the
  // version the changeset replaced.
  const replaced = row?.compared?.parts.find((p) => p.before !== null)?.before ?? null;
  const beforeRef = row === null || row.created || page === null ? null : published ? (replaced === null ? null : `${selected}@${replaced}`) : selected;
  const [wasTitled] = useQueries({ queries: (beforeRef === null ? [] : [beforeRef]).map((ref) => entryTitleQuery(api, ref, null, locale)) });
  const current = steps.current?.key ?? null;
  const changedOutlines = useOutlines({ on: outlined, row, isNew, diff, changes, current, titleBefore: wasTitled?.data?.title ?? null });
  // What changed since the review isn't marked on the page as it is on the site, which the reviewer's isn't either.
  const outlines = useMemo(() => (changedOutlines !== null && onlyChanged ? { ...changedOutlines, before: { ...changedOutlines.before, entries: [] } } : changedOutlines), [changedOutlines, onlyChanged]);
  const targets = useMemo(() => changeTargets(row?.id ?? null, steps.current), [row?.id, steps.current]);
  const seq = useRef({ token: "", value: 0 });
  const token = `${selected}|${current ?? ""}|${shows ?? ""}|${asked}`;
  if (seq.current.token !== token) seq.current = { token, value: seq.current.value + 1 };
  // Never on the page kept while the entry's own are read, or behind an entry without one.
  const ready = pages.chosen !== null && pages.none === null;
  const revealOf = (of: CompareSide): RevealRequest | null => (ready && targets[of] !== null ? { ...targets[of], seq: seq.current.value } : null);
  const onPage = (picked: ReviewPage) => {
    setAsked((n) => n + 1);
    replace({ ...searchRef.current, path: picked.after ?? picked.before ?? undefined, ...(picked.site ? { site: picked.site } : {}), ...(picked.locale ? { locale: picked.locale } : {}) });
    panel.picked();
  };

  const labels = published ? { before: t("compare.published.before"), after: t("compare.published.after") } : { before: t("compare.before"), after: t("compare.after") };
  // Why a side has no page is said of the entry the page is of, which a new pick isn't yet.
  const ownRow = page?.key === "own" ? (rows.find((r) => r.id === page.entry) ?? null) : null;
  const noneHere = { title: t("compare.placeholder.none"), text: t("compare.placeholder.noneText") };
  const placeholders = {
    before: !(ownRow?.created || (ownRow !== null && ownRow === row && isNew)) ? noneHere : published ? { title: t("compare.placeholder.createdTitle"), text: t("compare.placeholder.createdText") } : { title: t("compare.placeholder.newTitle"), text: t("compare.placeholder.newText") },
    after: !ownRow?.down
      ? noneHere
      : published
        ? { title: t("compare.placeholder.tookDownTitle"), text: t("compare.placeholder.tookDownText", { path: page?.before ?? page?.label ?? "/" }) }
        : { title: t("compare.placeholder.downTitle"), text: t("compare.placeholder.downText") },
  };

  // What the person can do.
  const actions = reviewActions(view.state, view.review);
  const mayApprove = access.data === undefined || (access.data.approve && mayRun(access.data, "changesets.approve"));
  // A decision, and publishing, are about all of it: not for someone who can't read an entry in it.
  const unreadable = allRows.some((r) => r.unreadable);
  const approvers = view.review.approvers ?? null;
  const canApprove = actions.canApprove && mayApprove && !unreadable && approvers?.you !== false;
  const canReject = actions.canReject && !unreadable && mayRun(access.data, "changesets.reject");
  const offers = changesetOffers(view.state, (op) => !(unreadable && WHOLE.has(op)) && mayRun(access.data, op), view.mayRename);
  const busy = decision.approve.isPending || decision.reject.isPending || fetching || !complete;
  const leads = reviewMain({ state: view.state, approved: view.review.approved, entries: rows.length, offers, canApprove, canReject, stopped: isStopped(view.conflicts, validation.result) });
  // Asking for approval is about all of it too: someone who reads it all has to.
  const askedByReader = view.state === "open" && unreadable && mayRun(access.data, "changesets.requestReview");
  const lead = askedByReader && leads.says !== null ? { ...leads, says: "review.asksReader.short" as const } : leads;
  const [dialog, setDialog] = useState<ReviewDialog>(null);
  // The page on the site, of the entry on the stage, once this person published it here.
  const own = decision.live.find((p) => p.entry === selected) ?? decision.live[0];
  const seen = view.state === "published" && own ? siteAddress(sites, own) : null;
  const [removing, setRemoving] = useState<Held | null>(null);
  const [takingOut, setTakingOut] = useState<Held | null>(null);
  const touched = view.sites ?? [];
  const previewable = mayPreview && hasPages(view.state) && published === null && rows.length > 0 && (touched.length === 0 || touched.some(hasPreview)) ? entriesWithPages(loaded.entries.filter((e) => !e.unreadable)) : null;

  // To the editor and back: the address keeps the entry, the view and the change, so the browser's Back returns here.
  const gone = hidden || row?.compared?.kind === "deleted";
  const edits = !published && offers.workIn;
  const editorSearch = published || view.state === "abandoned" ? {} : { changeset: id, ...(row?.held && openLocale(row.held) ? { locale: openLocale(row.held)! } : {}), ...(edits ? { mode: "edit" as const } : {}) };
  const toEditor = (to: EditorSearch) => {
    void (async () => {
      await navigate({ to: "/changesets/$id", params: { id }, search: { ...searchRef.current, entry: selected, ...(current ? { change: current } : {}) }, replace: true });
      await navigate({ to: "/entries/$id", params: { id: selected }, search: to });
    })();
  };
  const leaving = (to: EditorSearch) => (event: MouseEvent) => {
    if (event.metaKey || event.ctrlKey || event.shiftKey || event.altKey || event.button !== 0) return;
    event.preventDefault();
    toEditor(to);
  };
  const conflicts = (row?.held?.parts ?? []).filter((p) => p.conflicts.length > 0);
  const toConflict = conflicts[0] ? conflictSearch(id, conflicts[0]) : null;

  const builtIn = builtInLabel(t);
  const summaryLine = (r: ReviewRow) => {
    if (r.unreadable) return null;
    if (onlyChanged && r.diff !== null && r.diff.parts.length === 0) return null;
    const parts = r.diff ? r.diff.parts.map((p) => ({ locale: p.locale, changedFields: [...new Set(p.changes.map((c) => topField(c.path)))] })) : (r.held?.parts ?? null);
    return parts === null ? null : summaryOf({ type: r.type, parts }, model, builtIn, i18n);
  };
  const unread = hidden ? (
    <p className="review-note" data-testid="review-unreadable">
      {t("review.unreadable.text")}
    </p>
  ) : retry === null ? null : (
    <div className="review-unread" data-testid="review-unread">
      <p>{t("review.unread")}</p>
      <Button size="sm" onPress={retry} isDisabled={fetching}>
        {t("common.retry")}
      </Button>
    </div>
  );
  const entryChanges = (level: 3 | 4) =>
    unread ? (
      unread
    ) : diff ? (
      <EntryChanges entry={diff} changeset={id} model={model} titles={titles} currentChange={current} level={level} {...(marks ? { since: marks.keys } : {})} />
    ) : diffPending ? (
      <Loading label={t("review.entryLoading")} />
    ) : (
      <p className="muted">{t("review.noFieldChanges")}</p>
    );
  const noPage: ReactNode =
    pages.none === null || hidden ? null : pages.none.why === "noPreview" ? (
      <p className="review-no-page" data-testid="compare-no-preview">
        {t("compare.noPreviewOn.text", { site: siteLabelOf(sites, pages.none.site, i18n.lang), key: `Aronia:Sites:${pages.none.site}:PreviewUrl` })}
      </p>
    ) : view.state === "abandoned" ? null : (
      <p className="review-no-page" data-testid="changeset-no-preview">
        {anyPreview && mayPreview && touched.length > 0 && !touched.some(hasPreview)
          ? t("review.preview.unavailable", { sites: i18n.list(touched.map((site) => siteLabelOf(sites, site, i18n.lang))) })
          : t(!anyPreview ? "review.noPage.host" : !mayPreview ? "compare.noPreview.text" : "compare.noPage.text")}
      </p>
    );
  // Of the selected entry: what of it the last review hadn't, beyond what its changes say.
  const sinceOf = since !== null && row !== null ? (allRows.find((r) => r.id === row.id)?.diff ?? null) : null;
  const sinceNotes =
    since === null || hidden || sinceOf === null || !since.changed.has(sinceOf.entry)
      ? []
      : !sinceOf.since?.read
        ? [t("since.unread")]
        : [
            ...(onlyChanged ? [t("since.text")] : []),
            ...(sinceOf.since.around ? [t("since.around")] : []),
            ...(marks && marks.back.length > 0 ? [t("since.back", { fields: i18n.list(marks.back.map((f) => fieldNameOf(model, sinceOf.type, f, t))) })] : []),
          ];
  const onShow = (show: SinceShow) => {
    setAsked((n) => n + 1);
    replace({ ...searchRef.current, show });
  };
  // As it was when this person last decided. Without a tick, Approve names it too, apart from the others.
  const asRead = (r: ReviewRow) => since !== null && since.mine && !since.changed.has(r.id);
  const sinceNote = since === null ? null : <SinceNote since={since} onShow={onShow} />;
  const noteFirst = compact || (phone && !panelShows);
  const moved = pages.own?.previous ? { from: pages.own.previous, to: pages.own.after ?? pages.own.before ?? "/" } : null;
  const againNote = row?.compared?.changedAgain ? t("compare.note.againShort", { who: actorName(row.compared.changedAgain.by, i18n), when: i18n.dateTime(row.compared.changedAgain.at) }) : null;
  const progressWords = t(published ? "compare.looked.progress" : "compare.progress", { done, count: toTick });
  const whyNot = [
    ...(unreadable ? [t("review.waitsForReader")] : !mayApprove ? [t(offers.workIn ? "review.waitsForEditor.edit" : "review.waitsForEditor")] : []),
    ...(approvers !== null && !approvers.you ? [approversText(approvers, i18n)] : []),
  ];
  const why = [...(askedByReader ? [t("review.asksReader")] : []), ...(actions.why && view.state !== "open" && view.state !== "published" ? [t(actions.why)] : []), ...(view.state === "in_review" && !canApprove ? whyNot : [])];

  const stepsProps: ChangeStepsProps = { index: position, count: total, unknown: hidden, before, after, onMove: steps.move, hints };
  const display: DisplayMenuProps = {
    device,
    onDevice: (next) => replace({ ...searchRef.current, device: next }),
    outline: outlined,
    onOutline: setOutlined,
    together: single ? null : together,
    onTogether: setTogether,
    unsynced,
  };
  const onView = (next: CompareView) => replace({ ...searchRef.current, view: next });
  const openPanel = (words: ReactNode) => (
    <button type="button" className={compact ? "review-open" : "review-strip-open"} aria-label={t("review.openPanel", { progress: progressWords })} onClick={() => panel.show("today", REVIEW_TITLE_ID)} data-testid="review-open-panel">
      {words}
    </button>
  );

  return (
    <div className="review-stage" aria-busy={busy} data-view={shows ?? undefined} data-testid="compare">
      <BarSlot place="modes">
        {rows.length > 0 && !compact ? (
          <span className="review-bar" data-bar-row="">
            <ChangeSteps {...stepsProps} />
            {pages.none === null && shows !== null ? <ViewControl views={views} view={shows} onView={onView} /> : null}
            {showsPage ? <DisplayMenu {...display} /> : null}
          </span>
        ) : null}
      </BarSlot>
      {compact ? (
        <BarSlot place="state">
          {openPanel(
            <>
              <span>{progressWords}</span>
              <Icon name="chevronUp" />
            </>,
          )}
        </BarSlot>
      ) : null}
      <BarSlot place="action">
        <ReviewActions
          view={view}
          lead={lead}
          offers={offers}
          canApprove={canApprove}
          canReject={canReject}
          decision={decision}
          busy={busy}
          previewable={previewable}
          unticked={allRows.filter((r) => !ticked.has(r.id) && !asRead(r)).map((r) => r.name)}
          unchanged={since?.mine ? { kind: since.kind, names: allRows.filter((r) => !ticked.has(r.id) && asRead(r)).map((r) => r.name) } : null}
          dialog={dialog}
          onDialog={setDialog}
          removing={removing}
          onRemoving={setRemoving}
          takingOut={takingOut}
          onTakingOut={setTakingOut}
          onFix={() => panel.show("today", PROBLEMS_ID)}
          onEdit={edits && row !== null && !hidden ? () => toEditor(editorSearch) : null}
          narrow={phone || compact}
          pages={compact && showsPage ? [{ id: "display", label: t("compare.displayMenu"), icon: "phone", testId: "compare-display", items: () => <DisplayItems {...display} /> }] : []}
        />
      </BarSlot>
      <PanelSlot place="today">
        <ReviewPanel
          ref={panelRef}
          view={view}
          published={published}
          contentHash={loaded.contentHash}
          notes={why}
          progress={!published && !complete && loaded.consistent ? { loaded: loaded.entries.length, total: loaded.total } : null}
          problems={published || view.state === "abandoned" ? null : <ReviewProblems changeset={id} rows={rows} conflicts={view.conflicts} {...validation} />}
          history={loaded.review ? <ReviewHistory review={loaded.review} /> : null}
          count={toTick}
          empty={rows.length === 0}
          ticked={done}
          wording={wording}
          onNext={hidden ? null : onNext}
          onAdd={offers.addEntry && lead.main !== "addEntry" ? () => setDialog("addEntry") : null}
          showsWording={showsText ? null : showsWording}
          onShowWording={onShowWording}
          since={panelShows && !compact ? sinceNote : null}
          entries={
            <ReviewEntries since={since} rows={rows} selected={selected} onSelect={pick} ticked={ticked} wording={wording} onTick={tick} summary={summaryLine}>
              {wordingInPanel ? (
                <div className="review-wording" data-testid="review-wording">
                  {entryChanges(4)}
                </div>
              ) : unread ? (
                unread
              ) : diff ? (
                <ReviewChanges diff={diff} changes={changes} current={current} model={model} onGo={go} since={marks?.keys ?? null} />
              ) : diffPending ? (
                <p className="review-note">{t("review.entryLoading")}</p>
              ) : (
                <p className="review-note">{t("review.noFieldChanges")}</p>
              )}
              {sinceNotes.map((note) => (
                <p key={note} className="review-note" data-testid="since-entry-note">
                  {note}
                </p>
              ))}
              {againNote ? <p className="review-note">{againNote}</p> : null}
              {pagesOn ? <ReviewPages title={row?.name ?? ""} pages={pages.pages} withoutPage={pages.withoutPage} current={pages.chosen?.key ?? null} onPage={onPage} /> : null}
              <div className="review-entry-actions">
                {toConflict !== null ? (
                  <Link to="/entries/$id" params={{ id: selected }} search={toConflict} onClick={leaving(toConflict)} className="text-link review-conflict" data-testid="entry-conflict">
                    {t("csEntries.conflicts", { count: conflicts.reduce((n, p) => n + p.conflicts.length, 0) })}
                  </Link>
                ) : null}
                {gone ? null : (
                  <Link to="/entries/$id" params={{ id: selected }} search={editorSearch} onClick={leaving(editorSearch)} className="text-link" aria-label={t(edits ? "review.editNamed" : "review.openNamed", { title: row?.name ?? "" })} data-testid="review-edit">
                    {t(edits ? "review.edit" : "review.open")}
                  </Link>
                )}
                {offers.removeEntry && !hidden && row?.held ? (
                  <Button size="sm" variant="quiet" onPress={() => setRemoving(row.held)} aria-label={t("csEntries.removeNamed", { title: row.name })} data-testid="review-remove">
                    {t("csEntries.remove")}
                  </Button>
                ) : null}
                {offers.takeOut && !hidden && row?.held ? (
                  <Button size="sm" variant="quiet" onPress={() => setTakingOut(row.held)} aria-label={t("takeOut.actionNamed", { title: row.name })} data-testid="review-take-out">
                    {t("takeOut.action")}
                  </Button>
                ) : null}
              </div>
            </ReviewEntries>
          }
        />
      </PanelSlot>

      <header className={panelShows || compact ? "visually-hidden" : "review-strip"}>
        <h1>{title}</h1>
        {panelShows || compact
          ? null
          : openPanel(
              <>
                <Icon name="list" />
                {progressWords}
              </>,
            )}
      </header>
      <div className="review-notices">
        {/* First where the space is short: what the review leaves out is said before what was asked. */}
        {noteFirst ? sinceNote : null}
        {phone || compact ? (
          <ReviewMessage view={view}>
            {canReject && lead.main !== "reject" ? (
              <Button size="sm" icon="arrowLeft" onPress={() => { decision.reject.reset(); setDialog("reject"); }} isDisabled={busy} data-testid="review-send-back">
                {t("review.rejectToggle")}
              </Button>
            ) : null}
          </ReviewMessage>
        ) : null}
        {decision.done ? (
          <Notice tone="success" role="status" testId="compare-done">
            <p>{decision.done}</p>
            {seen !== null ? (
              <p>
                <a className="text-link" href={seen} target="_blank" rel="noreferrer" data-testid="review-on-site">
                  {t("site.see")}
                </a>
              </p>
            ) : null}
          </Notice>
        ) : null}
        {decision.problem ? <ProblemNotice problem={decision.problem} changeset={id} /> : null}
        {error ? <ProblemNotice error={error} /> : null}
        {decision.changedSince && actions.canApprove ? (
          <Notice tone="warning" role="alert" testId="changed-since" title={t("review.changedSince.title")}>
            <p>{t("review.changedSince.text")}</p>
            {decision.reviewedHash !== null ? <HashDetails hash={loaded.contentHash} opened={decision.reviewedHash} summary={t("review.changedSince.hashes")} testId="changed-since-hash" /> : null}
            <div className="buttons">
              <Button onPress={decision.confirmReviewed} isDisabled={!complete}>
                {t("review.changedSince.confirm")}
              </Button>
            </div>
          </Notice>
        ) : null}
        {noteFirst || (panelShows && !compact) ? null : sinceNote}
        {row?.compared ? <CompareNotes entry={row.compared} moved={moved} /> : null}
        {showsPage && row !== null && isNew && page?.key === "own" && page.entry === row.id && published === null ? (
          <p className="review-older" data-testid="compare-new-page">
            <Icon name="info" />
            {t("compare.newPage")}
          </p>
        ) : null}
        {showsPage && (older || unsynced) ? (
          <p className="review-older" role="status" data-testid={older ? "compare-older" : "compare-unsynced"}>
            <Icon name="info" />
            {t(older ? "compare.older" : "compare.unsynced")}
          </p>
        ) : null}
      </div>
      {rows.length === 0 ? (
        <div className="review-empty">
          <EmptyState icon="content" title={t(published ? "compare.published.listEmpty" : "csEntries.empty")}>
            {offers.addEntry ? <p>{t("csEntries.emptyText")}</p> : null}
          </EmptyState>
        </div>
      ) : (
        <div className="review-workspace" data-view={shows ?? undefined} data-loading={shows === null ? "true" : undefined}>
          {shows === null ? <Loading label={t("compare.pages.loading")} /> : null}
          {showsText && row !== null ? (
            <section className="review-text" ref={textRef} onScroll={steps.onDiffScroll} aria-labelledby="review-text-title" tabIndex={0} data-testid="compare-diff">
              <div className="review-text-body">
                <header className="review-text-head">
                  <h2 id="review-text-title">{row.name}</h2>
                  <span className="muted">{row.typeName}</span>
                </header>
                {noPage}
                {compact ? sinceNotes.map((note) => <p key={note} className="review-no-page">{note}</p>) : null}
                {entryChanges(3)}
              </div>
            </section>
          ) : null}
          {showsPage && page === null ? <Loading label={t("compare.pages.loading")} /> : null}
          {page !== null && mounted.current ? (
            <ReviewFrames
              id={id}
              page={page}
              versions={published !== null}
              labels={labels}
              placeholders={placeholders}
              channels={channels}
              single={single}
              side={side}
              onSide={compact ? null : setSide}
              behind={!showsPage}
              live={{ before: live("before"), after: live("after") }}
              device={device}
              outlines={outlines}
              reveal={{ before: revealOf("before"), after: revealOf("after") }}
              fallback={row?.id ?? null}
              hints={hints}
              onScroll={onScroll}
              onShowing={onShowing}
              onFocus={onFocus}
              onStatus={onStatus}
            />
          ) : null}
        </div>
      )}
      {compact && rows.length > 0 ? (
        <ReviewStrip
          steps={stepsProps}
          shows={
            pages.none !== null || shows === null
              ? null
              : {
                  side: {
                    shown: side,
                    labels,
                    onSide: (next) => {
                      setSide(next);
                      if (shows !== "page") onView("page");
                    },
                  },
                  view: shows,
                  views,
                  onView,
                }
          }
        />
      ) : null}
    </div>
  );
}
