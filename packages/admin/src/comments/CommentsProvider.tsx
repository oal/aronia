// What the frame's Comments tab, the bar's button and the thread over the page share (docs/spec/15-comments.md#in-the-admin): the
// comments of the chosen site and of the page on the stage, which are ticked, the thread that is open and the list previous and
// next go through, and the comment being written. It stands above the page, so a thread stays open from one entry to the next.
import { useInfiniteQuery, useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { useNavigate, useRouterState } from "@tanstack/react-router";
import { createContext, useCallback, useContext, useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { mayRun, useAccess, useApp, useSessionInfo, useSite, useWorkingIn } from "../app.js";
import { ShellContext, type Staged } from "../components/frame.js";
import { Toast, type ToastMessage } from "../components/Toast.js";
import type { CommentSelection } from "../editor/preview/link.js";
import { entryInPath, type EditorMode } from "../editor/search.js";
import { useI18n } from "../i18n/i18n.js";
import { anchorOf, draftKey, isEntryId, ENTRIES, mayBeFixed, onceEach, onPage, PAGE, readMarks, siteOrder, startsTicked, writeMarks, type Comment, type Draft } from "./model.js";
import { useLiveComments } from "./live.js";
import { useLivePoll } from "../live/poll.js";
import { readPage } from "./read.js";
import { keepTyped, readTyped } from "./typed.js";

export type Scope = "site" | "page";

/** What an editor on the stage says of its page, for the tab and the thread. */
export interface OnStage {
  mode: EditorMode;
  /** The page is shown and takes marks: its overlay knows comments. */
  marks: boolean;
}

export interface CommentsApi {
  /** The person may read comments here. */
  available: boolean;
  mayWrite: boolean;
  mayResolve: boolean;
  /** The site's open comments, as far as they are read, and how many there are in all, those fixed in a changeset included. */
  site: { comments: readonly Comment[]; total: number | null; isPending: boolean; error: unknown; more: (() => void) | null; isLoadingMore: boolean };
  /** The page's, in its order; empty without an entry on the stage. */
  page: readonly Comment[];
  /** Every open comment the page can mark: on its own entry, and on the others it has said it shows. */
  markable: readonly Comment[];
  /** Whether the page shows anything of the comment's entry. What is on any other is none of the page's to know. */
  shows: (comment: Comment) => boolean;
  pageError: unknown;
  pagePending: boolean;
  staged: Staged | null;
  scope: Scope;
  setScope: (scope: Scope) => void;
  /** What the tab lists. */
  listed: readonly Comment[];
  marks: boolean;
  setMarks: (shown: boolean) => void;
  ticked: (comment: Comment) => boolean;
  tick: (id: string, on: boolean) => void;
  /** The listed comments that go to an agent. */
  picked: readonly Comment[];
  chosen: string | null;
  /** The chosen comment as it was last read, resolved or not; null until it is. */
  comment: Comment | null;
  /** It was deleted while its thread was open. */
  gone: boolean;
  /** Why what has become of it can't be read, and the way to read it again. */
  lost: { error: unknown; again: () => void } | null;
  /** What previous and next go through, as far as it is read, where the chosen one is in it, and how many there are. */
  walk: { scope: Scope; comments: readonly Comment[]; at: number; count: number };
  /** Opens the thread of a comment the page shows, in place. */
  choose: (id: string) => void;
  /** Opens a comment's page, with its thread. */
  open: (comment: Comment) => void;
  step: (by: 1 | -1) => void;
  close: () => void;
  draft: Draft | null;
  /** Starts a comment on what is selected, or without it on the page's entry. */
  begin: (selection: CommentSelection | null) => void;
  /** What is typed in a new comment (by `draftKey`), or in a thread's reply (by its id): kept until it is sent. */
  typed: (key: string) => string;
  type: (key: string, text: string) => void;
  /** Its text is on its way: it isn't sent again, nor changed. */
  sending: (key: string) => boolean;
  /** Why it wasn't taken, until it is changed or sent again. */
  refused: (key: string) => unknown;
  /** Follows a text on its way: `sent` with null once it is, or with why not. */
  sends: (key: string) => void;
  sent: (key: string, error: unknown) => void;
  /** After a comment was written, answered, resolved…: everything that shows it is read again. */
  wrote: (comment: Comment | null) => Promise<void>;
  /** The comment was resolved: on to the next in the list, or closed. */
  resolved: (id: string) => void;
  selection: CommentSelection | null;
  setSelection: (selection: CommentSelection | null) => void;
  /** "Edit this" shows beside the selection and has Comment in it. */
  joined: boolean;
  setJoined: (joined: boolean) => void;
  /** Which comments the page shows, in its order, and the entries it shows anything of. */
  setFound: (found: readonly string[], entries: readonly string[]) => void;
  setOnStage: (stage: OnStage | null) => void;
  onStage: OnStage | null;
  /** Shows the tab, or closes the panel when it is the one shown. */
  toggleTab: () => void;
  tabShown: boolean;
  /** Over the page, the panel closes for what was picked in it. */
  makeWay: () => void;
  say: (text: string) => void;
  /** Counts the threads opened: each takes the focus. */
  opened: number;
}

const CommentsContext = createContext<CommentsApi | null>(null);

/** The frame's comments; null outside it, and where the person may not read them. */
export function useComments(): CommentsApi | null {
  const value = useContext(CommentsContext);
  return value?.available ? value : null;
}

const CommentingContext = createContext(false);

/** Whether a thread or a new comment lies over the page. Apart from the rest, so the editor isn't drawn again for what is typed there. */
export const useCommenting = () => useContext(CommentingContext);

/** A map with a key set, or without it; the same one where that is no change. */
function changedMap<T>(map: ReadonlyMap<string, T>, key: string, value: T | undefined): ReadonlyMap<string, T> {
  if (map.get(key) === value) return map;
  const next = new Map(map);
  if (value === undefined) next.delete(key);
  else next.set(key, value);
  return next;
}

/** How often the comments are read again without a live stream. */
const POLL_MS = 30_000;

const NONE: readonly Comment[] = [];
const NO_ENTRIES: readonly string[] = [];
const sameFound = (a: readonly string[], b: readonly string[]) => a.length === b.length && a.every((id, i) => id === b[i]);

export function CommentsProvider({ staged, children }: { staged: Staged | null; children: ReactNode }) {
  const { api } = useApp();
  const { t } = useI18n();
  const access = useAccess().data;
  const queries = useQueryClient();
  const navigate = useNavigate();
  const { panel } = useContext(ShellContext);
  const { site: chosenSite, allSites } = useSite();
  const site = allSites ? null : chosenSite;
  const { changeset } = useWorkingIn();
  const pathname = useRouterState({ select: (s) => s.location.pathname });
  const available = access !== undefined && mayRun(access, "comments.list");
  const mayWrite = access !== undefined && mayRun(access, "comments.create");
  const mayResolve = access !== undefined && mayRun(access, "comments.resolve");
  const layer = changeset ? { changeset } : {};

  const refetchInterval = useLivePoll(POLL_MS);
  const siteQuery = useInfiniteQuery({
    queryKey: ["comments", "site", site, changeset],
    enabled: available,
    initialPageParam: null as string | null,
    queryFn: ({ pageParam }) => api.call("comments.list", { limit: PAGE, ...(site ? { site } : {}), ...layer, ...(pageParam ? { cursor: pageParam } : {}) }),
    getNextPageParam: (last) => last.next,
    refetchInterval,
    retry: false,
  });
  const entry = staged?.id ?? null;
  const [found, setFoundState] = useState<readonly string[]>([]);
  const [entries, setEntries] = useState<readonly string[]>([]);
  const setFound = useCallback((next: readonly string[], on: readonly string[]) => {
    setFoundState((now) => (sameFound(now, next) ? now : next));
    setEntries((now) => (sameFound(now, on) ? now : on));
  }, []);
  // The page's own entry first, and the others it names, at most as many as one call takes.
  const shown = useMemo(() => (entry === null ? NO_ENTRIES : [entry, ...entries.filter((id) => id !== entry && isEntryId(id))].slice(0, ENTRIES)), [entry, entries]);
  const pageKey = ["comments", "page", changeset, entry] as const;
  const pageQuery = useQuery({
    queryKey: [...pageKey, ...shown.slice(1).sort()],
    enabled: available && entry !== null,
    queryFn: () => readPage((input) => api.call("comments.list", { ...input, ...layer }), shown),
    // What is read already stays while the page names more entries.
    placeholderData: (before, query) => (query !== undefined && pageKey.every((part, i) => query.queryKey[i] === part) ? before : undefined),
    refetchInterval,
    retry: false,
  });
  const siteRead = useMemo(() => siteQuery.data?.pages.flatMap((page) => page.items) ?? NONE, [siteQuery.data]);
  // As the page's read has them, which is read again more often: it says whether the words are still there.
  const read = useMemo(() => onceEach(siteRead, pageQuery.data ?? NONE), [siteRead, pageQuery.data]);
  const siteComments = useMemo(() => {
    const now = new Map(read.map((c) => [c.id, c]));
    return siteOrder(siteRead.map((c) => now.get(c.id) ?? c), entry, found);
  }, [siteRead, read, entry, found]);
  const locale = staged?.locale ?? null;
  const pageComments = useMemo(() => (entry === null ? NONE : onPage(read.filter((c) => c.entry.id === entry), read, entry, locale, found)), [entry, read, locale, found]);
  const shows = useCallback((comment: Comment) => shown.includes(comment.entry.id), [shown]);
  const markable = useMemo(() => read.filter(shows), [read, shows]);
  useLiveComments({ entries: shown, changeset });

  const [wantedScope, setScope] = useState<Scope>("site");
  const scope = entry === null ? "site" : wantedScope;
  const listed = scope === "site" ? siteComments : pageComments;
  const [marks, setMarksState] = useState(readMarks);
  const setMarks = useCallback((shown: boolean) => {
    setMarksState(shown);
    writeMarks(shown);
  }, []);
  // What the person said, over what each starts as.
  const [ticks, setTicks] = useState<ReadonlyMap<string, boolean>>(() => new Map());
  const tick = useCallback((id: string, on: boolean) => setTicks((now) => new Map(now).set(id, on)), []);
  const ticked = useCallback((comment: Comment) => mayBeFixed(comment) && (ticks.get(comment.id) ?? startsTicked(comment)), [ticks]);
  const picked = useMemo(() => listed.filter(ticked), [listed, ticked]);

  /** The open thread: the comment, the entry it was opened on, the list it was opened from, and what had the focus. */
  const [thread, setThread] = useState<{ id: string; on: string | null; from: Scope } | null>(null);
  const [draft, setDraft] = useState<Draft | null>(null);
  const [opened, setOpened] = useState(0);
  const opener = useRef<HTMLElement | null>(null);
  const rowOf = useRef<string | null>(null);
  const chosen = thread?.id ?? null;
  const known = siteComments.find((c) => c.id === chosen) ?? pageComments.find((c) => c.id === chosen) ?? null;
  const one = useQuery({
    queryKey: ["comments", "one", chosen, changeset],
    enabled: available && chosen !== null && known === null,
    queryFn: async () => (await api.call("comments.list", { ids: [chosen!], state: "all", ...layer })).items[0] ?? null,
    retry: false,
  });
  // Somebody else may resolve or delete it while it is read or answered: its thread stays, as it was, until what has become of it is read.
  const lastRead = useRef<Comment | null>(null);
  const now = known ?? one.data ?? null;
  if (now !== null) lastRead.current = now;
  const comment = chosen === null ? null : (now ?? (lastRead.current?.id === chosen ? lastRead.current : null));
  const gone = chosen !== null && known === null && one.data === null;
  const refetchOne = one.refetch;
  const lostTo = chosen !== null && known === null && one.isError ? one.error : null;
  const lost = useMemo(() => (lostTo === null ? null : { error: lostTo, again: () => void refetchOne() }), [lostTo, refetchOne]);
  const walked = thread?.from === "site" ? siteComments : pageComments;
  const at = walked.findIndex((c) => c.id === chosen);
  const siteTotal = siteQuery.hasNextPage ? (siteQuery.data?.pages.at(-1)?.total ?? 0) : siteComments.length;
  const count = thread?.from === "site" ? Math.max(siteTotal, siteComments.length) : walked.length;
  const walk = useMemo(() => ({ scope: thread?.from ?? ("page" as const), comments: walked, at, count }), [thread?.from, walked, at, count]);

  const tabShown = panel.shown === "comments";
  const [selection, setSelection] = useState<CommentSelection | null>(null);
  const [joined, setJoined] = useState(false);
  const [onStage, setOnStage] = useState<OnStage | null>(null);
  const [toast, setToast] = useState<ToastMessage | null>(null);
  const say = useCallback((text: string) => setToast((now) => ({ id: (now?.id ?? 0) + 1, text })), []);

  const user = useSessionInfo()?.user.id ?? null;
  const [texts, setTexts] = useState<ReadonlyMap<string, string>>(() => readTyped(user));
  const textsOf = useRef(user);
  useEffect(() => {
    if (textsOf.current === user) return keepTyped(user, texts);
    // Who it is was read after this was drawn, or somebody else signed in.
    textsOf.current = user;
    setTexts(readTyped(user));
  }, [user, texts]);
  const typed = useCallback((key: string) => texts.get(key) ?? "", [texts]);
  const type = useCallback((key: string, text: string) => {
    setTexts((now) => changedMap(now, key, text === "" ? undefined : text));
    setRefusals((now) => changedMap(now, key, undefined));
  }, []);
  const [onTheirWay, setOnTheirWay] = useState<ReadonlyMap<string, true>>(() => new Map());
  const [refusals, setRefusals] = useState<ReadonlyMap<string, unknown>>(() => new Map());
  const sending = useCallback((key: string) => onTheirWay.has(key), [onTheirWay]);
  const refused = useCallback((key: string) => refusals.get(key) ?? null, [refusals]);
  const sends = useCallback((key: string) => {
    setOnTheirWay((now) => changedMap(now, key, true));
    setRefusals((now) => changedMap(now, key, undefined));
  }, []);
  const sent = useCallback(
    (key: string, error: unknown) => {
      setOnTheirWay((now) => changedMap(now, key, undefined));
      if (error === null) return type(key, "");
      setRefusals((now) => changedMap(now, key, error));
      // Its thread is closed: nothing there says that it failed.
      const { thread: open, draft: writing } = latest.current;
      if (open?.id !== key && (writing === null || draftKey(writing) !== key)) say(t("comments.notSent"));
    },
    [type, say, t],
  );

  const keepOpener = () => {
    const active = document.activeElement;
    // Gone through with previous and next: what opened the first one.
    if (active instanceof HTMLElement && active !== document.body && active.closest("[data-comment-thread]") === null) opener.current = active;
  };
  const latest = useRef({ staged, onStage, found, scope, tabShown, walk, thread, draft, changeset, panel, siteQuery });
  latest.current = { staged, onStage, found, scope, tabShown, walk, thread, draft, changeset, panel, siteQuery };

  const show = useCallback((id: string, on: string | null, from: Scope) => {
    keepOpener();
    setDraft(null);
    setSelection(null);
    setThread({ id, on, from });
    setOpened((n) => n + 1);
  }, []);
  const choose = useCallback(
    (id: string) => {
      rowOf.current = null;
      const now = latest.current;
      show(id, now.staged?.id ?? null, now.tabShown && now.scope === "site" ? "site" : "page");
    },
    [show],
  );
  const goTo = useCallback(
    (to: Comment, from: Scope) => {
      const now = latest.current;
      // Here already: the page shows it, or the entry it is on is open.
      const here = now.found.includes(to.id) || (now.staged?.id === to.entry.id && (to.anchor.locale === null || now.staged.locale === null || to.anchor.locale === now.staged.locale));
      if (here && (now.onStage === null || now.onStage.mode === "browse" || !now.onStage.marks)) return show(to.id, now.staged?.id ?? null, from);
      const entry = here && now.staged ? now.staged.id : to.entry.id;
      show(to.id, entry, from);
      const locale = to.anchor.locale ?? now.staged?.locale ?? null;
      const layer = to.entry.changeset ?? now.changeset;
      void navigate({ to: "/entries/$id", params: { id: entry }, search: { ...(locale ? { locale } : {}), ...(layer ? { changeset: layer } : {}), mode: "browse" } });
    },
    [navigate, show],
  );
  const open = useCallback(
    (to: Comment) => {
      rowOf.current = to.id;
      goTo(to, latest.current.scope);
      // Over the page, the panel makes way for the thread.
      latest.current.panel.picked();
    },
    [goTo],
  );
  const close = useCallback(() => {
    setThread(null);
    setDraft(null);
    const row = rowOf.current;
    rowOf.current = null;
    const back = opener.current;
    opener.current = null;
    const active = document.activeElement;
    // Somewhere else by now: the focus stays there.
    if (active !== null && active !== document.body && active.closest("[data-comment-thread]") === null) return;
    // From the list over the page, back to the list.
    if (row !== null && !latest.current.tabShown) return latest.current.panel.show("comments", rowId(row));
    requestAnimationFrame(() => {
      const target = back?.isConnected && back.closest("[hidden], [inert]") === null ? back : row !== null ? (document.getElementById(rowId(row)) ?? document.getElementById("panel-tab-comments")) : document.querySelector<HTMLElement>(".preview-frame");
      (target ?? document.getElementById("main"))?.focus();
    });
  }, []);
  /** The list a thread is walked through, read on until `enough` says so or there is no more; null where that fails. */
  const readOn = useCallback(async (enough: (comments: readonly Comment[]) => boolean): Promise<readonly Comment[] | null> => {
    const { walk: now, staged: on, found: shown, siteQuery: query } = latest.current;
    let list = now.comments;
    let more = now.scope === "site" && query.hasNextPage;
    let still = 0;
    while (more && !enough(list)) {
      const before = list.length;
      // A read that is out already (a live refresh) is waited for, not broken off.
      const read = await query.fetchNextPage({ cancelRefetch: false });
      if (read.isError) return null;
      list = siteOrder(read.data?.pages.flatMap((page) => page.items) ?? [], on?.id ?? null, shown);
      more = read.hasNextPage;
      still = list.length <= before ? still + 1 : 0;
      if (still > 3) return null;
    }
    return list;
  }, []);
  const reading = useRef(false);
  /** Goes to what `pick` finds in the list, read as far as it needs; not if the person has left the thread meanwhile. */
  const goOn = useCallback(
    async (enough: (comments: readonly Comment[]) => boolean, pick: (comments: readonly Comment[]) => Comment | undefined) => {
      if (reading.current) return;
      const from = latest.current.thread;
      reading.current = true;
      const list = await readOn(enough).finally(() => (reading.current = false));
      if (from === null || latest.current.thread?.id !== from.id) return;
      if (list === null) return say(t("comments.notRead"));
      const next = pick(list);
      if (next) goTo(next, from.from);
      else close();
    },
    [goTo, readOn, say, t],
  );
  const step = useCallback(
    (by: 1 | -1) => {
      const { comments, at: now, scope: from } = latest.current.walk;
      const more = from === "site" && latest.current.siteQuery.hasNextPage;
      const to = now < 0 ? (by === 1 ? 0 : -1) : now + by;
      // Back from the first is the last, which is known once all are read.
      if (more && (to < 0 || to >= comments.length)) return void goOn((list) => to >= 0 && to < list.length, (list) => list[to] ?? (by === 1 ? list[0] : list.at(-1)));
      const next = comments[(to + comments.length) % comments.length];
      if (next) goTo(next, from);
    },
    [goOn, goTo],
  );
  // To another entry, or off the entries: its thread closes. What was typed is kept for the next time.
  useEffect(() => {
    setSelection(null);
    setFound([], []);
    const on = entryInPath(pathname);
    setThread((now) => (now !== null && now.on !== on ? null : now));
    setDraft((now) => (now !== null && now.entry !== on ? null : now));
  }, [pathname, setFound]);

  const begin = useCallback((from: CommentSelection | null) => {
    const on = from?.entry ?? latest.current.staged?.id ?? null;
    if (on === null) return;
    keepOpener();
    rowOf.current = null;
    setThread(null);
    setSelection(null);
    setDraft(from === null || from.entry === null ? { entry: on, locale: null, path: null, quote: null, before: "", after: "" } : { entry: on, locale: from.locale, path: from.path, quote: from.quote, before: from.before, after: from.after });
    setOpened((n) => n + 1);
  }, []);

  const wrote = useCallback(
    async (comment: Comment | null) => {
      if (comment !== null) queries.setQueryData(["comments", "one", comment.id, latest.current.changeset], comment);
      await queries.invalidateQueries({ queryKey: ["comments"] });
    },
    [queries],
  );
  const resolved = useCallback(
    (id: string) => {
      say(t("comments.resolved"));
      const { at: now } = latest.current.walk;
      if (latest.current.thread?.from !== "site" && rowOf.current === null && !latest.current.tabShown) return close();
      const without = (list: readonly Comment[]) => list.filter((c) => c.id !== id);
      const place = Math.max(now, 0);
      void goOn((list) => without(list).length > place, (list) => without(list)[place] ?? without(list)[0]);
    },
    [close, goOn, say, t],
  );
  const toggleTab = useCallback(() => {
    const { panel: now, tabShown: shown } = latest.current;
    if (shown) return now.close();
    now.show("comments");
  }, []);

  const makeWay = useCallback(() => latest.current.panel.picked(), []);

  const last = siteQuery.data?.pages.at(-1);
  const value: CommentsApi = {
    available,
    mayWrite,
    mayResolve,
    site: {
      comments: siteComments,
      total: last?.total ?? null,
      isPending: siteQuery.isPending,
      error: siteQuery.data === undefined ? siteQuery.error : null,
      more: siteQuery.hasNextPage ? () => void siteQuery.fetchNextPage() : null,
      isLoadingMore: siteQuery.isFetchingNextPage,
    },
    page: pageComments,
    markable,
    shows,
    pageError: pageQuery.data === undefined ? pageQuery.error : null,
    pagePending: entry !== null && pageQuery.isPending,
    staged,
    scope,
    setScope,
    listed,
    marks,
    setMarks,
    ticked,
    tick,
    picked,
    chosen,
    comment,
    gone,
    lost,
    walk,
    choose,
    open,
    step,
    close,
    draft,
    begin,
    typed,
    type,
    sending,
    refused,
    sends,
    sent,
    wrote,
    resolved,
    selection,
    setSelection,
    joined,
    setJoined,
    setFound,
    onStage,
    setOnStage,
    toggleTab,
    tabShown,
    makeWay,
    say,
    opened,
  };
  return (
    <CommentsContext.Provider value={value}>
      <CommentingContext.Provider value={chosen !== null || draft !== null}>{children}</CommentingContext.Provider>
      <Toast message={toast} onClose={() => setToast(null)} />
    </CommentsContext.Provider>
  );
}

/** A row of the list, for the focus to come back to. */
export const rowId = (comment: string) => `comment-row-${comment}`;

/** Writes about a comment: what the thread and the composer do, each read again wherever it shows. */
export function useCommentWrites() {
  const { api } = useApp();
  const comments = useContext(CommentsContext);
  const { changeset } = useWorkingIn();
  const wrote = comments?.wrote;
  // What becomes of a text is the write's own to follow: the thread it was written in may be closed by then.
  const { sends, sent } = comments ?? {};
  return {
    create: useMutation({
      mutationFn: ({ draft, body }: { draft: Draft; body: string }) => api.call("comments.create", { ...anchorOf(draft), body, ...(changeset ? { changeset } : {}) }),
      onMutate: ({ draft }) => sends?.(draftKey(draft)),
      onSuccess: (comment, { draft }) => {
        sent?.(draftKey(draft), null);
        return wrote?.(comment);
      },
      onError: (error, { draft }) => sent?.(draftKey(draft), error),
    }),
    reply: useMutation({
      mutationFn: (input: { comment: string; body: string }) => api.call("comments.reply", input),
      onMutate: ({ comment }) => sends?.(comment),
      onSuccess: (comment) => {
        sent?.(comment.id, null);
        return wrote?.(comment);
      },
      onError: (error, { comment }) => sent?.(comment, error),
    }),
    settle: useMutation({
      mutationFn: ({ comment, to }: { comment: string; to: "resolve" | "reopen" }) => api.call(to === "resolve" ? "comments.resolve" : "comments.reopen", { comment }),
      // Not waited for: the next thread opens at once.
      onSuccess: (comment) => void wrote?.(comment),
    }),
    remove: useMutation({ mutationFn: (input: { comment: string; reply?: string }) => api.call("comments.delete", input), onSuccess: (gone) => void wrote?.(null).then(() => gone) }),
  };
}
