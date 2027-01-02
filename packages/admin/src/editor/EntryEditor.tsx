// The entry editor (docs/spec/13-admin.md#the-entry-editor): an entry in one locale and one layer (the shared draft, or a
// changeset's drafts with `?changeset=`, which follows the working-in switch), on the stage: its page, its write document
// or its form (EditorStage.tsx), with the drawer beside it (EditorDrawer.tsx) and its modes, its save state and its main
// action in the bar (EditorBar.tsx). The page reads the model and the entry; the editor holds the session (autosave as
// patches, leases, conflicts), decides what has the stage in each mode, and wires the page's regions, the problems and the
// links to fields. This page holds no rule.
import { keepPreviousData, useQuery, useQueryClient } from "@tanstack/react-query";
import { Link, useNavigate, useRouterState } from "@tanstack/react-router";
import { memo, useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, useSyncExternalStore } from "react";
import { createPortal, flushSync } from "react-dom";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { useApp, useAccess, useAdminClient, useAnyPreview, useHasPreview, useSessionInfo, useWorkingIn, useSite, usePreviewTemplate, mayRun, throughAgent, type ChangesetRecord } from "../app.js";
import { useCommenting } from "../comments/CommentsProvider.js";
import type { BarMenuItem, BarMenuPage } from "../components/BarMenu.js";
import { whenFocusIsLost } from "../components/focus.js";
import { BarSlot, useBreadcrumbs, useCompactBar, useOnStage } from "../components/frame.js";
import { Icon } from "../components/icons.js";
import { Loading, ProblemNotice } from "../components/Problem.js";
import { Button, Notice, SelectField } from "../components/ui.js";
import { useReadChangeset, useWorkingChangeset, useWorkingState } from "../components/WorkingIn.js";
import { EntryActionDialog, type EntryAction } from "../pages/content/EntryActions.js";
import { useHints } from "../live/LiveProvider.js";
import { touchesForm } from "../live/invalidate.js";
import { useLivePoll } from "../live/poll.js";
import { usePresence, usePresent, useReportPresence } from "../live/presence.js";
import { useDocumentTitle, useI18n } from "../i18n/i18n.js";
import { isObject, topField, type JsonObject } from "../model/diff.js";
import type { DrawerTab } from "../model/drawer.js";
import { builtInLabel } from "../components/fieldLabels.js";
import { fieldLabel, fieldShown, readForm, typeLabel, type FormModel, type TypeDef } from "../model/form.js";
import { EMPTY_OTHER_VALUES, hasMatchedList, missingLocalesOf } from "../model/matched.js";
import { describeProblem, errorText, releaseLeaseOnExit, type PreviewPlace } from "../api.js";
import { getAt, isWithin, pathOf, same } from "../model/patch.js";
import { titleOf } from "../model/title.js";
import { hasRichText, placeToWrite } from "../model/writing.js";
import { useEntryCheck, type FoundProblem } from "./check.js";
import type { CameFrom } from "../model/keptText.js";
import { readAgain, useCarryOn } from "./carryOn.js";
import { TakeBackDialog, type TakingBack } from "./TakeBackDialog.js";
import { CheckpointDialog } from "./CheckpointDialog.js";
import { FileStageContext, FormContext, OpenFieldSurfaceContext, type ChangedFields, type TranslationView } from "./context.js";
import { useCaretWish, writeAt } from "./caret.js";
import { takeCreated } from "./created.js";
import { decisionsOf } from "./decisions.js";
import { DiscardDialog } from "./Discard.js";
import { EntryActions, Holders, SaveIndicator, type MainAction } from "./EditorBar.js";
import { DRAWER_TABS, DrawerHead } from "./EditorDrawer.js";
import { FormNotices, OtherEntryNote, StripNotices } from "./EditorNotices.js";
import { AddressNeeds } from "./preview/AddressNeeds.js";
import { EditHere, writable } from "./preview/EditHere.js";
import { NoEntryHere } from "./preview/NoEntryHere.js";
import { EditorTip, useEditorTip, useSavedAndPaused, useStageCovered } from "./EditorTip.js";
import { EditorLayout, useEditorFrame, type PaneSpec, type StageView } from "./EditorStage.js";
import { EntryPanel } from "./EntryPanel.js";
import { useLeaveCheck } from "./leave.js";
import { FormSections } from "./Form.js";
import { HistoryPanel } from "./History.js";
import { EarlierVersion } from "./versions/EarlierVersion.js";
import { useEarlier } from "./versions/useEarlier.js";
import { useFormHold } from "./claims.js";
import { holderName, othersLeases } from "./lease.js";
import { fieldPathAt, LeaseNotice, useLastWords } from "./TakenOver.js";
import { AddLocaleDialog, LocaleItems, LocaleSwitcher, useLocaleStatuses, useSiteLocales } from "./locales.js";
import type { CaretPlace } from "./caretPlace.js";
import { REVEAL_EVENT } from "./lists.js";
import { announceLanguagesChanged, onLanguagesChanged } from "./matchedChanges.js";
import { previewOrigin, type EditOffer, type FocusRequest, type RegionUpdate } from "./preview/link.js";
import { ADDRESS_WAIT_MS, usePageEdits, useSettledAddress } from "./preview/pageEdits.js";
import { tabIds, type TabItem } from "./preview/layout.js";
import { opensInWriteMode } from "../model/writeMode.js";
import { WriteDocument } from "./write/WriteDocument.js";
import { usePreviewPages } from "./preview/PreviewPane.js";
import { PublishedValues } from "./onSite.js";
import { ViewItems } from "./preview/ViewMenu.js";
import { ProblemsPanel } from "./ProblemsPanel.js";
import { ToolsInField } from "./richtext/toolsSlot.js";
import { revealPath } from "./reveal.js";
import { entryInPath, type EditorMode, type EditorSearch } from "./search.js";
import { FormSaving } from "./saving.js";
import { EditorSession, REFRESH_MS, type Entry, type EditorTarget, type PlacedProblem } from "./session.js";
import { fieldWords, placeField } from "./surface/fieldPlace.js";
import { FieldSurface, useFieldDrawer, type OpenField, type SurfaceControl } from "./surface/FieldSurface.js";
import { useSecondPress } from "./surface/secondPress.js";
import { UnfinishedContext, useUnfinishedIn } from "./unfinished.js";
import { sessionOptions, useFormValue } from "./useFormValue.js";
import { EntryStatisticsPanel } from "../pages/statistics/PagePanel.js";
import { ApprovalNote, ApprovalSays, SENT_WORDS, SentNotes, useApproval, useSentWork } from "./WaitingForApproval.js";
import { WhereUsedPanel } from "./WhereUsed.js";
import { VisibilityPanel } from "./VisibilityPanel.js";
import { UpdateScheduledDialog } from "./UpdateScheduled.js";
import { EndTimeDialog, type EndAsk } from "./endTime/EndTimeDialog.js";
import type { EndScope } from "./endTime/EndTimeFields.js";
import { allEndFailures, allEndTimes, EndFailedNotes } from "./endTime/EndTimes.js";
import { PublishEntryDialog, publishActionFor, publishesDirectly, type Released } from "./PublishEntry.js";
import { useReleasedToast } from "./publish/released.js";
import { useMatchedRemovalUndo } from "./matchedUndo.js";
import { refreshAfterChange } from "../components/refresh.js";
import { Toast } from "../components/Toast.js";
import { mayDuplicate, rightsFor, writes } from "../model/rights.js";
import { RequestReviewDialog } from "../pages/changeset/ChangesetActions.js";
import { isTransient, neverPublished, noEntry, whereIs, type Layer } from "../model/onlyIn.js";
import { changesEntry, changesetTitle, sameId, takesEntry } from "../model/review.js";
import { FINISHED_STATES } from "../model/workingIn.js";
import { siteAddress } from "../model/site.js";
import { PublishChangesetDialog } from "../pages/changeset/PublishChangeset.js";
import { dropRecent, rememberRecent } from "../model/recent.js";
import { useAssistantLink, useAssistantPage } from "../assistant/AssistantProvider.js";
import type { PointedSession } from "../assistant/pointing.js";

/**
 * Whether the router is still on this entry's page. While it is on its way to another page, whose script loads first
 * (lazyPage.ts), the editor stays drawn: it must not then take the address back to an entry.
 */
function useOnEntryPage(id: string): boolean {
  return useRouterState({ select: (s) => sameId(entryInPath(s.location.pathname), id) });
}

