// What the frame's Comments tab, the bar's button and the thread over the page share (docs/spec/15-comments.md#in-the-admin): the
// comments of the chosen site and of the page on the stage, which are ticked, the thread that is open and the list previous and
// next go through, and the comment being written. It stands above the page, so a thread stays open from one entry to the next.
import { useInfiniteQuery, useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { useNavigate, useRouterState } from "@tanstack/react-router";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { createContext, useCallback, useContext, useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { mayRun, useAccess, useApp, useSite, useWorkingIn } from "../app.js";
import { ShellContext, type Staged } from "../components/frame.js";
import { Toast, type ToastMessage } from "../components/Toast.js";
import type { CommentSelection } from "../editor/preview/link.js";
import { entryInPath, type EditorMode } from "../editor/search.js";
import { useI18n } from "../i18n/i18n.js";
import { anchorOf, inPageOrder, mayBeFixed, onPage, PAGE, readMarks, startsTicked, writeMarks, type Comment, type Draft } from "./model.js";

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
  /** The site's open comments, as far as they are read. */
  site: { comments: readonly Comment[]; total: number | null; isPending: boolean; error: unknown; more: (() => void) | null; isLoadingMore: boolean };
  /** The page's, in its order; empty without an entry on the stage. */
  page: readonly Comment[];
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
  /** The chosen comment as it is now, resolved or not; null until it is read. */
  comment: Comment | null;
  /** What previous and next go through, and where the chosen one is in it. */
  walk: { scope: Scope; comments: readonly Comment[]; at: number };
  /** Opens the thread of a comment the page shows, in place. */
  choose: (id: string) => void;
  /** Opens a comment's page, with its thread. */
  open: (comment: Comment) => void;
  step: (by: 1 | -1) => void;
  close: () => void;
  draft: Draft | null;
  /** Starts a comment on what is selected, or without it on the page's entry. */
  begin: (selection: CommentSelection | null) => void;
  /** What is typed in the new comment, or in a thread's reply: kept until it is sent. */
  typed: (id: string) => string;
  type: (id: string, text: string) => void;
  /** After a comment was written, answered, resolved…: everything that shows it is read again. */
  wrote: (comment: Comment | null) => Promise<void>;
  /** The comment was resolved: on to the next in the list, or closed. */
  resolved: (id: string) => void;
  selection: CommentSelection | null;
  setSelection: (selection: CommentSelection | null) => void;
  /** "Edit this" shows beside the selection and has Comment in it. */
  joined: boolean;
  setJoined: (joined: boolean) => void;
  setFound: (found: readonly string[]) => void;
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

const NONE: readonly Comment[] = [];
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

  const siteQuery = useInfiniteQuery({
    queryKey: ["comments", "site", site, changeset],
    enabled: available,
    initialPageParam: null as string | null,
    queryFn: ({ pageParam }) => api.call("comments.list", { limit: PAGE, ...(site ? { site } : {}), ...layer, ...(pageParam ? { cursor: pageParam } : {}) }),
    getNextPageParam: (last) => last.next,
    retry: false,
  });
  const entry = staged?.id ?? null;
  const entryQuery = useQuery({
    queryKey: ["comments", "entry", entry, changeset],
    enabled: available && entry !== null,
    // All of them: the page marks each, and an entry has at most two pages of open ones.
    queryFn: async () => {
      const items: Comment[] = [];
      let cursor: string | null = null;
      do {
        const page: AuthoringResult<"comments.list"> = await api.call("comments.list", { entry: entry!, limit: PAGE, ...layer, ...(cursor ? { cursor } : {}) });
        items.push(...page.items);
        cursor = page.next;
      } while (cursor !== null);
      return items;
    },
    retry: false,
  });

  const [found, setFoundState] = useState<readonly string[]>([]);
  const setFound = useCallback((next: readonly string[]) => setFoundState((now) => (sameFound(now, next) ? now : next)), []);
  const siteRead = useMemo(() => siteQuery.data?.pages.flatMap((page) => page.items) ?? NONE, [siteQuery.data]);
  // The open page's comments stand in its order; the others' as they were written.
  const siteComments = useMemo(() => {
    const at = siteRead.findIndex((c) => c.entry.id === entry);
    if (at < 0) return siteRead;
    const own = siteRead.filter((c) => c.entry.id === entry);
    const rest = siteRead.filter((c) => c.entry.id !== entry);
    const before = siteRead.slice(0, at).filter((c) => c.entry.id !== entry).length;
    return [...rest.slice(0, before), ...inPageOrder(own, found), ...rest.slice(before)];
  }, [siteRead, entry, found]);
  const locale = staged?.locale ?? null;
  const pageComments = useMemo(() => (entry === null ? NONE : onPage(entryQuery.data ?? NONE, siteRead, entry, locale, found)), [entry, entryQuery.data, siteRead, locale, found]);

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
  const comment = chosen === null ? null : (known ?? one.data ?? null);
  const walked = thread?.from === "site" ? siteComments : pageComments;
  const at = walked.findIndex((c) => c.id === chosen);
  const walk = useMemo(() => ({ scope: thread?.from ?? ("page" as const), comments: walked, at }), [thread?.from, walked, at]);

  const tabShown = panel.shown === "comments";
  const [selection, setSelection] = useState<CommentSelection | null>(null);
  const [joined, setJoined] = useState(false);
  const [onStage, setOnStage] = useState<OnStage | null>(null);
  const [toast, setToast] = useState<ToastMessage | null>(null);
  const say = useCallback((text: string) => setToast((now) => ({ id: (now?.id ?? 0) + 1, text })), []);

  const [texts, setTexts] = useState<ReadonlyMap<string, string>>(() => new Map());
  const typed = useCallback((id: string) => texts.get(id) ?? "", [texts]);
  const type = useCallback(
    (id: string, text: string) =>
      setTexts((now) => {
        const next = new Map(now);
        if (text === "") next.delete(id);
        else next.set(id, text);
        return next;
      }),
    [],
  );

  const keepOpener = () => {
    const active = document.activeElement;
    // Gone through with previous and next: what opened the first one.
    if (active instanceof HTMLElement && active !== document.body && active.closest("[data-comment-thread]") === null) opener.current = active;
  };
  const latest = useRef({ staged, onStage, found, scope, tabShown, walk, thread, changeset, panel });
  latest.current = { staged, onStage, found, scope, tabShown, walk, thread, changeset, panel };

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
  const step = useCallback(
    (by: 1 | -1) => {
      const { comments, at: now, scope: from } = latest.current.walk;
      const next = comments[(now + by + comments.length) % comments.length];
      if (next) goTo(next, from);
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
  // To another entry, or off the entries: its thread closes. What was typed is kept for the next time.
  useEffect(() => {
    setSelection(null);
    setFoundState([]);
    const on = entryInPath(pathname);
    setThread((now) => (now !== null && now.on !== on ? null : now));
    setDraft((now) => (now !== null && now.entry !== on ? null : now));
  }, [pathname]);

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
      const { comments, at: now, scope: from } = latest.current.walk;
      const rest = comments.filter((c) => c.id !== id);
      const next = latest.current.thread?.from === "site" || rowOf.current !== null || latest.current.tabShown ? (rest[now] ?? rest[0]) : undefined;
      if (next) goTo(next, from);
      else close();
    },
    [close, goTo, say, t],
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
      total: last === undefined ? null : siteQuery.hasNextPage ? last.total : siteComments.filter(mayBeFixed).length,
      isPending: siteQuery.isPending,
      error: siteQuery.data === undefined ? siteQuery.error : null,
      more: siteQuery.hasNextPage ? () => void siteQuery.fetchNextPage() : null,
      isLoadingMore: siteQuery.isFetchingNextPage,
    },
    page: pageComments,
    pageError: entryQuery.data === undefined ? entryQuery.error : null,
    pagePending: entry !== null && entryQuery.isPending,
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
    walk,
    choose,
    open,
    step,
    close,
    draft,
    begin,
    typed,
    type,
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
      {children}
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
  return {
    create: useMutation({
      mutationFn: ({ draft, body }: { draft: Draft; body: string }) => api.call("comments.create", { ...anchorOf(draft), body, ...(changeset ? { changeset } : {}) }),
      onSuccess: (comment) => wrote?.(comment),
    }),
    reply: useMutation({ mutationFn: (input: { comment: string; body: string }) => api.call("comments.reply", input), onSuccess: (comment) => wrote?.(comment) }),
    settle: useMutation({
      mutationFn: ({ comment, to }: { comment: string; to: "resolve" | "reopen" }) => api.call(to === "resolve" ? "comments.resolve" : "comments.reopen", { comment }),
      // Not waited for: the next thread opens at once.
      onSuccess: (comment) => void wrote?.(comment),
    }),
    remove: useMutation({ mutationFn: (input: { comment: string; reply?: string }) => api.call("comments.delete", input), onSuccess: (gone) => void wrote?.(null).then(() => gone) }),
  };
}
