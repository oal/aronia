// The compare route (M24-A2, docs/spec/13-admin.md#comparing-on-the-pages-m24): an open changeset's pages as they are
// published now (Before, a published-only token) and as they will be (After, the changeset's stack), side by side or one
// at a time (flip), scrolling together on the changed regions, which are outlined in both. The rail lists the changeset's
// entries with the reviewer's own Reviewed ticks and the selected entry's pages; the drawer shows its field changes; the
// bar decides (Approve…, Reject…). The address is its state (`search.ts`). The shell leaves it bare. A published changeset
// is compared in M24-B; until then this page says so. Holds no rule: the core decides every call.
import { useQueries, useQuery } from "@tanstack/react-query";
import { Link, useNavigate } from "@tanstack/react-router";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { mayRun, useAccess, useApp, useSessionInfo, useSite } from "../../app.js";
import { EmptyState, Notice, StateBadge, useKindLabel } from "../../components/ui.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { useReferenceTitles } from "../../components/useTitles.js";
import { useDocumentTitle, useI18n } from "../../i18n/i18n.js";
import { changeKey } from "../../model/diff.js";
import { readForm, typeLabel } from "../../model/form.js";
import { changesetTitle, reviewActions } from "../../model/review.js";
import { usesByEntry } from "../../model/uses.js";
import { useMediaQuery } from "../../editor/preview/layout.js";
import { entryPlaces } from "../../editor/preview/changesetPage.js";
import { PreviewChannel, previewOrigin, samePath, sitePath, type FocusRequest, type OutlineSet, type ScrollPosition } from "../../editor/preview/link.js";
import { EntryChanges, comparable } from "../ChangesetReview.js";
import { useChangesetDecision, useChangesetDiff, type EntryDiff } from "../changeset/decision.js";
import { CompareBar, ReviewBadges } from "./CompareBar.js";
import { CompareDrawer } from "./CompareDrawer.js";
import { CompareFrame, type FrameStatus, type RevealRequest } from "./CompareFrame.js";
import { ComparePicker, CompareRail, type RailEntry, type RailPage } from "./CompareRail.js";
import { CompareToolbar } from "./CompareToolbar.js";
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

/** The changed paths of an entry's parts (its outline's), each once. */
function changedPaths(entry: EntryDiff | undefined): string[] | undefined {
  if (!entry || entry.parts.length === 0) return undefined;
  const paths = new Set<string>();
  for (const part of entry.parts) for (const change of part.changes) paths.add(change.path);
  return paths.size > 0 ? [...paths] : undefined;
}

export function ComparePage({ id, search }: { id: string; search: CompareSearch }) {
  const { t } = useI18n();
  const { config } = useApp();
  const access = useAccess();
  const changeset = useChangesetQuery(id);
  const template = config.previewUrl;
  const origin = template ? previewOrigin(template) : null;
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
  if (!template || origin === null || (access.data !== undefined && !mayRun(access.data, "preview.createToken"))) return missing(t("compare.noPreview.title"), t("compare.noPreview.text"));
  if (changeset.isPending) return <Loading label={t("review.loading")} />;
  if (changeset.isError) {
    return (
      <main className="compare-missing" id="main">
        <h1 className="visually-hidden">{t("compare.short")}</h1>
        <ProblemNotice error={changeset.error} />
      </main>
    );
  }
  if (changeset.data.state === "published") return missing(t("compare.published.title"), t("compare.published.text"));
  if (!comparable(changeset.data.state)) return missing(t("compare.closed.title"), t("compare.closed.text"));
  if (changeset.data.entries.length === 0) return missing(t("compare.empty.title"), t("compare.empty.text"));
  return <Compare id={id} search={search} template={template} origin={origin} changeset={changeset.data} />;
}