/** The page: reads the model and the entry, then opens the form for its locale and layer. */
export function EntryEditorPage({ id, search }: { id: string; search: EditorSearch }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const queries = useQueryClient();
  const navigate = useNavigate();
  const working = useWorkingIn();
  const onEntryPage = useOnEntryPage(id);
  const leaving = !onEntryPage;
  const schema = useQuery({ queryKey: ["schema"], queryFn: () => api.call("schema.get"), staleTime: 5 * 60_000 });
  const model = useMemo(() => readForm(schema.data?.manifest, i18n.lang), [schema.data, i18n.lang]);
  const changeset = search.changeset ?? null;
  // Made just now: it opens in Edit, whichever page made it.
  useLayoutEffect(() => {
    if (takeCreated(id)) void navigate({ to: "/entries/$id", params: { id }, search: { ...search, mode: "edit" }, replace: true });
  }, [id, search, navigate]);
  // Another mode is a step of its own in the browser's history: Back goes to the mode before.
  const setMode = useCallback(
    (mode: EditorMode) => void navigate({ to: "/entries/$id", params: { id }, search: { ...(search.locale ? { locale: search.locale } : {}), ...(changeset ? { changeset } : {}), mode } }),
    [navigate, id, search.locale, changeset],
  );
  /** The entry and changeset whose form is open, or was found to be right there. */
  const admitted = useRef<string | null>(null);
  // The open form went on in another layer (its changeset closed, or the entry moved): the same form, while the address follows it there.
  const [carried, setCarried] = useState<{ id: string; locale: string | null; from: Layer; to: Layer; key: string; generation: number; now: Entry } | null>(null);
  // The address and the working-in switch agree: opening an entry while the tab works in a changeset opens it there; a
  // link into a changeset (a review's) makes the tab work in it; switching in the header moves the form.
  const seen = useRef<{ url: string | null; working: string | null } | null>(null);
  const openId = useRef<string | null>(null);
  useEffect(() => {
    // The page is being left: what this editor would do then is not wanted.
    if (leaving) return;
    const before = seen.current;
    seen.current = { url: changeset, working: working.changeset };
    // (A form that went on in another layer by itself stays as it is, in its mode.)
    const go = (to: string | null, kept: { field?: string | undefined; mode?: EditorMode | undefined } = carried !== null ? { mode: search.mode } : {}) =>
      void navigate({ to: "/entries/$id", params: { id }, search: { ...(search.locale ? { locale: search.locale } : {}), ...(to ? { changeset: to } : {}), ...(kept.mode ? { mode: kept.mode } : {}), ...(kept.field ? { field: kept.field } : {}) }, replace: true });
    // The address leading: the open form already let it go (navigating asks it first), so the tab follows unasked. The
    // switch leading: it asked the open form before it switched (`useWorkingIn().guard`), so the form follows.
    if (before === null) {
      if (changeset !== null && changeset !== working.changeset) working.follow(changeset);
      else if (changeset === null && working.changeset !== null) go(working.changeset, search);
    } else if (before.working !== working.changeset && working.changeset !== changeset) {
      // Not let in: the entry opens in the shared draft as it was asked for.
      const opening = changeset !== null && admitted.current !== `${id}|${changeset}`;
      // The person chose the changeset with this page open.
      const choice = working.chosen.current;
      if (choice !== null && choice.changeset === working.changeset && choice.entry === null) choice.entry = openId.current;
      go(working.changeset, opening ? search : undefined);
    }
    else if (before.url !== changeset && changeset !== working.changeset) working.follow(changeset);
  }, [changeset, working, navigate, id, search.locale, search.field, search.mode, carried, leaving]);
  // A changeset the tab came to without choosing it here (restored, or this address) is read before the form opens in
  // it: a finished one sends the tab back to the shared draft (`useWorkingIn().checking`).
  const settled = changeset === working.changeset && !working.checking;
  const entry = useQuery({
    queryKey: ["editor", id, search.locale ?? null, changeset],
    queryFn: () => api.call("entries.get", { entry: id, locale: search.locale ?? null, changeset }),
    enabled: settled,
    staleTime: Number.POSITIVE_INFINITY,
    refetchOnWindowFocus: false,
    gcTime: 0,
  });
  useLayoutEffect(() => {
    if (entry.data) openId.current = entry.data.id;
  }, [entry.data]);
  // An entry opened in a changeset that was sent, and that isn't in it, opens in the shared draft instead: typing never adds
  // to what an editor was asked about. What was read before is read again before the tab leaves for it. Where the changeset
  // can't be read, nothing opens in it. (An answer from before that lets it in is checked again before the first write.)
  const { data: sent, isError: unread, refetch: readSent } = useWorkingChangeset();
  const readChangeset = useReadChangeset();
  const { stepOut, chosen } = working;
  const userId = useSessionInfo()?.user.id ?? null;
  const access = useAccess();
  const openedId = settled ? (entry.data?.id ?? null) : null;
  const layerKey = `${id}|${changeset}`;
  // A never published entry opens in the layer that has it, never as the empty stand-in another one answers with.
  const missing = entry.isError && noEntry(entry.error);
  const maybeElsewhere = settled && (entry.data !== undefined ? neverPublished(entry.data) : missing);
  const where = useQuery({
    queryKey: ["editor-where", id, search.locale ?? null, changeset, entry.dataUpdatedAt, entry.errorUpdatedAt],
    queryFn: async (): Promise<{ at: Layer; title: string | null; open: boolean }> => {
      const read = entry.data ?? null;
      const at = await whereIs(api, { entry: read?.id ?? id, locale: read?.locale ?? search.locale ?? null, changeset }, read);
      if (at === changeset || at === null) return { at, title: null, open: read !== null };
      try {
        const now = await readChangeset(at);
        return { at, title: changesetTitle(now, i18n), open: !FINISHED_STATES.includes(now.state) && (read !== null || changesEntry(now, id)) };
      } catch (error) {
        if (isTransient(error)) throw error;
        return { at, title: null, open: false };
      }
    },
    enabled: maybeElsewhere,
    staleTime: Number.POSITIVE_INFINITY,
    gcTime: 0,
    retry: false,
    refetchInterval: (query) => (query.state.status === "error" ? REFRESH_MS / 6 : false),
  });
  const found = maybeElsewhere ? where.data : undefined;
  const elsewhere = found?.open === true && found.at !== changeset ? found : null;
  const isHere = !maybeElsewhere || (found?.open === true && found.at === changeset);
  const belongs = isHere && (changeset === null || admitted.current === layerKey || (sent !== undefined && openedId !== null && takesEntry(sent, openedId, chosen.current)));
  /** What the form says as it opens, where the entry brought the tab to another layer than the one it was in. */
  const arrival = useRef<{ id: string; at: Layer; from: CameFrom } | null>(null);
  useEffect(() => {
    if (elsewhere === null || leaving) return;
    dropRecent(userId, openedId ?? id, changeset);
    if (changeset !== null) arrival.current = { id, at: elsewhere.at, from: { id: elsewhere.at ?? "", title: elsewhere.title, by: elsewhere.at === null ? "onlyShared" : "only" } };
    const { changeset: _, ...rest } = search;
    const to = elsewhere.at === null ? rest : { ...rest, changeset: elsewhere.at };
    void navigate({ to: "/entries/$id", params: { id }, search: to, replace: true });
  }, [elsewhere, leaving]);
  const [, setRead] = useState(0);
  useEffect(() => {
    if (openedId === null || changeset === null || !isHere) return;
    if (belongs) {
      admitted.current = layerKey;
      return;
    }
    if (sent === undefined) return;
    let live = true;
    void readChangeset(changeset).then(
      (now) => {
        if (!live) return;
        if (takesEntry(now, openedId, chosen.current)) {
          admitted.current = layerKey;
          setRead((n) => n + 1);
        } else stepOut(now);
      },
      // Sent when it was read last.
      () => (live ? stepOut(sent) : undefined),
    );
    return () => {
      live = false;
    };
  }, [readChangeset, openedId, changeset, isHere, belongs, layerKey, sent === undefined, stepOut, chosen]);
  const [generation, setGeneration] = useState(0);
  // After a discard: the draft as it is now, in a new form (what the old one held is gone with the draft).
  const reload = useCallback(async () => {
    try {
      await api.call("entries.get", { entry: id, locale: search.locale ?? null, changeset });
    } catch {
      // The variant went with its draft: open the entry in the language it has.
      void navigate({ to: "/entries/$id", params: { id }, search: changeset ? { changeset } : {}, replace: true });
      return;
    }
    await queries.invalidateQueries({ queryKey: ["editor", id] });
    setGeneration((g) => g + 1);
  }, [api, queries, navigate, id, search.locale, changeset]);
  // After the publish dialog: an entry that waits for approval stays open where its edits are, in its changeset, and what goes
  // live later leaves the person in the shared draft. A line over the bar says what waits for approval, and a toast the rest.
  const toast = useReleasedToast();
  const { close: closeToast } = toast;
  useEffect(closeToast, [id, closeToast]);
  // While the form goes from one draft to the next it takes no text: the old one's would go to a draft that is gone. Which
  // form that is stays known, since more may be read before the next one is drawn.
  const [handed, setHanded] = useState<{ form: string | null; busy: boolean }>({ form: null, busy: false });
  const here = useRef<string | null>(null);
  useEffect(() => {
    here.current = id;
    return () => {
      here.current = null;
    };
  }, [id]);
  const onReleased = useLatest(async (released: Released, pictures: boolean) => {
    if (released.kind !== "asked") toast.say(released);
    const own = released.entries.includes(entry.data?.id ?? id);
    if (!own && !pictures) return void (await sayAsked(released));
    setHanded({ form: last.current?.key ?? null, busy: true });
    try {
      // What the form's pictures were read as before: their edits are elsewhere now.
      queries.removeQueries({ queryKey: ["asset-file"] });
      // Where only a picture described here went, the entry's own draft is where it was.
      await (own ? handOver(released) : reload());
      // Its own page says so itself.
      if (!own) await sayAsked(released);
    } finally {
      setHanded((h) => ({ ...h, busy: false }));
    }
  });
  const handOver = async (released: Released) => {
    if (released.kind === "published") await reload();
    else if (released.kind === "scheduled") {
      // It takes no more edits, so what is typed next goes to the shared draft. One that was never on the site has nothing left
      // there to go on from: its changeset shows it.
      const locale = search.locale ?? null;
      const now = await readAgain(() => api.call("entries.get", { entry: id, locale, changeset: null }), () => here.current === id);
      if (here.current !== id) return;
      if (now?.sys.publishedAt) {
        queries.setQueryData(["editor", id, locale, null], now);
        setGeneration((g) => g + 1);
      } else await navigate({ to: "/changesets/$id", params: { id: released.changeset.id }, search: {} });
    } else {
      // Where its edits are now. Sent for approval, there is nothing more to do but look at it; else the person goes on as they were.
      const asked = released.kind === "asked";
      const mode = asked ? ("browse" as const) : search.mode;
      // One that was never on the site is only there now.
      if (entry.data && neverPublished(entry.data)) dropRecent(userId, entry.data.id, changeset);
      await navigate({ to: "/entries/$id", params: { id }, search: { ...(search.locale ? { locale: search.locale } : {}), changeset: released.changeset.id, ...(mode ? { mode } : {}) }, replace: asked });
    }
  };
  /** The line that says what waits for approval, wherever the person is by now. */
  const sayAsked = async (released: Released) => {
    if (released.kind !== "asked") return;
    try {
      if (!stepOut(await readChangeset(released.changeset.id))) toast.say(released);
    } catch {
      toast.say(released);
    }
  };
  // Taking an entry back from a request. The dialog is this page's, not the form's: it stays while the entry goes to another
  // draft, and says what is left when a later step fails.
  const [takingBack, setTakingBack] = useState<TakingBack | null>(null);
  const onTakeBack = useLatest((asked: TakingBack) => setTakingBack(asked));
  useEffect(() => setTakingBack(null), [id]);
  // The entry is out: the person goes on in the shared draft, which has the edits again.
  const onOut = async (from: string) => {
    setHanded({ form: last.current?.key ?? null, busy: true });
    try {
      queries.removeQueries({ queryKey: ["asset-file"] });
      dropRecent(userId, openedId ?? id, from);
      if (here.current === id) await navigate({ to: "/entries/$id", params: { id }, search: { ...(search.locale ? { locale: search.locale } : {}), mode: "edit" }, replace: true });
      await refreshAfterChange(queries, from);
    } finally {
      setHanded((h) => ({ ...h, busy: false }));
    }
  };
  const { goShared, follow } = working;
  const onCarried = useLatest((now: Entry, to: Layer) => {
    const locale = search.locale ?? null;
    if (last.current === null || changeset === to) return;
    queries.setQueryData(["editor", id, locale, to], now);
    setCarried({ id, locale, from: changeset, to, key: last.current.key, generation, now });
    if (to === null) goShared();
    else follow(to);
  });
  const { sites } = useSite();
  const onChangesetPublished = useLatest((result: AuthoringResult<"changesets.publish">) => {
    // The tab went back to the shared draft before this, which may still be on its way: the form shown last says which.
    const shown = entry.data ?? last.current?.initial;
    const own = result.entries.find((e) => e.entry === shown?.id);
    const at = own?.routes ?? [];
    const route = at.find((r) => r.locale === shown?.locale) ?? at[0];
    toast.say({ kind: "published", entries: result.entries.map((e) => e.entry), live: result.entries.length, pages: result.entries.every((e) => e.routes.length > 0), page: route ? siteAddress(sites, route) : null });
  });
  useDocumentTitle((isHere ? entry.data?.sys.title : null) ?? (entry.isPending ? null : t("editor.title")));
  // The palette's Recent group: the entries this person opened last in this browser, each in its layer.
  const opened = belongs ? entry.data : undefined;
  useEffect(() => {
    if (opened) rememberRecent(userId, { id: opened.id, title: opened.sys.title, type: opened.type, locale: search.locale ?? null, changeset });
  }, [opened, search.locale, changeset, userId]);
  // The form last opened: kept on screen (its frame and preview with it) while the next entry is read.
  const last = useRef<ShownEntry | null>(null);
  const goesOn =
    carried !== null &&
    carried.id === id &&
    carried.locale === (search.locale ?? null) &&
    carried.generation === generation &&
    carried.key === last.current?.key &&
    (changeset === carried.to || (working.changeset === carried.to && changeset === carried.from));
  const loaded = goesOn || (settled && belongs && !schema.isPending && !entry.isPending && !entry.isFetching);
  // No form is open that could read the entry again: the page does, once something happened to it.
  const nothingOpen = settled && !goesOn && !entry.isFetching && (entry.isError || found?.open === false);
  useHints(
    (hint) => hint.kind === "change" && (sameId(hint.entry, id) || (hint.entry === null && changeset !== null && sameId(hint.changeset, changeset))),
    () => {
      if (nothingOpen) void entry.refetch();
    },
  );
  if (schema.isError) return <ProblemNotice error={schema.error} />;
  if (settled && !goesOn && found !== undefined && !found.open) {
    return (
      <div className="page-stack" data-testid="entry-unavailable">
        <Notice tone="warning" role="alert" title={t("editor.unavailable.title")}>
          <p>{t("editor.unavailable.text")}</p>
        </Notice>
        <p>
          <Link to="/">{t("notFound.home")}</Link>
        </p>
      </div>
    );
  }
  if (entry.isError && !missing && !goesOn) {
    return (
      <div className="page-stack">
        <ProblemNotice error={entry.error} />
        <p>
          <Link to="/">{t("notFound.home")}</Link>
        </p>
      </div>
    );
  }
  const unreadable = settled && !goesOn && !belongs && (isHere ? changeset !== null && unread && sent === undefined : maybeElsewhere && where.isError);
  if (unreadable) {
    return (
      <div className="page-stack" data-testid="layer-unread">
        <Notice tone="warning" role="alert" title={t(!isHere ? "editor.unread.title" : "editor.unread.changeset")}>
          <p>{t("editor.unread.text")}</p>
        </Notice>
        <div className="buttons">
          <Button variant="primary" onPress={() => void (!isHere ? where.refetch() : readSent())}>
            {t("common.retry")}
          </Button>
        </div>
      </div>
    );
  }
  let shown = last.current;
  const read = goesOn ? carried.now : entry.data;
  if (loaded && read) {
    const type = model.types.get(read.type);
    if (!type) return <ProblemNotice error={new Error(t("editor.unknownType", { type: read.type }))} />;
    const locale = type.localized ? (read.locale ?? search.locale ?? null) : null;
    const target: EditorTarget = { entry: read.id, locale, changeset: goesOn ? carried.to : changeset };
    shown = { key: goesOn ? carried.key : `${target.entry}|${locale ?? ""}|${changeset ?? ""}|${generation}`, initial: read, type, target, focusField: search.field ?? null, locale: search.locale ?? null };
    last.current = shown;
  }
  if (shown === null) return <Loading label={t("common.loading")} />;
  return (
    <>
      <EditorLayout pending={!loaded || handed.busy} editorKey={shown.key} onMode={setMode}>
        <EditorForEntry key={shown.key} initial={shown.initial} type={shown.type} model={model} target={shown.target} focusField={shown.focusField} asked={search.mode ?? null} openedIn={shown.locale} handing={handed.form === shown.key && (handed.busy || !loaded)} leavingPage={leaving} onReload={reload} onReleased={onReleased} onTakeBack={onTakeBack} onChangesetPublished={onChangesetPublished} onCarried={onCarried} arrival={arrival} />
      </EditorLayout>
      {takingBack !== null ? (
        <TakeBackDialog
          key={`${takingBack.changeset}|${takingBack.entry}`}
          {...takingBack}
          model={model}
          onOut={async () => {
            takingBack.handOver();
            await onOut(takingBack.changeset);
          }}
          onClose={(says) => {
            setTakingBack(null);
            if (says !== null) toast.tell(says);
          }}
        />
      ) : null}
      <Toast message={toast.message} onClose={toast.close} />
    </>
  );
}

/** The entry the editor shows (the last one read, while the next is). */
interface ShownEntry {
  key: string;
  initial: Entry;
  type: TypeDef;
  target: EditorTarget;
  focusField: string | null;
  /** The locale the address names: for an entry without locales, the one it was opened from (a page in the preview). */
  locale: string | null;
}

/** The path of the entry's field an element is in: not one of a form made in the picker, which is over it. */
const fieldOfForm = (at: Element) => (at.closest(".create-form") === null ? fieldPathAt(at) : null);

const NO_FIELDS: readonly string[] = [];
const EMPTY_MISSING_LOCALES: ReadonlyMap<string, number> = new Map();

/** How long a field to decide waits for the page to say whether it can show it. */
const DECIDE_WAIT_MS = 4000;

/** The language Translate last showed beside the form, for this tab. */
const TRANSLATION_KEY = "aronia:translation";

function readStored(key: string): string | null {
  try {
    return sessionStorage.getItem(key);
  } catch {
    return null;
  }
}

function writeStored(key: string, value: string | null): void {
  try {
    if (value === null) sessionStorage.removeItem(key);
    else sessionStorage.setItem(key, value);
  } catch {
    // Without storage, the choice lasts as long as the form.
  }
}

/**
 * Translation mode's other locale by default: the site's default locale when it isn't this one, else the one the
 * person came from, else the first other variant.
 */
function defaultCompare(current: string | null, existing: readonly string[], defaultLocale: string | null, previous: string | null): string | null {
  const others = existing.filter((l) => l !== current);
  if (defaultLocale && others.includes(defaultLocale)) return defaultLocale;
  if (previous && others.includes(previous)) return previous;
  return others[0] ?? null;
}