function Compare({ id, search, template, origin, changeset }: { id: string; search: CompareSearch; template: string; origin: string; changeset: Changeset }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const access = useAccess();
  const kindLabel = useKindLabel();
  const { sites } = useSite();
  const navigate = useNavigate();
  const user = useSessionInfo()?.user.id ?? null;
  const before = useMemo(() => new PreviewChannel(origin), [origin]);
  const after = useMemo(() => new PreviewChannel(origin), [origin]);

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

  // The rail's entries, in the changeset's order, and the ticks kept for this person.
  const { ticks, set: setTick } = useReviewed(user, id);
  const entries = useMemo(
    (): RailEntry[] =>
      changeset.entries.map((entry: ChangesetEntry) => {
        const kinds = entry.changes.map((c) => changeKey(c.kind)).filter((k) => k !== null);
        const fields = [...new Set(entry.parts.flatMap((p) => p.changedFields))];
        const what = kinds.length > 0 ? kinds.map((k) => t(k)).join(", ") : fields.length > 0 ? t("compare.fields", { count: fields.length }) : t("compare.noFields");
        const down = takesDown(entry);
        return {
          id: entry.id,
          title: entry.title ?? t("entry.untitled"),
          meta: `${typeLabel(model, entry.type)} · ${what}`,
          badge: entry.created ? { tone: "success", label: t("review.newEntry") } : down ? { tone: "danger", label: t("compare.takenDown") } : null,
          fingerprint: entryFingerprint(entry),
        };
      }),
    [changeset.entries, model, t],
  );
  const reviewed = useMemo(() => new Set(entries.filter((e) => isReviewed(ticks, e.id, e.fingerprint)).map((e) => e.id)), [entries, ticks]);

  const selectedId = search.entry !== undefined && changeset.entries.some((e) => e.id === search.entry) ? search.entry : (changeset.entries[0]?.id ?? null);
  const selected = changeset.entries.find((e) => e.id === selectedId) ?? null;
  const selectedRail = entries.find((e) => e.id === selectedId) ?? null;
  const down = selected !== null && takesDown(selected);

  // The selected entry's own page, before and after, and the pages that use it one step out (in the changeset).
  const places = useQuery({
    queryKey: ["compare-places", id, selectedId, down],
    enabled: selectedId !== null,
    retry: false,
    queryFn: () => entryPlaces(api, id, selectedId!, null, down, selected?.created === true),
  });
  const placeLocale = places.data?.locale ?? null;
  const uses = useQuery({
    queryKey: ["compare-uses", id, selectedId],
    enabled: selectedId !== null,
    retry: false,
    queryFn: () => api.call("entries.whereUsed", { entry: selectedId!, changeset: id, limit: USES_LIMIT }),
  });
  const { railPages, withoutPage, own } = useMemo(() => {
    const out: (RailPage & { before: string | null; after: string | null; site: string | null; locale: string | null })[] = [];
    const ownPlace = places.data ?? null;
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
    return { railPages: places.isPending || uses.isPending ? null : out, withoutPage: [...all.keys()].filter((key) => !withPage.has(key) && key !== selectedId).length, own: ownPlace };
  }, [places.data, places.isPending, uses.data, uses.isPending, placeLocale, selectedId, t]);

  // The page both frames show: the address's, else the selected entry's first.
  const chosen = useMemo(() => {
    if (railPages === null) return null;
    if (search.path !== undefined) {
      const found = railPages.find((p) => (p.after !== null && samePath(p.after, search.path!)) || (p.before !== null && samePath(p.before, search.path!)));
      if (found) return found;
      // A page the person went to inside a frame: shown on both sides.
      return { key: `path:${search.path}`, label: search.path, via: null, before: search.path, after: search.path, site: search.site ?? own?.site ?? null, locale: search.locale ?? null };
    }
    return railPages[0] ?? null;
  }, [railPages, search.path, search.site, search.locale, own]);
  const site = chosen?.site ?? search.site ?? own?.site ?? sites[0]?.id ?? null;
  const locale = chosen?.locale ?? search.locale ?? placeLocale;
  const linkLocale = sites.find((s) => s.id === site)?.urlStrategy === "hostPerLocale" ? locale : null;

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
  const flip = narrow || flipChosen;
  const [side, setSide] = useState<CompareSide>("after");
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
      const now = from === "before" ? chosen?.before : chosen?.after;
      if (own || (now !== null && now !== undefined && samePath(now, path))) return;
      replace({ ...searchRef.current, path, ...(site ? { site } : {}) });
    },
    [chosen, replace, site],
  );
  const onFocus = useCallback(
    (focus: FocusRequest) => {
      // A region of another of the changeset's entries clicked in a frame selects it, on the same page.
      if (focus.entry === selectedId || !changeset.entries.some((e) => e.id === focus.entry)) return;
      replace({ ...searchRef.current, entry: focus.entry, path: searchRef.current.path ?? chosen?.after ?? chosen?.before ?? undefined });
    },
    [selectedId, changeset.entries, replace, chosen],
  );

  // Each side labels an entry with its own title: After with the changeset's, Before with the one it has outside the
  // changeset (read as the review page reads references; an entry the changeset creates isn't on Before, so isn't read).
  const outsideIds = useMemo(() => changeset.entries.filter((e) => !e.created).map((e) => e.id), [changeset.entries]);
  const outside = useQueries({
    queries: outsideIds.map((entry) => ({
      queryKey: ["entry", entry],
      queryFn: async () => {
        try {
          const read = await api.call("entries.get", { entry });
          return { title: read.sys.title, type: read.type };
        } catch {
          return null;
        }
      },
      staleTime: 60_000,
    })),
  });
  const beforeTitles = useMemo(() => new Map(outsideIds.map((entry, i) => [entry, outside[i]?.data?.title ?? null])), [outsideIds, outside]);

  // The outlines: every changed entry, the selected one's changed fields only, each labelled with its type and its title on that side.
  const outlines = useMemo((): { before: OutlineSet; after: OutlineSet } | null => {
    if (!outlined) return null;
    const after: Record<string, string> = {};
    const before: Record<string, string> = {};
    const list = changeset.entries.map((e) => {
      const type = typeLabel(model, e.type);
      after[e.id] = `${type}: ${e.title ?? t("entry.untitled")}`;
      const was = beforeTitles.get(e.id);
      before[e.id] = was ? `${type}: ${was}` : type;
      const paths = changedPaths(diffOf.get(e.id));
      return paths ? { entry: e.id, paths } : { entry: e.id };
    });
    return { before: { entries: list, style: "dashed", labels: before }, after: { entries: list, style: "solid", labels: after } };
  }, [outlined, changeset.entries, diffOf, t, model, beforeTitles]);

  const changedValues = useMemo(() => {
    const entry = selectedId === null ? undefined : diffOf.get(selectedId);
    return (entry?.parts ?? []).flatMap((part) => part.changes.flatMap((change) => [change.before, change.after]));
  }, [diffOf, selectedId]);
  const titles = useReferenceTitles(changedValues);

  const actions = reviewActions(changeset.state, changeset.review);
  const mayApprove = access.data === undefined || (access.data.approve && mayRun(access.data, "changesets.approve"));
  const busy = decision.approve.isPending || decision.reject.isPending || diffPages.isFetching || complete === undefined;
  const title = changesetTitle(changeset, i18n);
  const placeholderBefore = selected?.created && chosen?.key === "own" ? { title: t("compare.placeholder.newTitle"), text: t("compare.placeholder.newText") } : { title: t("compare.placeholder.none"), text: t("compare.placeholder.noneText") };
  const placeholderAfter = down && chosen?.key === "own" ? { title: t("compare.placeholder.downTitle"), text: t("compare.placeholder.downText") } : { title: t("compare.placeholder.none"), text: t("compare.placeholder.noneText") };
  const selectedDiff = selectedId === null ? undefined : diffOf.get(selectedId);

  let frames;
  if (site === null || (railPages !== null && chosen === null)) {
    frames = (
      <div className="compare-frames compare-frames-empty">
        <EmptyState icon="preview" title={t("compare.noPage.title")}>
          <p>{t("compare.noPage.text")}</p>
        </EmptyState>
      </div>
    );
  } else if (chosen === null) {
    frames = <Loading label={t("compare.pages.loading")} />;
  } else {
    const common = { template, site, changeset: id, linkLocale, device, fallback: selectedId, reveal, onScroll, onShowing, onFocus, onStatus };
    frames = (
      <div className="compare-frames" data-flip={flip ? "true" : undefined} data-device={device}>
        <CompareFrame {...common} side="before" channel={before} path={chosen.before} placeholder={placeholderBefore} hidden={flip && side !== "before"} outline={outlines?.before ?? null} />
        <CompareFrame {...common} side="after" channel={after} path={chosen.after} placeholder={placeholderAfter} hidden={flip && side !== "after"} outline={outlines?.after ?? null} />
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
        canApprove={actions.canApprove && mayApprove}
        canReject={actions.canReject && mayRun(access.data, "changesets.reject")}
        busy={busy}
      />
      {decision.done || decision.problem ? (
        <div className="compare-notices">
          {decision.done ? (
            <Notice tone="success" role="status" testId="compare-done">
              <p>{decision.done}</p>
            </Notice>
          ) : null}
          {decision.problem ? <ProblemNotice problem={decision.problem} /> : null}
        </div>
      ) : null}
      <div className="compare-body">
        {phone ? null : (
          <CompareRail
            entries={entries}
            selected={selectedId}
            onSelect={onSelect}
            reviewed={reviewed}
            onReviewed={(entry, value) => setTick(entry.id, entry.fingerprint, value)}
            pages={railPages}
            withoutPage={withoutPage}
            current={chosen?.key ?? null}
            onPage={onPage}
          />
        )}
        <section className="compare-main" aria-label={t("compare.pagesRegion")}>
          {phone ? <ComparePicker entries={entries} selected={selectedId} onSelect={onSelect} reviewed={reviewed} pages={railPages} current={chosen?.key ?? null} onPage={onPage} /> : null}
          <CompareToolbar
            flip={flip}
            canSideBySide={!narrow}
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
          />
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
              onReviewed={(value) => setTick(selectedRail.id, selectedRail.fingerprint, value)}
            >
              {selectedDiff ? (
                <EntryChanges entry={selectedDiff} changeset={id} model={model} titles={titles} heading={false} />
              ) : loaded === undefined ? (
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