function Editor({
  initial,
  type,
  model,
  target,
  focusField,
  asked,
  openedIn,
  handing,
  leavingPage,
  onReload,
  onReleased,
  onTakeBack,
  onChangesetPublished,
  onCarried,
  arrival,
}: {
  initial: Entry;
  type: TypeDef;
  model: FormModel;
  target: EditorTarget;
  focusField: string | null;
  /** The mode the address names, or null for the one the entry opens in. */
  asked: EditorMode | null;
  /** The locale the address names, which an entry without locales keeps only for the pages it is shown on. */
  openedIn: string | null;
  /** Another form of this entry is on its way: this one takes no more text. */
  handing: boolean;
  /** The router is on its way to another page, whose script loads: this form must not carry itself anywhere. */
  leavingPage: boolean;
  onReload: () => Promise<void>;
  /** Told what the publish dialog did. */
  onReleased: (released: Released, pictures: boolean) => Promise<void>;
  /** Asks what to take back from the request the entry is in. */
  onTakeBack: (asked: TakingBack) => void;
  onChangesetPublished: (result: AuthoringResult<"changesets.publish">) => void;
  /** This form went on in another layer (as read then): its changeset closed with something unsaved here, or the entry moved. */
  onCarried: (now: Entry, to: Layer) => void;
  /** What brought the tab to this layer, told once by the form that opens. */
  arrival: { current: { id: string; at: Layer; from: CameFrom } | null };
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api, session: auth } = useApp();
  const queries = useQueryClient();
  const access = useAccess();
  const me = useSessionInfo();
  const adminClient = useAdminClient();
  const navigate = useNavigate();
  const working = useWorkingIn();
  const readChangeset = useReadChangeset();
  const frame = useEditorFrame();
  const { channel, announce, setChrome, drawer, away } = frame;
  const sessionRef = useRef<EditorSession | null>(null);
  const [session] = useState(
    () =>
      new EditorSession(api, target, initial, {
        ...sessionOptions(model, type),
        opened: true,
        takes: async (changeset, id) => takesEntry(await readChangeset(changeset), id, id === target.entry ? working.chosen.current : null),
        me: auth.info?.user.id ?? null,
        lostNote: t("conflict.lostNote"),
        takenNote: t("lease.words.note"),
        onWritten: (locales) => {
          const at = sessionRef.current?.target ?? target;
          void queries.invalidateQueries({ queryKey: ["editor-locale", at.entry] });
          if (locales.length > 0) announceLanguagesChanged({ entry: at.entry, changeset: at.changeset, locales });
        },
      }),
  );
  sessionRef.current = session;
  const [saving] = useState(() => new FormSaving(api, { session, model, type }));
  useSyncExternalStore(saving.subscribe, saving.getVersion, saving.getVersion);
  const release = useCallback((tgt: EditorTarget) => releaseLeaseOnExit(auth, tgt), [auth]);
  // What the actor may do with this entry where the layer has it: the core's answer under grant limits, else access.mine's.
  const rights = rightsFor(access.data, session.sys.site, type.key, session.sys.rights);
  const mayUpdate = mayRun(access.data, "entries.update");
  // Outside the actor's grant limits (a subtree, types, locales, own entries): read-only, saying why.
  const outsideLimits = mayUpdate && !writes(rights);
  const canWrite = mayUpdate && !outsideLimits;
  const { mode, modes, modeFor, stage: ownStage, pages, usesLocale, noPreviewOn } = useStage({ asked, target, type, sys: session.sys, openedIn, canWrite: canWrite || access.isPending });
  // The field open over the page on the stage (M23), in Edit: its rows write to this session, as the form's do.
  const [openField, setOpenField] = useState<OpenField | null>(null);
  const overPage = mode === "edit" && ownStage === "page";
  const field = overPage && !frame.pending ? openField : null;
  // A lease only while the person edits: one held by a reader, or by someone looking around the site with the drawer open,
  // would hold back those who write. In Browse that is from the first field they go into or change in the drawer until the
  // fields are put away, or from taking over.
  const [inFields, setInFields] = useState(false);
  const [tookOver, setTookOver] = useState(false);
  // In the fields its address needs, drawn where the page would show: a field, or a button beside one.
  const [atNeed, setAtNeed] = useState<"field" | "button" | null>(null);
  const editing = canWrite && (field !== null || atNeed !== null || (away === null && (mode !== "browse" || ownStage === "form" || ownStage === "document" || tookOver || (inFields && drawer.open && frame.tab === "fields"))));
  // Its fields are claimed one by one as they are changed. (A form made in the picker is over this one, with a hold of its own.)
  const hold = useFormHold({ api, session, editing, may: canWrite, otherwise: !canWrite || handing, release, fieldAt: fieldOfForm });
  const { readOnly, lease, takeOverAll: take, forget } = hold;
  // What was typed is written as the person stops editing, and who edits now is read.
  const edited = useRef(false);
  useEffect(() => {
    if (editing) {
      edited.current = true;
      return;
    }
    setInFields(false);
    setTookOver(false);
    if (!edited.current) return;
    edited.current = false;
    let still = true;
    void session
      .flush()
      .then(() => session.reread())
      .finally(() => {
        if (still) forget();
      });
    return () => {
      still = false;
    };
  }, [editing, session, forget]);
  const present = usePresence(target.entry);
  // Who else is here: whoever has it open, and whoever holds something in it (an API client has no form to say so).
  useReportPresence(target, editing);
  const others = usePresent(useMemo(() => {
    const leases = othersLeases(session.sys.leases, target, me?.user.id ?? null, adminClient).map((l) => ({ actor: l.actor, name: l.name ?? null, changeset: l.layer ?? null }));
    return [...present, ...leases];
  }, [present, session.sys.leases, target, me, adminClient]));
  const [checkpointOpen, setCheckpointOpen] = useState(false);
  const [discardOpen, setDiscardOpen] = useState(false);
  const [adding, setAdding] = useState<string | null>(null);
  const [publishing, setPublishing] = useState(false);
  const { site: chosenSite, scope, sites } = useSite();

  useEffect(() => () => saving.close(), [saving]);

  useLastWords(saving);

  // Read again as the stream says that something was written here, and now and then without it: another editor's saved changes
  // show (an answer older than what the form has is ignored).
  const reread = useCallback(() => session.reread(), [session]);
  useHints(
    (hint) => touchesForm(hint, target),
    () => void saving.refresh(),
  );
  const pollMs = useLivePoll(REFRESH_MS);
  useEffect(() => {
    const timer = setInterval(() => {
      if (document.visibilityState !== "hidden") void saving.refresh();
    }, pollMs);
    return () => clearInterval(timer);
  }, [saving, pollMs]);
  // A save that didn't arrive is tried again now and then, and when the connection comes back.
  useEffect(() => {
    const retry = () => {
      if (saving.state === "unsaved") void saving.retry();
    };
    const timer = setInterval(() => {
      if (document.visibilityState !== "hidden") retry();
    }, REFRESH_MS);
    window.addEventListener("online", retry);
    return () => {
      clearInterval(timer);
      window.removeEventListener("online", retry);
    };
  }, [saving]);
  // The assistant (M22): the form's entry goes into each turn's context, and its writes to this entry at this layer make
  // the form read the draft again (what is typed is kept and rebased, as for a colleague's changes).
  useAssistantLink(away !== null ? null : { entry: target.entry, type: type.key, locale: target.locale, changeset: target.changeset }, () => void reread());
  // Taking over (or back): the other person may have written meanwhile, so the form reads the draft again first.
  const takeOver = useCallback(() => {
    setTookOver(true);
    return take().then(reread);
  }, [take, reread]);
  useEffect(() => {
    if (tookOver && lease.status === "mine") void reread();
  }, [tookOver, lease.status, reread]);

  // A write refused because the changeset no longer takes edits: the form goes on in the shared draft with what isn't saved.
  const { carried, carrying, dismiss: dismissCarried } = useCarryOn(saving, session, target, initial, handing, leavingPage, onCarried);
  const [came, setCame] = useState(() => (arrival.current !== null && arrival.current.at === target.changeset ? { from: arrival.current.from, fresh: false } : null));
  useEffect(() => {
    arrival.current = null;
  }, [arrival]);

  // An earlier version of the entry has the stage, over its page or its form, until the person goes back to the draft.
  const earlier = useEarlier({ session, target, type, model, withWhole: hold.withWhole, title: session.sys.title ?? t("entry.untitled"), mayBringBack: !readOnly && mayRun(access.data, "entries.restoreVersion") });
  const { close: closeEarlier } = earlier;
  useEffect(() => {
    if (away !== null) closeEarlier();
  }, [away]);
  // Back to the draft: the buttons over the version go with it, so the keyboard goes on where the version was chosen, or at
  // the drawer's button where that is closed.
  const shownVersion = earlier.version?.id ?? null;
  const lastVersion = useRef(shownVersion);
  useEffect(() => {
    const was = lastVersion.current;
    lastVersion.current = shownVersion;
    if (was === null || shownVersion !== null) return;
    requestAnimationFrame(() => {
      if (document.activeElement !== null && document.activeElement !== document.body) return;
      const row = document.querySelector<HTMLElement>(`#editor-drawer:not([hidden]) .history-pick[data-version="${CSS.escape(was)}"]`);
      (row !== null && row.closest("[hidden], [inert]") === null ? row : frame.drawerButton.current)?.focus();
    });
  }, [shownVersion]);

  const surface = useRef<SurfaceControl | null>(null);
  const fieldDrawer = useFieldDrawer();
  const awaitSecondPress = useSecondPress();
  // Whether it may close for something else: over what isn't finished in it, it asks, and it may not.
  const mayLeaveField = useCallback(() => surface.current?.mayLeave() ?? true, []);
  // Another entry's region pressed on the page: whose it is, and the way to edit it there.
  const [elsewhere, setElsewhere] = useState<FocusRequest | null>(null);
  useEffect(() => {
    if (overPage) return;
    setOpenField(null);
    setElsewhere(null);
  }, [overPage]);

  // The way back to the entry's page in the frame, once the person walked to another entry's: taken when they stay here.
  const walkedOff = useRef<(() => void) | null>(null);
  const takeBack = useCallback(() => {
    walkedOff.current?.();
    walkedOff.current = null;
  }, []);
  // What is typed and isn't a value yet goes with the form, with a mode that draws the fields anew (a `[WriteMode]` type's
  // document and its form each draw them in their way), and with the field open over the page.
  const { add: addUnfinished, any: anyUnfinished } = useUnfinishedIn(() => frame.form);
  const redrawn = useLatest((next: EditorMode | null) => {
    const edits = modeFor(next) === "edit";
    return (opensInWriteMode(type) && edits !== (mode === "edit")) || (!edits && surface.current?.unfinished() === true);
  });
  const fields = useMemo(() => ({ any: () => anyUnfinished() || surface.current?.unfinished() === true, redrawn }), [anyUnfinished, redrawn]);
  // The person was asked and stays: neither the page they walked to nor the field they were on their way to is wanted any more.
  const { arriving } = frame;
  const stay = useLatest(() => {
    takeBack();
    arriving.current = null;
    arrivedRef.current = null;
    setArrived(null);
  });
  const leaving = useLeaveCheck(saving, target, frame.pending, fields, stay);
  // Back pressed before the other entry was read: this form never went, so nothing else takes the frame back.
  useEffect(() => {
    if (!frame.pending) takeBack();
  }, [frame.pending, takeBack]);
  // An address without an entry: nothing is left that could ask, so the open field does.
  useEffect(() => {
    if (away === null) return;
    if (mayLeaveField()) setOpenField(null);
    setElsewhere(null);
  }, [away, mayLeaveField]);

  const values = session.values;
  const sys = session.sys;
  // The title as the fields give it while typing (the core's rule, `titleOf`); the entry's own otherwise, which names an
  // asset nobody described by its file.
  const typedTitle = titleOf(type, values);
  const liveTitle = typedTitle !== null && typedTitle.trim().length > 0 ? typedTitle : sys.title;

  // Locales: the site's, each variant's status in this layer; the one the person came from (translation mode's default).
  const { locales: siteLocales, defaultLocale } = useSiteLocales(sys);
  const { statuses, values: otherValues, others: otherLocaleCodes } = useLocaleStatuses(target, sys, type.localized ? siteLocales : []);
  const existing = type.localized ? (sys.locales ?? []) : [];
  const matched = hasMatchedList(type);
  const readOtherValues = useCallback(async (): Promise<ReadonlyMap<string, JsonObject>> => {
    if (otherLocaleCodes.length === 0) return EMPTY_OTHER_VALUES;
    const answers = await Promise.all(
      otherLocaleCodes.map(async (locale) => {
        const queryKey = ["editor-locale", target.entry, locale, target.changeset];
        try {
          const data = await queries.fetchQuery({ queryKey, staleTime: 0, networkMode: "always", retry: false, queryFn: () => api.call("entries.get", { entry: target.entry, locale, changeset: target.changeset }) });
          return [locale, isObject(data.fields) ? data.fields : {}] as const;
        } catch {
          const cached = queries.getQueryData<Entry>(queryKey);
          return cached !== undefined && isObject(cached.fields) ? ([locale, cached.fields] as const) : null;
        }
      }),
    );
    return new Map(answers.filter((a): a is readonly [string, JsonObject] => a !== null));
  }, [api, queries, target.entry, target.changeset, otherLocaleCodes.join(",")]); // eslint-disable-line react-hooks/exhaustive-deps
  const validates = matched && type.localized && existing.length > 1;
  const [validationRevision, setValidationRevision] = useState<number | null>(null);
  // Wait until typing has paused and the save settled before asking the core to validate the entry.
  useEffect(() => {
    if (!validates || session.state !== "saved" || session.dirty) return;
    const timer = setTimeout(() => setValidationRevision(sys.revision), 800);
    return () => clearTimeout(timer);
  }, [validates, session, session.state, session.dirty, sys.revision]);
  const missingQuery = useQuery({
    queryKey: ["editor-missing", target.entry, target.changeset, validationRevision],
    enabled: validates && validationRevision !== null,
    queryFn: async (): Promise<ReadonlyMap<string, number>> => {
      const errorsOf = (
        items: readonly { entry: string | null; problem: { errors?: readonly { code: string; locale?: string | null; entry?: string | null }[] | null } }[],
        fallback: { entry: string | null; problem: { errors?: readonly { code: string; locale?: string | null; entry?: string | null }[] | null } } | null,
      ) =>
        (items.length > 0 ? items : fallback !== null ? [fallback] : [])
          .flatMap((item) => (item.problem.errors ?? []).map((error) => ({ ...error, entry: error.entry ?? item.entry })))
          .filter((error) => error.entry === target.entry);
      if (target.changeset) {
        const result = await api.call("changesets.validate", { changeset: target.changeset });
        const fallback = result.problem ? { entry: target.entry, problem: result.problem } : null;
        return missingLocalesOf(errorsOf(result.problems ?? [], fallback));
      }
      const result = await api.call("entries.validate", { entry: target.entry });
      const fallback = result.problem ? { entry: target.entry, problem: result.problem } : null;
      return missingLocalesOf(errorsOf(result.problems ?? [], fallback));
    },
  });
  const missing = missingQuery.data ?? EMPTY_MISSING_LOCALES;
  const [previewReload, setPreviewReload] = useState(0);
  const [reloadsPending, setReloadsPending] = useState(0);
  useEffect(
    () =>
      onLanguagesChanged((change) => {
        if (change.entry !== target.entry || (change.changeset ?? null) !== (target.changeset ?? null)) return;
        void queries.invalidateQueries({ queryKey: ["editor-locale", target.entry] });
        if (target.locale !== null && change.locales.includes(target.locale)) {
          setReloadsPending((n) => n + 1);
        } else {
          void queries.invalidateQueries({ queryKey: ["editor-missing", target.entry] });
        }
      }),
    [queries, session, target.entry, target.locale, target.changeset],
  );
  const previousKey = `aronia:locale:${target.entry}`;
  const [previous] = useState(() => readStored(previousKey));
  useEffect(() => writeStored(previousKey, target.locale), [previousKey, target.locale]);
  const translating = mode === "translate";
  const [compareWith, setCompareWith] = useState<string | null>(() => {
    const stored = readStored(TRANSLATION_KEY);
    return stored && stored !== target.locale && existing.includes(stored) ? stored : defaultCompare(target.locale, existing, defaultLocale, previous);
  });
  const compare = compareWith && existing.includes(compareWith) && compareWith !== target.locale ? compareWith : defaultCompare(target.locale, existing, defaultLocale, previous);
  useEffect(() => {
    if (translating && compare) writeStored(TRANSLATION_KEY, compare);
  }, [translating, compare]);
  const other = useQuery({
    queryKey: ["editor-other", target.entry, compare, target.changeset],
    enabled: translating && compare !== null,
    queryFn: () => api.call("entries.get", { entry: target.entry, locale: compare, changeset: target.changeset }),
    refetchInterval: pollMs,
  });
  const translation = useMemo((): TranslationView | null => {
    if (!translating || compare === null) return null;
    const fields: JsonObject = isObject(other.data?.fields) ? other.data.fields : {};
    return { locale: compare, language: i18n.languageName(compare), loading: other.isPending, valueAt: (path) => getAt(fields, path, session.buffer.shape) };
  }, [translating, compare, other.data, other.isPending, i18n, session]);

  const { check, runCheck: startCheck, problems, current: checkCurrent } = useEntryCheck({ session, target, model, type, announce });
  // What the last check found in this locale, on its fields.
  const checked = useMemo(
    (): PlacedProblem[] =>
      check.state === "done"
        ? check.problems.flatMap((p) =>
            p.error && p.path !== null && (p.locale === null || p.locale === target.locale)
              ? [{ path: p.path, warning: { code: p.error.code, path: p.error.pointer, message: errorText(p.error, i18n, p.label) } }]
              : [],
          )
        : [],
    [check, target.locale, i18n],
  );
  // The field the pane's page is editing in place (M17-C): its row is marked while the page has it.
  const [onPage, setOnPage] = useState<string | null>(null);
  const pageLocale = type.localized ? target.locale : null;
  const matchedUndo = useMatchedRemovalUndo(session);
  const ctx = useFormValue({
    saving,
    onPage,
    session,
    model,
    type,
    target,
    readOnly,
    hold,
    takenBy: (lease.status === "takenOver" || lease.status === "other") && lease.holder ? holderName(lease.holder, t, adminClient) : null,
    announce,
    translation,
    otherLanguages: otherLocaleCodes,
    otherValues,
    readOtherValues,
    onMatchedRemoved: matchedUndo.onMatchedRemoved,
    checked,
    sharedHint: target.locale !== null && defaultLocale !== null && target.locale !== defaultLocale,
    // The page in the pane follows a plain text field as the editor types (M17-B): only to an overlay that takes
    // patches (the channel checks), for this entry; an entry without variants names no locale.
    patchPage: (path: string, previous: string, value: string) => channel.patch({ entry: target.entry, locale: pageLocale, path, previous, value }),
    syncPage: (path: string, value: string) => channel.sync({ entry: target.entry, locale: pageLocale, path, value }),
    goTo: (path: string) => goToField(path),
  });

  const formRef = useRef<HTMLFormElement>(null);
  // The form's fields the pane's page may edit in place (M17-C) and the one edit open there (M17-C2), in
  // `usePageEdits`: an edit from the page sets the field through the form as typing in it does, and its row is marked
  // (and shown, its list item opened, without taking the focus from the page) while the page has it.
  const { fields: pageFields, onEdit: editFromPage, endEdit: endPageEdit, editing: editingOnPage } = usePageEdits({
    session,
    model,
    type,
    target,
    readOnly,
    readOnlyFields: ctx.readOnlyFields,
    claims: hold.claims,
    set: (path, value) => ctx.set(path, value),
    channel,
    onStart: ({ path }) => {
      setOnPage(path);
      setElsewhere(null);
      // One place at a time: the field open over the page gives way to the one edited in place.
      if (mayLeaveField()) setOpenField(null);
      document.dispatchEvent(new CustomEvent(REVEAL_EVENT, { detail: path }));
      requestAnimationFrame(() => formRef.current?.querySelector(`.form-field[data-path="${CSS.escape(path)}"]`)?.scrollIntoView?.({ block: "nearest" }));
    },
    onEnd: () => setOnPage(null),
  });

  const title = liveTitle && liveTitle.length > 0 ? liveTitle : t("entry.untitled");
  useAssistantPage(pages?.site ?? null, away?.path ?? null, target.locale, target.changeset);
  useBreadcrumbs([type.assetKind === null ? { label: t("nav.content"), to: "/content" } : { label: t("nav.assets"), to: "/assets" }, { label: away?.path ?? title }]);
  useOnStage(away !== null ? null : { id: target.entry, type: type.key, site: sys.site, locale: target.locale, status: sys.status, title: sys.title }, away !== null ? null : title);
  // Shows the form before a field in it is focused: on the stage already, or in the drawer (a hidden panel's inputs take no
  // focus; one the drawer hasn't drawn yet is looked for again).
  const formOnStage = ownStage === "document" || ownStage === "form";
  const fileKey = ownStage === "file" ? fileField(type) : null;
  const fileStage = useMemo(() => (fileKey === null ? null : { entry: target.entry, path: fileKey, place: frame.file }), [target.entry, fileKey, frame.file]);
  // An asset's fields stand open beside its file: what a person opens it for. On a phone the file comes first.
  const { show: showDrawer, beside: drawerBeside } = drawer;
  useEffect(() => {
    if (fileKey !== null && drawerBeside) showDrawer("fields");
  }, [fileKey, drawerBeside, showDrawer]);

  // A field focused in the form outlines its regions in the preview.
  useEffect(() => {
    const form = formRef.current;
    if (!form) return;
    // A field gone into or changed in Browse: the person edits from now on.
    const onEdit = (event: Event) => {
      const at = event.target as Element | null;
      if (form.contains(at) && at?.closest?.("[data-item-path], [data-path]")) setInFields(true);
    };
    const onFocusIn = (event: FocusEvent) => {
      onEdit(event);
      const at = (event.target as Element | null)?.closest?.("[data-item-path], [data-path]");
      const path = at?.getAttribute("data-path") ?? at?.getAttribute("data-item-path");
      if (path) channel.highlight({ entry: target.entry, path });
    };
    form.addEventListener("focusin", onFocusIn);
    // On the document, after React: a state set below its root is drawn before React sees the key, and a field that is drawn
    // with the text from before it loses the letter.
    document.addEventListener("input", onEdit);
    document.addEventListener("change", onEdit);
    return () => {
      form.removeEventListener("focusin", onFocusIn);
      document.removeEventListener("input", onEdit);
      document.removeEventListener("change", onEdit);
    };
  }, [channel, target.entry]);
  // Another mode starts anew: still in a field, or only looking.
  useEffect(() => {
    setTookOver(false);
    setInFields(formRef.current?.contains(document.activeElement) === true);
  }, [mode]);

  // Focus a field named in the address (a problem in another locale linked here, a region clicked in the preview), and
  // outline it in the preview itself: a form that just mounted can focus the field before the listener above is on it
  // (the channel sends the outline again once the overlay is listening).
  const openAtField = useLatest((path: string, caret?: CaretPlace) => {
    if (!formOnStage) drawer.show("fields");
    revealPath(path, caret);
  });
  // Come here from a region pressed on another entry's page: its field opens over the page again, once it is known that
  // the page has the stage (where the site's overlay says where regions are, and the drawer doesn't show the fields).
  const fieldsBeside = drawer.open && drawer.beside && frame.tab === "fields";
  const [arrived, setArrived] = useState<FocusRequest | null>(() => {
    const region = arriving.current;
    return region !== null && region.rect !== undefined && !fieldsBeside && region.entry === target.entry && region.path === focusField ? region : null;
  });
  const arrivedRef = useRef(arrived);
  // A field that waits for a decision, on its way to being opened: over the page once the page can say where it is.
  const [deciding, setDeciding] = useState<string | null>(null);
  // The one the person was led to: the next follows once it is decided.
  const led = useRef<string | null>(null);
  // A picture's description is decided where the picture is chosen.
  const pictures = saving.pictureForms;
  const picturePaths = (p: (typeof pictures)[number]): string[] => {
    const at = p.paths.values().next().value;
    return at === undefined ? [] : [at];
  };
  const decisions = [...new Set([...decisionsOf(session, type), ...pictures.filter((p) => p.session.conflictList().length > 0).flatMap(picturePaths)])];
  const decisionKey = decisions.join("\n");
  /** Goes to a field that waits for a decision, in Edit: Browse opens no field. */
  const decide = useLatest((path: string) => {
    if (!mayLeaveField()) return;
    led.current = path;
    session.decided.delete(path);
    setDeciding(path);
    if (mode === "browse" && modes.includes("edit"))
      void navigate({ to: "/entries/$id", params: { id: target.entry }, search: { ...(target.locale ? { locale: target.locale } : {}), ...(target.changeset ? { changeset: target.changeset } : {}), mode: "edit" } });
  });
  useEffect(() => {
    if (!focusField) return;
    channel.highlight({ entry: target.entry, path: focusField });
    if (arrivedRef.current !== null) return;
    if (decisions.includes(focusField)) decide(focusField);
    else openAtField(focusField, arriving.current?.entry === target.entry && arriving.current.path === focusField ? arriving.current.caret : undefined);
  }, [focusField, channel, target.entry, openAtField]);
  useEffect(() => {
    // (Offered in Browse: once the form is in Edit.)
    if (arrived === null || ownStage === null || (mode === "browse" && modes.includes("edit"))) return;
    arriving.current = null;
    arrivedRef.current = null;
    setArrived(null);
    if (overPage && !fieldsBeside && nameable(arrived.path)) openOver(arrived);
    else openAtField(arrived.path, arrived.caret);
  }, [arriving, arrived, ownStage, overPage, mode, modes]);
  const [pageReady, setPageReady] = useState(0);
  const openDecision = useLatest((path: string, now: boolean): boolean => {
    if (!overPage || fieldsBeside || !nameable(path)) goToField(path);
    else if (channel.has("open")) setOpenField((before) => ({ path, region: { path, locale: target.locale ?? usesLocale ?? "", rect: null }, switched: before !== null, decide: true }));
    else if (now) goToField(path);
    else return false;
    return true;
  });
  useEffect(() => {
    if (deciding === null || ownStage === null || mode === "browse" || frame.pending) return;
    if (openDecision(deciding, false)) {
      setDeciding(null);
      return;
    }
    // A page that says nothing (an older one, or none that answers): the field opens among all the others.
    const timer = setTimeout(() => {
      openDecision(deciding, true);
      setDeciding(null);
    }, DECIDE_WAIT_MS);
    return () => clearTimeout(timer);
  }, [deciding, ownStage, mode, frame.pending, pageReady, openDecision]);
  // Decided by a button: the next one opens. After the last the field stays open, so the text can still be changed. Typing
  // decides nothing, and one that went by itself moves nobody on.
  const onDecided = useLatest(() => {
    const was = led.current;
    if (was === null || decisions.includes(was) || !session.decided.has(was)) return;
    led.current = null;
    if (readOnly) return;
    if (decisions[0] !== undefined) return decide(decisions[0]);
    announce(t("decide.done"));
    // The button pressed went with the choice: the keyboard goes on in the field.
    requestAnimationFrame(() => {
      if (document.activeElement !== null && document.activeElement !== document.body) return;
      if (surface.current !== null) surface.current.focus();
      else revealPath(was);
    });
  });
  useEffect(() => onDecided(), [decisionKey, onDecided]);
  /** Goes to a field after a press, unless the one open over the page asks: the drawer is drawn first, so the focus lands in the same turn. */
  const goToField = (path: string, caret?: CaretPlace) => {
    if (!mayLeaveField()) return;
    flushSync(() => {
      setOpenField(null);
      closeEarlier();
      if (!formOnStage) drawer.show("fields");
    });
    revealPath(path, caret);
  };
  /** Whether a path has rows of its own here (not a hidden field's, or a shared component's). */
  const nameable = (path: string) => placeField(model, type, ctx, path, fieldWords(model, t)) !== null;
  /** Opens a field over the page beside its region, in place of the one open. */
  const openOver = (focus: FocusRequest) => setOpenField((before) => ({ path: focus.path, region: { path: focus.path, locale: focus.locale, rect: focus.rect ?? null }, switched: before !== null, press: { caret: focus.caret } }));
  /** The person goes on elsewhere (the drawer, a dialog): the open field closes first, unless it asks. */
  const leaveField = (go: () => void) => {
    if (!mayLeaveField()) return;
    setOpenField(null);
    go();
  };
  /** All fields, from the bar: with a field open over the page, that field in view. */
  const toggleDrawer = () => {
    if (field === null || drawer.open) frame.toggleDrawer();
    else if (mayLeaveField()) {
      const { path } = field;
      drawer.choose({ open: true, tab: "fields" });
      goToField(path);
    }
  };

  // Asked to go on writing here, or just made: the caret goes where the writing does.
  const startWriting = useLatest((where: "end" | "empty") => {
    const place = placeToWrite(model, type, session.values, where, ctx.readOnlyFields);
    writeAt(place, (path) => {
      if (!formOnStage) drawer.show("fields");
      document.dispatchEvent(new CustomEvent(REVEAL_EVENT, { detail: path }));
    });
  });
  // Not where it can only be read, over an earlier version, or where the person was led to a field.
  const elsewhereBound = away !== null || earlier.version !== null || focusField !== null || deciding !== null || field !== null;
  const caretState = access.isPending ? "wait" : elsewhereBound || mode !== "edit" || readOnly ? "no" : ownStage === null || frame.pending ? "wait" : "ready";
  useCaretWish(target.entry, [target.entry, target.locale, mode].join("|"), caretState, startWriting);

  // A problem's link in the publish dialog, to a field the address names already: nothing changes there, so it is opened here.
  const onFollow = (to: URL) => {
    const locale = to.searchParams.get("locale");
    if (focusField !== null && to.searchParams.get("field") === focusField && to.pathname.endsWith(`/entries/${target.entry}`) && (locale === null || locale === target.locale)) openAtField(focusField);
  };

  // A region pressed on the page: its field opens over the page beside it; in the drawer, where the person has the fields
  // open beside the page, or the site's overlay is older than fields over the page. Another entry's says whose it is
  // first; this entry's in another language opens there.
  const focusFromPreview = useLatest((focus: FocusRequest) => {
    // Browse opens no field, whatever an older overlay sends.
    if (mode === "browse") return;
    const own = focus.entry === target.entry;
    const here = own && (!type.localized || target.locale === null || focus.locale === target.locale);
    // The one open: a press on its own region puts the keyboard back in it, which the page took with the press.
    if (field !== null && here && focus.path === field.region.path) {
      setOpenField((open) => (open?.region.path === focus.path ? { ...open, press: { caret: focus.caret } } : open));
      return;
    }
    if (!mayLeaveField()) return;
    led.current = null;
    setElsewhere(own ? null : focus);
    awaitSecondPress(channel.element, focus.rect ?? null, () =>
      setOpenField((open) => (open?.press?.caret && open.region.path === focus.path ? { ...open, press: { caret: { ...open.press.caret, select: true } } } : open)),
    );
    if (!here) {
      setOpenField(null);
      if (own) editThere(focus);
    } else if (channel.has("open") && !fieldsBeside && nameable(focus.path)) openOver(focus);
    else goToField(focus.path, focus.caret);
  });
  /** The entry a region belongs to, in Edit, with the region's field open over the page. */
  const editThere = (focus: FocusRequest) => {
    arriving.current = focus;
    void navigate({ to: "/entries/$id", params: { id: focus.entry }, search: { ...(focus.locale ? { locale: focus.locale } : {}), ...(target.changeset ? { changeset: target.changeset } : {}), mode: "edit", field: focus.path } });
  };
  // Text double-clicked in Browse: what it takes to edit it is offered beside it, and nothing changes until that is pressed.
  const [offer, setOffer] = useState<EditOffer | null>(null);
  const onOffer = useLatest((next: EditOffer | null) => setOffer(mode === "browse" ? next : null));
  const dropOffer = useCallback(() => setOffer(null), []);
  useEffect(dropOffer, [mode, dropOffer]);
  const isHere = (at: { entry: string; locale: string }) => at.entry === target.entry && (!type.localized || target.locale === null || at.locale === target.locale);
  const editOffered = ({ entry, locale, path, rect, caret }: EditOffer) => {
    setOffer(null);
    const focus: FocusRequest = { entry, locale, path, rect, caret, open: true };
    if (!isHere(focus)) return editThere(focus);
    arrivedRef.current = focus;
    setArrived(focus);
    frame.onMode("edit");
  };
  const onRegion = useLatest((region: RegionUpdate) => {
    if (field === null || region.entry !== target.entry || region.path !== field.region.path) return;
    if (region.ended === "escape") surface.current?.escape();
    else if (region.ended === "away") {
      // A tap beside the fields on a phone may be meant for the page: there the drawer closes by its own means.
      if (!fieldDrawer && mayLeaveField()) setOpenField((open) => (open?.region.path === region.path ? null : open));
    }
    // A field to decide that the page doesn't show: it opens among all the others.
    else if (field.decide === true && region.rect === null && field.region.rect === null) goToField(field.path);
    // The region moved: only that, of the field open now (it may have closed since this was drawn).
    else setOpenField((open) => (open?.region.path === region.path ? { ...open, region: { ...open.region, rect: region.rect } } : open));
  });
  // The page showed, or loaded again: the site renders what is saved, so text that isn't (refused, on its way) is drawn on
  // it again, and the draft is read again, so what is typed there is based on what the page shows.
  const onShown = useLatest((walked: boolean) => {
    setPageReady((n) => n + 1);
    if (walked) {
      // Over what isn't finished in it the open field stays: going to the page's entry asks about it.
      if (surface.current?.unfinished() !== true) setOpenField(null);
      setElsewhere(null);
    }
    for (const { path } of pageFields.editable) {
      const saved = getAt(session.buffer.server, path, session.buffer.shape);
      const typed = session.valueAt(path);
      if (same(typed, saved)) continue;
      channel.patch({ entry: target.entry, locale: pageLocale, path, previous: typeof saved === "string" ? saved : "", value: typeof typed === "string" ? typed : "" });
    }
    if (!session.dirty) void reread();
  });
  /** The field closed: the page has the focus again, where nothing else took it. */
  const closeField = useCallback(() => {
    led.current = null;
    setOpenField(null);
    requestAnimationFrame(() => {
      const at = document.activeElement;
      if (at === null || at === document.body || at === document.documentElement) channel.element?.focus();
    });
  }, [channel]);

  // Done in a field: a third text typed there since it opened is the choice between the two, and the next one follows
  // where the person was led to this one. What can't be saved keeps the field open, with why.
  const [doneProblem, setDoneProblem] = useState<unknown>(null);
  useEffect(() => setDoneProblem(null), [field?.path]);
  const finishing = useRef(false);
  const onDone = async (path: string, edited: boolean) => {
    if (finishing.current) return;
    const conflicts = session.conflictList().filter((c) => isWithin(c.path, path));
    const typed = conflicts.filter((c) => c.typed && !c.gone);
    // Nothing typed over one of them: it is still to be decided.
    const chose = edited && typed.length === conflicts.length;
    const marked = chose && session.markers.some((m) => m.field === path);
    const wasLed = led.current === path && chose;
    led.current = null;
    const third = [
      ...typed.map((c) => ({ session, path: c.path })),
      ...pictures.filter((p) => [...p.paths].some((at) => isWithin(at, path))).flatMap((p) => p.session.conflictList().flatMap((c) => (c.typed && !c.gone ? [{ session: p.session, path: c.path }] : []))),
    ];
    if (third.length > 0) {
      finishing.current = true;
      setDoneProblem(null);
      try {
        const chosen = await Promise.all(third.map((c) => c.session.choose(c.path, "typed")));
        // Changed again in the meantime: the field stays open with the texts as they are now.
        if (chosen.includes(false)) return;
      } catch (err) {
        setDoneProblem(err);
        return;
      } finally {
        finishing.current = false;
      }
    }
    if (marked) {
      finishing.current = true;
      setDoneProblem(null);
      try {
        await session.flush();
        if (session.unsavedAt(path)) {
          if (wasLed) led.current = path;
          return;
        }
        if (session.markers.some((m) => m.field === path)) await form.resolveMarker(path, "mine");
      } catch (err) {
        setDoneProblem(err);
        if (wasLed) led.current = path;
        return;
      } finally {
        finishing.current = false;
      }
    } else void saving.flush();
    const next = decisionsOf(session, type)[0];
    if (wasLed && next !== undefined && next !== path) return decide(next);
    if (wasLed && next === undefined) announce(t("decide.done"));
    closeField();
  };

  // A page the person navigated to in the preview: its entry (or this entry's other locale) opened, in this layer. The
  // router asks the open form first, as any navigation does; the frame stays on the page.
  const follow = useLatest((place: PreviewPlace, back: () => void) => {
    if (place.entry === target.entry && (!type.localized || place.locale === null || place.locale === target.locale)) return;
    walkedOff.current = back;
    void navigate({ to: "/entries/$id", params: { id: place.entry }, search: { ...(place.locale ? { locale: place.locale } : {}), ...(target.changeset ? { changeset: target.changeset } : {}) } });
  });

  // Something typed isn't saved, or waits for the person, until all of it is saved (trying again doesn't end it): the bar
  // shows then, and each kind is said once. A conflict's own box says itself.
  const held = saving.forms.reduce((n, f) => n + f.session.heldAt().length, 0);
  const troubled = canWrite && (saving.state === "unsaved" || saving.state === "attention" || decisions.length > 0);
  const [trouble, setTrouble] = useState(false);
  if (troubled !== trouble && (troubled || saving.state === "saved")) setTrouble(troubled);
  // A save that didn't arrive, until one does. Leaving the text saves too, so Try again stays while that is on its way:
  // it would be gone from under the finger that presses it.
  const [failed, setFailed] = useState(false);
  const failing = saving.state === "unsaved" || (failed && saving.state === "saving");
  if (failing !== failed) setFailed(failing);
  const saidOf = useRef({ unsaved: false, held: 0 });
  useEffect(() => {
    if (!trouble) saidOf.current = { unsaved: false, held: 0 };
    const was = saidOf.current;
    if (saving.state === "unsaved" && !was.unsaved) {
      was.unsaved = true;
      announce(t("editor.save.unsavedAnnounce"));
    } else if (held > was.held) announce(t("refused.summary", { count: held }));
    was.held = held;
  }, [trouble, saving.state, held, announce, t]);

  const runCheck = () => {
    frame.openTab("problems");
    void startCheck();
  };

  const goTo = (p: FoundProblem) => {
    if (p.locale !== null && p.locale !== target.locale) {
      void navigate({
        to: "/entries/$id",
        params: { id: target.entry },
        search: { locale: p.locale, ...(target.changeset ? { changeset: target.changeset } : {}), ...(p.field ? { field: p.field } : {}) },
      });
      return;
    }
    if (p.path) goToField(p.path);
  };

  const typeName = typeLabel(model, type.key);
  const canDiscard = mayRun(access.data, "drafts.discard") && !readOnly;
  const mayPublishHere = rights.variant.includes("content.publish");
  // Publish: the changeset's in a changeset; the shared draft's, or Request review where it needs approval.
  const publishAction = publishActionFor(access.data, { changeset: target.changeset, site: sys.site, type: type.key, rights });
  // When it is taken off the site: the whole entry's time is its invariant part's, a language's is its own.
  const endScope = useMemo((): EndScope => ({ locales: type.localized ? (sys.locales ?? []) : [], whole: rights.invariant.includes("content.publish"), current: target.locale }), [type.localized, sys.locales, rights, target.locale]);
  const mayEnd = mayPublishHere && mayRun(access.data, "entries.setPublishUntil") && (endScope.whole || endScope.locales.length > 0);
  const ends = allEndTimes(sys, target.locale, statuses);
  const endFailures = target.changeset === null ? allEndFailures(sys, target.locale, statuses) : [];
  const [ending, setEnding] = useState<EndAsk | null>(null);
  // Saved: the button that opened the dialog may be another one now. The focus goes to the one in its place.
  const endButton = useRef<(() => void) | null>(null);
  useEffect(() => () => endButton.current?.(), []);
  const keepFocusAtEnd = () => {
    endButton.current?.();
    endButton.current = whenFocusIsLost(() => document.querySelector<HTMLElement>("[data-end-time] button"));
  };
  const onEnd = mayEnd ? setEnding : null;
  const canEnd = onEnd !== null && (sys.status !== "unpublished" || target.changeset !== null);
  const wholeEnd = ends.find((e) => e.locale === null) ?? ends[0];
  const [updating, setUpdating] = useState<{ id: string; title: string } | null>(null);
  const compareOptions = existing.filter((l) => l !== target.locale).map((l) => ({ id: l, label: i18n.languageName(l) }));
  const [entryAction, setEntryAction] = useState<EntryAction | null>(null);

  const compact = useCompactBar();
  const mayHistory = mayRun(access.data, "entries.versions");
  // The bar's "…" menu: everything but the drawer and the main action.
  const onSite = sys.status !== "unpublished" && sys.publishedAt !== null ? siteAddress(sites, { site: sys.site, locale: target.locale, path: sys.url }) : null;
  const menu: BarMenuItem[] = [
    ...(onSite !== null ? [{ id: "site", label: t("site.see"), icon: "external" as const, href: onSite }] : []),
    ...(mayHistory ? [{ id: "history", label: t("history.open"), icon: "history" as const }] : []),
    { id: "check", label: t("problems.check"), icon: "alert", disabled: check.state === "running" },
    ...(mayRun(access.data, "drafts.checkpoint") ? [{ id: "checkpoint", label: t("editor.saveVersion"), icon: "history" as const, disabled: readOnly }] : []),
    ...(mayRun(access.data, "entries.duplicate") && !type.singleton && mayDuplicate(rights) ? [{ id: "duplicate", label: t("content.action.duplicate"), icon: "copy" as const }] : []),
    ...(canEnd ? [{ id: "end", label: t(wholeEnd ? "end.menu.change" : "end.set"), icon: "clock" as const, apart: true }] : []),
    ...(mayRun(access.data, "entries.unpublish") && mayPublishHere && sys.publishedAt ? [{ id: "unpublish", label: t("content.action.unpublish"), icon: "close" as const, apart: true }] : []),
    ...(canDiscard ? [{ id: "discard", label: t("discard.open"), icon: "trash" as const, danger: true, apart: true }] : []),
    ...(mayRun(access.data, "entries.delete") && rights.invariant.includes("content.delete") ? [{ id: "delete", label: t("content.action.delete"), icon: "trash" as const, danger: true, apart: true }] : []),
  ];
  const onMenu = (id: string) => {
    if (id === "history") frame.openTab("history");
    else if (id === "check") runCheck();
    else if (id === "checkpoint") setCheckpointOpen(true);
    else if (id === "discard") setDiscardOpen(true);
    else if (id === "end") setEnding(wholeEnd ? { kind: "change", locale: wholeEnd.locale, at: wholeEnd.at } : { kind: "set" });
    else if (id === "duplicate" || id === "unpublish" || id === "delete") {
      void session.flush();
      setEntryAction(id);
    }
  };
  const workingState = useWorkingState();
  // On a phone the menu has the language and the page's view too, each as a list of its own.
  const localeProps = { target, statuses, missing, canAdd: mayRun(access.data, "entries.addLocale") && canWrite && !readOnly, onAdd: setAdding };
  const localized = target.locale !== null && type.localized;
  const morePages: BarMenuPage[] = [
    ...(localized ? [{ id: "language", label: t("locales.switcher", { language: i18n.languageName(target.locale ?? "") }), icon: "globe" as const, testId: "locale-switcher", items: () => <LocaleItems {...localeProps} /> }] : []),
    ...(frame.stage === "page" ? [{ id: "view", label: t("preview.viewMenu"), icon: "phone" as const, testId: "preview-view", items: () => (frame.view.current ? <ViewItems {...frame.view.current} /> : null) }] : []),
  ];

  // Fields the working changeset changes: the entry's draft there against what is published (entries.diff), marked
  // in the changeset colour. An entry never published has nothing to compare with: nothing is marked.
  const mayDiff = target.changeset !== null && mayRun(access.data, "entries.diff");
  const diff = useQuery({
    queryKey: ["editor-changed", target.entry, target.locale, target.changeset, sys.revision],
    enabled: mayDiff && sys.publishedAt !== null,
    retry: false,
    placeholderData: keepPreviousData,
    queryFn: () => api.call("entries.diff", { entry: target.entry, from: "published", to: "draft", ...(target.locale ? { locale: target.locale } : {}), ...(target.changeset ? { changeset: target.changeset } : {}) }),
  });
  const changed = useMemo((): ChangedFields | null => {
    if (!mayDiff || !diff.data) return null;
    const fields = new Set<string>();
    for (const part of diff.data.parts) if (part.locale === null || part.locale === target.locale) for (const change of part.changes) fields.add(topField(change.path));
    return { name: workingState.title, fields };
  }, [mayDiff, diff.data, target.locale, workingState.title]);
  const form = useMemo(() => ({ ...ctx, changed }), [ctx, changed]);

  // What the person points at in the pane for the assistant (M22-C) is labelled from the form when it is this entry, and
  // the form is saved before the turn, so the host reads what is typed.
  const pointValues = useCallback(
    (entry: string, locale: string | null): PointedSession | null =>
      entry === target.entry && (locale === null || target.locale === null || locale === target.locale)
        ? { type: type.key, values: session.values, title: titleOf(type, session.values) ?? sys.title ?? null, flush: () => saving.saved() }
        : null,
    [session, saving, target.entry, target.locale, type, sys.title],
  );
  // Its fields open over the page: on a phone at a tap, and nothing is typed in place there.
  const offered = useMemo(() => ({ ...pageFields, open: fieldDrawer ? ("tap" as const) : ("double" as const) }), [pageFields, fieldDrawer]);
  const addressSettled = !editingOnPage && atNeed !== "field" && field === null && session.state === "saved" && !session.unsaved;
  const address = useSettledAddress(sys.address ?? null, addressSettled);
  // A message from another tab reads the entry and reloads the preview only after the person has stopped:
  // reloading while they type in a field on the page would lose what they typed there.
  useEffect(() => {
    if (reloadsPending === 0 || !addressSettled) return;
    const timer = setTimeout(() => {
      void session.reread();
      setPreviewReload((n) => n + 1);
      setReloadsPending(0);
    }, ADDRESS_WAIT_MS);
    return () => clearTimeout(timer);
  }, [reloadsPending, addressSettled, session]);
  // The fields the address still needs, by the core's own account of the draft. One filled in stays till the page shows, as the
  // person may not be done with it.
  const needed = useRef<readonly string[]>([]);
  const lacks = sys.addressNeeds ?? [];
  needed.current = address !== null || !type.hasRoute ? NO_FIELDS : lacks.every((key) => needed.current.includes(key)) ? needed.current : [...needed.current, ...lacks.filter((key) => !needed.current.includes(key))];
  const neededNow = needed.current;
  const needFields = useMemo(() => neededNow.flatMap((key) => type.fields.find((f) => f.key === key && fieldShown(f, f.key, ctx)) ?? []), [neededNow, type, ctx]);
  const needs = useMemo(() => needFields.map((def) => fieldLabel(model, { type: type.key }, def, builtInLabel(t))), [needFields, model, type, t]);
  const [needsPlace, setNeedsPlace] = useState<HTMLElement | null>(null);
  // What the frame around the form shows: what has the stage, the modes and the page of this entry.
  const pane = useMemo(
    (): PaneSpec | null =>
      pages !== null
        ? {
            site: pages.site,
            template: pages.template,
            target: { entry: target.entry, locale: target.locale, changeset: target.changeset },
            usesLocale: pages.usesLocale,
            model,
            routed: type.hasRoute,
            url: address,
            title,
            onFocus: focusFromPreview,
            onFollow: follow,
            fields: mode === "browse" ? null : offered,
            onEdit: editFromPage,
            onPageLoad: endPageEdit,
            onRegion,
            onOffer,
            onShown,
            pointValues,
            needs,
            onNeeds: setNeedsPlace,
            needsRead: readOnly,
            reloadKey: previewReload,
          }
        : null,
    [pages?.site, pages?.template, pages?.usesLocale, target.entry, target.locale, target.changeset, mode, model, type.hasRoute, address, title, focusFromPreview, follow, offered, editFromPage, endPageEdit, onRegion, onOffer, onShown, pointValues, needs, readOnly, previewReload],
  );
  const covered = earlier.version !== null;
  const tools = useMemo(() => hasRichText(model, type), [model, type]) && mode !== "browse" && (!readOnly || session.goesOn !== null) && !covered;
  useLayoutEffect(() => setChrome({ stage: ownStage, mode, modes, pane, covered, tools, trouble }), [setChrome, ownStage, mode, modes, pane, covered, tools, trouble]);

  const tabs: readonly TabItem<DrawerTab>[] = [
    ...(frame.stage === "page" || frame.stage === "file" || frame.stage === null ? [{ id: "fields" as const, label: t("editor.tab.fields") }] : []),
    { id: "problems", label: t("problems.title"), count: problems.length > 0 ? i18n.number(problems.length) : null },
    { id: "details", label: t("editor.details") },
    ...(mayHistory ? [{ id: "history" as const, label: t("history.open") }] : []),
  ];
  const tab: DrawerTab = tabs.some((item) => item.id === frame.tab) ? frame.tab : "details";
  // Drawn when first shown, then kept: the history reads versions nobody may ask for.
  const [historyMade, setHistoryMade] = useState(false);
  if (drawer.open && tab === "history" && !historyMade) setHistoryMade(true);
  const panel = (id: DrawerTab) => ({ className: "editor-drawer-panel", role: "tabpanel", id: tabIds(DRAWER_TABS, id).panel, "aria-labelledby": tabIds(DRAWER_TABS, id).tab, hidden: frame.pending || tab !== id });

  // The main action: what stops the entry from publishing first (two texts to choose between, then the rest), then publishing, and nothing where nothing is new. A
  // check's problems count until the draft is saved again.
  const waits = [...session.heldAt().map((h) => pathOf(h.change)), ...pictures.flatMap((p) => picturePaths(p).flatMap((at) => p.session.heldAt().map(() => at)))];
  const toFix = waits.length + (checkCurrent ? problems.length : 0);
  const nothing =
    target.changeset === null && !session.dirty && !saving.picturesChanged && sys.visibilityChanged !== true && (type.localized && statuses.length > 0 ? statuses.every((s) => s.status === null || s.status === "published") && sys.status === "published" : sys.status === "published");
  // With an editor: what the person asked is a step from here, unless they can publish without being approved.
  const approval = useApproval(target.changeset);
  // In the shared draft: what is on its way to the site from a changeset.
  const sentWork = useSentWork(target);
  const sentHere = sentWork.find((w) => w.elsewhere.length === 0);
  const theirRequest = approval?.mine === true && approval.state !== "returned" && (publishAction === null || (approval.state === "waiting" && !publishesDirectly(access.data, sys.site, type.key)));
  // In a changeset nobody is asked about yet, or that was sent back: asking is what is left for someone who can't publish it.
  const asks =
    target.changeset !== null && canWrite && workingState.state === "open" && mayRun(access.data, "changesets.requestReview") && (publishAction === null || (approval?.state === "returned" && !publishesDirectly(access.data, sys.site, type.key)));
  const askWords = approval?.state === "returned" ? ("approval.askAgain" as const) : ("publish.request.open" as const);
  const [asking, setAsking] = useState<ChangesetRecord | null>(null);
  const askNow = async () => {
    if (!target.changeset || !(await saving.saved())) return;
    // As it is now: what was just typed made it another version.
    try {
      setAsking(await queries.fetchQuery({ queryKey: ["changeset", target.changeset, "get"], queryFn: () => api.call("changesets.get", { changeset: target.changeset! }), staleTime: 0 }));
    } catch (error) {
      announce(describeProblem(error, i18n).message);
    }
  };
  // An edit after the approval drops it (the core's rule): the changeset is read again once, rather than half a minute later.
  const approvedAt = useRef<number | null>(null);
  const isApproved = approval?.state === "approved";
  useEffect(() => {
    const before = approvedAt.current;
    approvedAt.current = isApproved ? sys.revision : null;
    if (isApproved && before !== null && before !== sys.revision) void queries.invalidateQueries({ queryKey: ["changeset", target.changeset, "get"] });
  }, [isApproved, sys.revision, queries, target.changeset]);
  const main: MainAction | null =
    compact !== null && failing && canWrite
      ? { kind: "retry" }
      : decisions.length > 0 && !readOnly
        ? { kind: "decide", count: decisions.length }
        : toFix > 0 && !readOnly
          ? { kind: "fix", count: toFix }
          : theirRequest && target.changeset
            ? { kind: "nothing", says: SENT_WORDS[approval.state === "approved" ? "approved" : "in_review"] }
            : asks
              ? { kind: "publish", label: t(askWords), short: t("publish.request.short"), icon: "review", disabled: saving.state === "unsaved" }
            : publishAction === null
              ? null
              : nothing
                ? { kind: "nothing", ...(sentHere ? { says: SENT_WORDS[sentHere.state] } : {}) }
                : {
                    kind: "publish",
                    label: publishAction === "changeset" ? t("publish.changeset.open") : publishAction === "request" ? t("publish.request.open") : t("publish.entry.open"),
                    short: publishAction === "request" ? t("publish.request.short") : t("publish.entry.open"),
                    icon: publishAction === "request" ? "review" : "check",
                    disabled: saving.state === "unsaved",
                  };
  // The tips about the bar, for who can write here: each while the button it is about is there, and no other page has the stage.
  const tipped = canWrite && away === null && !covered && !frame.pending;
  const wroteHere = useSavedAndPaused(saving.savedAt, saving.state === "saved");
  const under = useStageCovered(frame.tip);
  const commenting = useCommenting();
  const { tip, see } = useEditorTip(
    me?.user.id ?? null,
    {
      edit: tipped && ownStage !== null && mode === "browse" && modes.includes("edit"),
      publish: tipped && wroteHere && main?.kind === "publish",
      request: tipped && target.changeset !== null && workingState.state === "open",
    },
    field !== null || under || commenting,
  );
  // Going from Browse to Edit is what its tip asks for, whether it showed or not. Until the stage is known, so isn't the mode.
  const wasIn = useRef<EditorMode | null>(null);
  useEffect(() => {
    if (ownStage === null) return;
    // (Browse going away because no page shows the entry any more is nobody's press.)
    if (wasIn.current === "browse" && mode === "edit" && modes.includes("browse")) see("edit");
    wasIn.current = mode;
  }, [mode, ownStage]);
  const tipWords =
    tip === "edit"
      ? { title: t("tip.edit.title"), text: t("tip.edit", { edit: t("mode.edit") }) }
      : tip === "request"
        ? { title: t("tip.request.title", { title: workingState.title }), text: t("tip.request", { draft: t("working.shared") }) }
        : {
            title: t("tip.publish.title"),
            text: asks || publishAction === "request" ? t("tip.publish.approval") : target.changeset !== null ? t("tip.publish.request", { title: workingState.title }) : t("tip.publish"),
          };
  const tipSaid = tip === null ? null : `${tipWords.title}. ${tipWords.text}`;
  useEffect(() => {
    if (tipSaid !== null) announce(tipSaid);
  }, [tipSaid, announce]);
  // The text last written in, which has the caret again after a press on Try again, or when that button goes while it has the focus.
  const writtenIn = useRef<HTMLElement | null>(null);
  useEffect(() => {
    const onFocus = ({ target }: FocusEvent) => {
      if (target instanceof HTMLElement && target.closest(".editor-form") !== null) writtenIn.current = target;
      else if (!(target instanceof Element) || target.closest(".bar") === null) writtenIn.current = null;
    };
    document.addEventListener("focusin", onFocus);
    return () => document.removeEventListener("focusin", onFocus);
  }, []);
  const writeOn = () => {
    if (writtenIn.current?.isConnected) writtenIn.current.focus({ preventScroll: true });
  };
  useLayoutEffect(() => {
    if (!failing && document.activeElement === document.body) writeOn();
  }, [failing]);
  const retry = () => {
    void saving.retry();
    writeOn();
  };
  const onMain = () => (main?.kind === "retry" ? retry() : leaveField(goMain));
  const goMain = () => {
    if (main?.kind === "publish") see("publish");
    if (main?.kind === "decide") decide(decisions[0]!);
    else if (main?.kind === "publish" && asks) void askNow();
    else if (main?.kind === "publish") {
      void saving.flush();
      setPublishing(true);
    } else if (waits[0] !== undefined) goToField(waits[0]);
    else frame.openTab("problems");
  };

  return (
    <FormContext.Provider value={form}>
      {createPortal(<h1 className={formOnStage && ownStage === "form" ? "editor-title" : "visually-hidden"}>{away?.path ?? title}</h1>, frame.heading)}
      {away === null && !covered && compact === null && localized && frame.localeSlot
        ? createPortal(<LocaleSwitcher {...localeProps} />, frame.localeSlot)
        : null}
      {away !== null ? (
        <>
          <BarSlot place="state">
            <NoEntryHere />
          </BarSlot>
          <BarSlot place="action">
            <Button icon="arrowLeft" onPress={away.back}>
              {t("bar.backTo", { title })}
            </Button>
          </BarSlot>
        </>
      ) : (
        <>
          <BarSlot place="state">
            <Holders others={others} />
            {canWrite ? (
              <SaveIndicator state={saving.state} savedAt={saving.savedAt} onRetry={compact === null && failing ? retry : null} />
            ) : access.isPending ? null : (
              <span className="bar-state" data-testid="read-only-state">
                <Icon name="lock" />
                <span>{t("editor.readOnly")}</span>
              </span>
            )}
          </BarSlot>
          {earlier.version !== null ? (
            <EarlierVersion
              earlier={{ ...earlier, version: earlier.version }}
              target={target}
              type={type}
              model={model}
              title={title}
              site={type.hasRoute ? (pages?.site ?? null) : null}
              paned={frame.paned}
              stage={frame.cover}
              strip={frame.strip}
              drawer={{ open: drawer.open, label: t("history.open"), onToggle: toggleDrawer, ref: frame.drawerButton }}
              compact={compact !== null}
            />
          ) : (
            <BarSlot place="action">
              <EntryActions
                drawer={{ open: drawer.open, label: formOnStage ? t("editor.details") : t("drawer.fields"), onToggle: toggleDrawer, ref: frame.drawerButton }}
                main={main}
                onMain={onMain}
                menu={menu}
                onMenu={(id) => leaveField(() => onMenu(id))}
                busy={frame.pending}
                compact={compact === null ? null : { modes: compact.modes || modes.length < 2 ? null : { modes, mode, onChange: frame.onMode }, pages: morePages }}
              />
            </BarSlot>
          )}
          {createPortal(
            <>
              {elsewhere !== null ? <OtherEntryNote region={elsewhere} changeset={target.changeset} onEdit={() => editThere(elsewhere)} onClose={() => setElsewhere(null)} /> : null}
              <StripNotices lease={lease} onTakeOver={() => void takeOver()} session={session} saving={saving} model={model} type={type} from={carried ?? came} claimed={hold.claims.size > 0} carrying={carrying} covered={field !== null} mayWrite={canWrite} onSite={onSite} onDismissFrom={carried === null ? () => setCame(null) : dismissCarried} />
              {target.changeset === null ? <EndFailedNotes failures={endFailures} title={title} onEnd={onEnd} /> : null}
              {target.changeset === null ? <SentNotes work={sentWork} target={target} title={title} canWrite={canWrite} hasChanges={sys.status === "changed"} onUpdate={canWrite && mayPublishHere && mayRun(access.data, "changesets.updateScheduled") ? (request) => leaveField(() => setUpdating(request)) : null} /> : <><ApprovalSays changeset={target.changeset} /><ApprovalNote changeset={target.changeset} canWrite={canWrite} onTakeBack={canWrite && !readOnly && mayRun(access.data, "changesets.removeEntry") ? () => leaveField(() => onTakeBack({ changeset: target.changeset!, entry: target.entry, title, neverLive: neverPublished({ sys }), saved: () => saving.saved(), handOver: () => saving.handOver() })) : null} /></>}
            </>,
            frame.strip,
          )}
        </>
      )}
      {tip !== null ? createPortal(<EditorTip tip={tip} {...tipWords} onClose={() => see(tip)} />, frame.tip) : null}
      {needsPlace !== null && away === null && needFields.length > 0
        ? createPortal(
            <AddressNeeds
              type={type.key}
              fields={needFields}
              ready={atNeed === "field" && lacks.length === 0 && (sys.address ?? null) !== null}
              onAt={setAtNeed}
              onGone={() => requestAnimationFrame(() => (document.activeElement === null || document.activeElement === document.body ? channel.element?.focus() : undefined))}
            />,
            needsPlace,
          )
        : null}
      {offer !== null && mode === "browse" && away === null && !covered && !frame.pending ? (
        <EditHere
          offer={offer}
          channel={channel}
          changeset={target.changeset}
          model={model}
          own={isHere(offer) ? canWrite && modes.includes("edit") && writable(model, type, ctx, offer.path, ctx.readOnlyFields, t) : null}
          onEdit={() => editOffered(offer)}
          onClose={dropOffer}
        />
      ) : null}
      {field !== null ? (
        <FieldSurface
          key={field.region.path}
          open={field}
          type={type}
          target={target}
          channel={channel}
          why={null}
          notice={<LeaseNotice lease={lease} form={{ session, model, type }} onTakeOver={() => void takeOver()} testId="field-surface-lease" />}
          control={surface}
          onWiden={(path) => setOpenField((open) => (open === null ? null : { ...open, path }))}
          onFields={() => goToField(field.path)}
          onClose={closeField}
          onDone={(path, changed) => void onDone(path, changed)}
          problem={doneProblem}
        />
      ) : null}
      {createPortal(
        <OpenFieldSurfaceContext.Provider value={field?.path ?? null}>
          {frame.pending ? <Loading label={t("common.loading")} /> : null}
          <div className="editor-form-body" hidden={frame.pending}>
            {translating ? (
              <div className="translation-bar" data-testid="translation-bar">
                {compare === null ? (
                  <p className="muted">{t("translation.none")}</p>
                ) : (
                  <SelectField label={t("translation.compareWith")} value={compare} onChange={setCompareWith} options={compareOptions} />
                )}
              </div>
            ) : null}
            <FormNotices reads={canWrite || access.isPending ? null : !outsideLimits ? "none" : sys.site === null ? "shared" : "outside"} noPreviewOn={noPreviewOn} />
            <form
              ref={formRef}
              className="editor-form"
              aria-label={t("editor.formLabel", { type: typeName })}
              onSubmit={(e) => {
                e.preventDefault();
                void session.flush();
              }}
            >
              <UnfinishedContext.Provider value={addUnfinished}>
                <FileStageContext.Provider value={fileStage}>
                  <PublishedValues on={tools && formOnStage} target={target} sys={sys} type={type} shape={session.buffer.shape}>
                    <ToolsInField when={!formOnStage}>{ownStage === "document" ? <WriteDocument type={type} /> : <FormSections fields={type.fields} owner={{ type: type.key }} />}</ToolsInField>
                  </PublishedValues>
                </FileStageContext.Provider>
              </UnfinishedContext.Provider>
            </form>
          </div>
        </OpenFieldSurfaceContext.Provider>,
        frame.form,
      )}
      {createPortal(<DrawerHead title={title} typeName={typeName} tabs={tabs} tab={tab} onTab={(next) => drawer.choose({ open: true, tab: next })} onClose={frame.closeDrawer} />, frame.drawerHead)}
      {createPortal(
        <>
          <div {...panel("problems")}>
            <ProblemsPanel check={check} model={model} type={type} onGo={goTo} changeset={target.changeset} onCheck={runCheck} />
          </div>
          <div {...panel("details")}>
            <EntryPanel entry={sys} target={target} statuses={statuses} others={others} ends={ends} failures={endFailures} sent={sentWork} onEnd={onEnd} />
            <VisibilityPanel
              sys={sys}
              target={target}
              model={model}
              type={type}
              onChanged={(message) => {
                announce(message);
                // The entry's sys read again (its own visibility, and whether the changeset changes it), in the form
                // as it is: nothing in the draft changed, so the form and its tab stay.
                void session.reread();
              }}
            />
            {type.assetKind !== null ? <WhereUsedPanel target={target} usesLocale={usesLocale} model={model} /> : null}
            {(type.kind === "page" || type.hasRoute) && sys.status !== "unpublished" ? <EntryStatisticsPanel site={sys.site ?? scope ?? chosenSite} entry={target.entry} locale={target.locale} /> : null}
          </div>
          {mayHistory ? (
            <div {...panel("history")}>
              {historyMade ? (
                <HistoryPanel
                  target={target}
                  entryType={type.key}
                  model={model}
                  session={session}
                  earlier={earlier}
                  onChoose={(version, versions) =>
                    leaveField(() => {
                      earlier.choose(version, versions);
                      drawer.uncover();
                    })
                  }
                />
              ) : null}
            </div>
          ) : null}
        </>,
        frame.drawerPanels,
      )}
      <CheckpointDialog isOpen={checkpointOpen} onOpenChange={setCheckpointOpen} session={session} onDone={() => announce(t("editor.versionSaved"))} />
      {canDiscard ? (
        <DiscardDialog
          isOpen={discardOpen}
          onOpenChange={setDiscardOpen}
          target={target}
          session={session}
          model={model}
          type={type}
          withWhole={hold.withWhole}
          onDiscarded={() => {
            announce(t("discard.done"));
            void onReload();
          }}
        />
      ) : null}
      <EntryActionDialog
        action={entryAction}
        entry={target.entry}
        title={title}
        changeset={target.changeset}
        page={type.hasRoute}
        shared={sys.site === null}
        type={type.key}
        onClose={() => setEntryAction(null)}
        onDone={(action, result, into) => {
          announce(t("content.action.done", { title }));
          if (action === "duplicate") void navigate({ to: "/entries/$id", params: { id: result.entry.id }, search: { ...(target.locale ? { locale: target.locale } : {}), ...(into ? { changeset: into } : {}), mode: "edit" } });
          else if (action === "delete") void navigate({ to: type.assetKind === null ? "/content" : "/assets" });
          else void onReload();
        }}
      />
      <AddLocaleDialog locale={adding} onClose={() => setAdding(null)} target={target} session={session} existing={existing} />
      {publishAction === "changeset" && target.changeset ? (
        <PublishChangesetDialog changeset={target.changeset} isOpen={publishing} onOpenChange={setPublishing} onPublished={onChangesetPublished} />
      ) : publishAction === "entry" || publishAction === "request" ? (
        <PublishEntryDialog
          isOpen={publishing}
          onOpenChange={setPublishing}
          session={saving}
          pictures={saving.usedPictures}
          target={target}
          model={model}
          type={type}
          title={title}
          site={sys.site}
          locales={existing}
          language={target.locale}
          end={mayEnd ? endScope : null}
          ends={ends}
          onReleased={(released) => {
            // At once: the dialog is gone before this form is drawn again.
            const pictures = saving.usedPictures.some((p) => released.entries.includes(p));
            if (pictures || released.entries.includes(target.entry)) saving.handOver();
            void queries.invalidateQueries({ queryKey: ["editor-locale", target.entry] });
            if (matched) announceLanguagesChanged({ entry: target.entry, changeset: target.changeset, locales: existing });
            return onReleased(released, pictures);
          }}
          onFollow={onFollow}
        />
      ) : null}
      {ending !== null ? (
        <EndTimeDialog
          ask={ending}
          target={target}
          title={title}
          scope={endScope}
          onClose={() => setEnding(null)}
          onDone={(message) => {
            setEnding(null);
            announce(message);
            // Nothing in the draft changed: the form stays, and reads its entry again.
            void session.reread().finally(keepFocusAtEnd);
          }}
          onFollow={onFollow}
          onAsked={(released) => {
            setEnding(null);
            void onReleased(released, false);
          }}
        />
      ) : null}
      {updating !== null ? (
        <UpdateScheduledDialog
          request={updating}
          entry={target.entry}
          title={title}
          locales={endScope.locales}
          type={type}
          model={model}
          others={sentWork}
          saved={() => saving.saved()}
          onClose={() => setUpdating(null)}
          onUpdated={(released) => {
            saving.handOver();
            return onReleased(released, false);
          }}
          onFollow={onFollow}
        />
      ) : null}
      {asking !== null ? <RequestReviewDialog view={asking} isOpen onClose={() => setAsking(null)} onAsked={async () => {}} onFollow={onFollow} onDone={() => announce(t("manage.reviewRequested"))} /> : null}
      <Toast message={earlier.message} onClose={earlier.closeMessage} />
      <Toast message={matchedUndo.message} onClose={matchedUndo.onClose} />
      {leaving}
    </FormContext.Provider>
  );
}

/**
 * The form, kept across renders of the page around it (the breadcrumbs follow the title, which would otherwise render
 * the whole form a second time on each key press). It subscribes to the session itself.
 */
const EditorForEntry = memo(Editor, function sameEditor(a, b) {
  return (
    a.initial === b.initial &&
    a.type === b.type &&
    a.model === b.model &&
    a.target.entry === b.target.entry &&
    a.target.locale === b.target.locale &&
    a.target.changeset === b.target.changeset &&
    a.focusField === b.focusField &&
    a.asked === b.asked &&
    a.openedIn === b.openedIn &&
    a.handing === b.handing &&
    a.leavingPage === b.leavingPage &&
    a.onReload === b.onReload &&
    a.onReleased === b.onReleased &&
    a.onTakeBack === b.onTakeBack &&
    a.onChangesetPublished === b.onChangesetPublished &&
    a.onCarried === b.onCarried
  );
});

/** A stable callback that always runs the latest `fn` (what the frame holds keeps working as the form re-renders). */
function useLatest<A extends unknown[], R>(fn: (...args: A) => R): (...args: A) => R {
  const ref = useRef(fn);
  useLayoutEffect(() => {
    ref.current = fn;
  });
  return useCallback((...args: A) => ref.current(...args), []);
}

/** The field with an asset's file, or null for a type without one. */
const fileField = (type: TypeDef) => (type.assetKind === null ? null : (type.fields.find((f) => f.kind === "blob")?.key ?? null));
const hasFile = (type: TypeDef) => fileField(type) !== null;

interface EntryStage {
  mode: EditorMode;
  modes: readonly EditorMode[];
  /** The mode an address gives that names this one, or none. */
  modeFor: (asked: EditorMode | null) => EditorMode;
  /** What has the stage, or null while it isn't known yet. */
  stage: StageView | null;
  /** Where the entry's page, or the pages that use it, are shown; null where there is none to show. */
  pages: { site: string; template: string; usesLocale: string | null } | null;
  usesLocale: string | null;
  /** The site the page would be on, which has no preview address here. */
  noPreviewOn: string | null;
}

/**
 * The entry's modes and what has the stage in each (docs/spec/13-admin.md#modes). The page shows with a preview route, a
 * site, the right to make a preview token, and a page to show: the entry's own, or one using it. An entry outside any site
 * (an author, a tag) shows on the pages that use it, on one site: the one the switcher has chosen when its pages use it,
 * else (All sites, or none of its pages there) the first site in sites.list's order whose pages use it and that has a
 * preview address. An entry of a site shows on its own. Without a page the form has the stage, and Browse goes.
 */
function useStage({ asked, target, type, sys, openedIn, canWrite }: { asked: EditorMode | null; target: EditorTarget; type: TypeDef; sys: Entry["sys"]; openedIn: string | null; canWrite: boolean }): EntryStage {
  const access = useAccess();
  const { site: chosenSite, scope, sites, ready } = useSite();
  const anyPreview = useAnyPreview();
  const hasPreview = useHasPreview();
  const mayPreview = mayRun(access.data, "preview.createToken");
  const defaultLocaleOf = (site: string | null) => sites.find((s) => s.id === site)?.defaultLocale ?? null;
  // An entry without locales is shown on pages in the locale it was opened from, else the site's default.
  const firstLocale = openedIn ?? defaultLocaleOf(sys.site ?? chosenSite);
  const { uses, pages: usedOnAll } = usePreviewPages(target, firstLocale, mayPreview && anyPreview && !type.hasRoute);
  const pageSites = sites.map((s) => s.id).filter((id) => usedOnAll.some((p) => p.site === id));
  const site = sys.site ?? (scope !== null && pageSites.includes(scope) ? scope : (pageSites.find(hasPreview) ?? pageSites[0] ?? chosenSite));
  const usesLocale = openedIn ?? defaultLocaleOf(site);
  const usedOn = usedOnAll.filter((p) => p.site === null || p.site === site);
  // The site's preview address (a host per locale: the locale's); a site without one here says so.
  const template = usePreviewTemplate(site, target.locale ?? usesLocale);
  const pages = mayPreview && template !== null && previewOrigin(template) !== null && site !== null ? { site, template, usesLocale } : null;
  const noPreviewOn = mayPreview && site !== null && template === null && (type.hasRoute || usedOn.length > 0) ? site : null;

  const undecided = access.isPending || !ready || (pages !== null && !type.hasRoute && uses.isPending);
  const shows = undecided ? null : pages !== null && (type.hasRoute || usedOn.length > 0);
  const translates = canWrite && type.localized && target.locale !== null;
  const modes = useMemo((): readonly EditorMode[] => [...(shows !== false ? (["browse"] as const) : []), ...(canWrite ? (["edit"] as const) : []), ...(translates ? (["translate"] as const) : [])], [shows, canWrite, translates]);
  // An asset opens on its file: that, and the point its pictures are cropped around, are what it is about.
  const modeFor = (named: EditorMode | null): EditorMode => {
    const wanted = named ?? (type.assetKind === null ? "browse" : "edit");
    return modes.includes(wanted) ? wanted : canWrite ? "edit" : "browse";
  };
  const mode = modeFor(asked);
  const writes = opensInWriteMode(type);
  // An asset shows its file, with its fields in the drawer.
  const form = hasFile(type) ? "file" : writes ? "document" : "form";
  const stage: StageView | null =
    mode === "translate" ? "form" : mode === "edit" && (writes || type.assetKind !== null) ? form : shows === null ? null : shows ? "page" : form;
  return { mode, modes, modeFor, stage, pages, usesLocale, noPreviewOn };
}
