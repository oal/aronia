// The `@` menu's state (docs/spec/13-admin.md#the--menu): searching the entries a field may link to, dismissing
// no-match menus, and the pending choice between picking an entry and inserting its link. The pending choice is one
// piece of state: the entry, the exact `@query` text it replaces, its mapped range, its refusal and its title-read
// abort. Escape, read-only, focus loss or another choice cancels it; its range never grows over text typed beside it;
// and it inserts nothing if the range no longer holds that exact `@query`.
import type { Editor, Range } from "@tiptap/core";
import { closeHistory } from "@tiptap/pm/history";
import type { Transaction } from "@tiptap/pm/state";
import { exitSuggestion, type SuggestionProps } from "@tiptap/suggestion";
import { useEffect, useRef, useState, type RefObject } from "react";
import type { AuthoringClient } from "@aronia-cms/client/authoring";
import { describeProblem } from "../../api.js";
import { SharedOnlyChip, sharedOnly, useAddToChangeset } from "../../components/sharedDraft.js";
import type { I18n } from "../../i18n/i18n.js";
import { typeLabel } from "../../model/form.js";
import type { FormContextValue } from "../context.js";
import { slashMove, type SlashItem } from "../slash.js";
import { RichIcon } from "./icons.js";
import { ENTRY_LINK, ENTRY_LINK_INSERT, entryLinkAttrs, entryLinkItemId, entryLinkLabel, entryLinkPrefixAllowed, entryLinkQueryAllowed, entryLinkText, EXTERNAL_CHANGE, searchEntryLinks, TITLE_READ_TIMEOUT_MS, type EntryLink } from "./entryLinks.js";

/** An entry the `@` menu offers, and what choosing it does where the `@` and its query were typed. */
export type EntryLinkEntry = SlashItem & { entry: EntryLink; query: string; run: (editor: Editor, range: Range) => void };

/** The `@` menu while it is open: its entries, or why there are none yet. */
export interface EntryLinkState {
  query: string;
  items: EntryLinkEntry[];
  active: number;
  rect: DOMRect | null;
  loading: boolean;
  error: string | null;
  choose: (item: EntryLinkEntry) => void;
}

/** The one piece of state from the choice of an entry until its link is inserted or the choice is canceled. */
export interface PendingChoice {
  token: number;
  entry: EntryLink;
  /** The exact text it replaces in the document: `@` and the query as chosen. */
  source: string;
  /** The query after `@`, as chosen: a new query clears a refusal. */
  query: string;
  /** The range of `source`, mapped while the choice waits (its end with association -1). */
  range: { from: number; to: number };
  /** Why the changeset didn't take it; shown while that @ and query are still there. */
  refusal: string | null;
  cleanup: () => void;
  abort: (() => void) | null;
}

/** What the TiPTap `Suggestion` calls for the `@` menu. */
export interface EntryLinkApi {
  items: (query: string, signal: AbortSignal) => Promise<EntryLinkEntry[]>;
  allow: (args: { editor: Editor }) => boolean;
  shouldShow: (args: { query: string; range: Range; transaction: Transaction }) => boolean;
  onStart: (props: SuggestionProps<EntryLinkEntry, EntryLinkEntry>) => void;
  onUpdate: (props: SuggestionProps<EntryLinkEntry, EntryLinkEntry>) => void;
  onExit: () => void;
  onKeyDown: (event: KeyboardEvent) => boolean;
}

/** One entry as an item of the `@` menu: its title, its type and its address, so same-named entries are told apart. */
function entryLinkItem(
  entry: EntryLink,
  ctx: FormContextValue,
  t: I18n["t"],
  group: string,
  query: string,
  run: (editor: Editor, range: Range, entry: EntryLink, query: string) => void,
): EntryLinkEntry {
  const onlyShared = sharedOnly(entry, ctx.changeset);
  return {
    id: entryLinkItemId(entry.id),
    group,
    icon: <RichIcon name="link" />,
    label: entryLinkLabel(entry, t("entry.untitled")),
    // Type and address on the line under the title, so two same-named entries are told apart and a long path wraps.
    hint: entry.url ? `${typeLabel(ctx.model, entry.type)} · ${entry.url}` : typeLabel(ctx.model, entry.type),
    badge: onlyShared ? (
      <>
        <SharedOnlyChip />
        <span className="muted">{t("shared.addThenChoose")}</span>
      </>
    ) : null,
    to: null,
    keywords: `${entry.type.toLowerCase()} ${entry.url ?? ""}`,
    entry,
    query,
    run: (editor, range) => run(editor, range, entry, query),
  };
}

export function useEntryLinkMenu({
  editorRef,
  api,
  ctx,
  i18n,
  targets,
  allowsLinks,
}: {
  editorRef: RefObject<Editor | null>;
  api: AuthoringClient;
  ctx: FormContextValue;
  i18n: I18n;
  targets: readonly string[];
  allowsLinks: boolean;
}): {
  menu: EntryLinkState | null;
  pending: PendingChoice | null;
  api: RefObject<EntryLinkApi>;
  setActive: (active: number) => void;
  cancel: () => void;
} {
  const { t } = i18n;
  // Adding a shared-draft-only entry to the working changeset before the link is written (the picker's own hook).
  const adding = useAddToChangeset(ctx.changeset);
  const addingRef = useRef(adding);
  addingRef.current = adding;
  const [menu, setMenu] = useState<EntryLinkState | null>(null);
  const menuRef = useRef<EntryLinkState | null>(null);
  menuRef.current = menu;
  const [pending, setPending] = useState<PendingChoice | null>(null);
  const pendingRef = useRef<PendingChoice | null>(null);
  const pendingSeq = useRef(0);
  const failure = useRef<{ query: string; message: string } | null>(null);
  const emptyQuery = useRef<string | null>(null);
  const said = useRef<{ loading: boolean; key: string }>({ loading: false, key: "" });
  const openFrom = useRef<number | null>(null);

  const cancelPending = () => {
    const current = pendingRef.current;
    if (current === null) return;
    pendingRef.current = null;
    current.cleanup();
    current.abort?.();
    setPending(null);
  };

  // The title of the entry in the form's locale, read when choosing; after a short wait the listed title stands.
  const readTitle = async (entry: EntryLink, choice: PendingChoice): Promise<string | null> => {
    if (ctx.model.types.get(entry.type)?.localized !== true) return null;
    const controller = new AbortController();
    let timer: ReturnType<typeof setTimeout> | undefined;
    let canceled: ((value: null) => void) | null = null;
    const canceledPromise = new Promise<null>((resolve) => {
      canceled = resolve;
    });
    const abort = () => {
      if (timer !== undefined) clearTimeout(timer);
      controller.abort();
      canceled?.(null);
    };
    choice.abort = abort;
    try {
      const timeout = new Promise<null>((resolve) => {
        timer = setTimeout(() => {
          controller.abort();
          resolve(null);
        }, TITLE_READ_TIMEOUT_MS);
      });
      const read = api
        .call(
          "entries.get",
          {
            entry: entry.id,
            ...(ctx.locale ? { locale: ctx.locale } : {}),
            ...(ctx.changeset ? { changeset: ctx.changeset } : {}),
          },
          { signal: controller.signal },
        )
        .then((answer) => (typeof answer.sys.title === "string" && answer.sys.title.trim().length > 0 ? answer.sys.title : null));
      return await Promise.race([read, timeout, canceledPromise]);
    } catch {
      return null;
    } finally {
      if (timer !== undefined) clearTimeout(timer);
      if (choice.abort === abort) choice.abort = null;
    }
  };

  const chooseEntry = async (editor: Editor, range: Range, entry: EntryLink, query: string): Promise<void> => {
    if (!editor.isEditable || editor.isDestroyed) return;
    // Another choice cancels the one that came before it.
    if (pendingRef.current !== null) cancelPending();
    const source = editor.state.doc.textBetween(range.from, range.to, "\n", "\ufffc");
    const token = ++pendingSeq.current;
    const choice: PendingChoice = {
      token,
      entry,
      source,
      query,
      range: { from: range.from, to: range.to },
      refusal: null,
      cleanup: () => {},
      abort: null,
    };
    const onTransaction = ({ transaction }: { transaction: Transaction }) => {
      if (!transaction.docChanged || pendingRef.current?.token !== token) return;
      const current = pendingRef.current;
      current.range = { from: transaction.mapping.map(current.range.from), to: transaction.mapping.map(current.range.to, -1) };
    };
    editor.on("transaction", onTransaction);
    choice.cleanup = () => editor.off("transaction", onTransaction);
    pendingRef.current = choice;
    setPending(choice);
    if (sharedOnly(entry, ctx.changeset)) {
      const added = await addingRef.current.add(entry.id);
      if (pendingRef.current?.token !== token) return;
      // The refusal comes from adding.error below; without the add there is no link.
      if (!added) return;
    }
    if (pendingRef.current?.token !== token) return;
    if (!editor.isEditable || editor.isDestroyed) {
      cancelPending();
      return;
    }
    let title = entry.title;
    if (ctx.model.types.get(entry.type)?.localized === true) {
      const localized = await readTitle(entry, choice);
      if (pendingRef.current?.token !== token) return;
      if (localized !== null) title = localized;
    }
    if (!editor.isEditable || editor.isDestroyed) {
      cancelPending();
      return;
    }
    const current = pendingRef.current;
    if (current === null || current.token !== token) return;
    const inDoc = current.range.from >= 0 && current.range.to <= editor.state.doc.content.size && current.range.from <= current.range.to;
    const nowText = inDoc ? editor.state.doc.textBetween(current.range.from, current.range.to, "\n", "\ufffc") : null;
    if (nowText !== source) {
      cancelPending();
      // The list still open is the old query's, and so is its range: Enter there would overwrite what is written now.
      exitSuggestion(editor.view, ENTRY_LINK);
      ctx.announce(t("at.notInserted"));
      return;
    }
    const text = entryLinkText(title, query, entry.url);
    if (text === null) {
      cancelPending();
      return;
    }
    const attrs = entryLinkAttrs(entry, title);
    const atNode = editor.state.doc.nodeAt(current.range.from);
    const inherited = (atNode?.marks ?? editor.state.doc.resolve(current.range.from).marks())
      .filter((m) => m.type.name !== "link")
      .map((m) => ({ type: m.type.name, attrs: m.attrs }));
    const chain = editor.chain();
    // Never steal the focus if the person moved it elsewhere.
    if (editor.view.hasFocus()) chain.focus();
    chain
      .command(({ tr }) => {
        closeHistory(tr);
        tr.setMeta(ENTRY_LINK_INSERT, true);
        return true;
      })
      // updateSelection: false keeps the person's caret where they left it; untouched, it maps to after the link.
      .insertContentAt(current.range, { type: "text", text, marks: [...inherited, { type: "link", attrs }] }, { updateSelection: false })
      .run();
    cancelPending();
    ctx.titles.remember(entry.id, { title, type: entry.type, url: entry.url });
    ctx.announce(t("rt.link.applied"));
  };

  // A refusal from useAddToChangeset belongs to the pending choice that asked for it.
  useEffect(() => {
    if (adding.error === null) return;
    const current = pendingRef.current;
    if (current === null || current.entry.id !== adding.error.entry || current.refusal !== null) return;
    const message = describeProblem(adding.error.error, i18n).message;
    current.refusal = message;
    setPending({ ...current });
    ctx.announce(message);
    // The refusal is for this render's language and parser.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [adding.error]);

  const apiRef = useRef<EntryLinkApi>({
    items: async () => [],
    allow: () => false,
    shouldShow: () => false,
    onStart: () => {},
    onUpdate: () => {},
    onExit: () => {},
    onKeyDown: () => false,
  });
  apiRef.current = {
    items: async (query, signal) => {
      if (pendingRef.current !== null) return [];
      const previousEmpty = emptyQuery.current;
      if (previousEmpty !== null && query.startsWith(previousEmpty) && query.length > previousEmpty.length) return [];
      try {
        const entries = await searchEntryLinks(api, { types: targets, site: ctx.site, changeset: ctx.changeset }, query, signal);
        if (signal.aborted) return [];
        failure.current = null;
        const typed = query.trim();
        const offered = entries.filter((entry) => entryLinkText(entry.title, typed, entry.url) !== null);
        emptyQuery.current = typed.length > 0 && offered.length === 0 ? query : null;
        return offered.map((entry) => entryLinkItem(entry, ctx, t, t("at.group"), query, chooseEntry));
      } catch (error) {
        if (signal.aborted) return [];
        failure.current = { query, message: describeProblem(error, i18n).message };
        emptyQuery.current = null;
        return [];
      }
    },
    allow: ({ editor }) => allowsLinks && editor.isEditable,
    shouldShow: ({ query, range, transaction }) => {
      if (!entryLinkQueryAllowed(query)) return false;
      // Never on the menu's own insertion (a title like "Dinner @ Oslo"), a paste, or an external change.
      if (transaction.getMeta(ENTRY_LINK_INSERT) || transaction.getMeta(EXTERNAL_CHANGE) || transaction.getMeta("paste") || transaction.getMeta("uiEvent") === "paste") return false;
      // Opens on a typed change only: never on a caret moved into old text.
      if (openFrom.current !== range.from && !transaction.docChanged) return false;
      if (!entryLinkPrefixAllowed(transaction.doc, range.from)) return false;
      // Nowhere links aren't allowed: code blocks and inline code (checked on the text as it is being written).
      if (transaction.doc.resolve(range.from).parent.type.spec.code) return false;
      const typed = transaction.doc.nodeAt(range.from);
      if (typed !== null && typed.marks.some((m) => m.type.name === "code")) return false;
      return true;
    },
    onStart: (props) => {
      // A new `@` starts with no old refusal or stale pending choice.
      cancelPending();
      openFrom.current = props.range.from;
      failure.current = null;
      emptyQuery.current = null;
      said.current = { loading: false, key: "" };
      apiRef.current.onUpdate(props);
    },
    onUpdate: (props) => {
      const current = pendingRef.current;
      if (current !== null) {
        // A refusal belongs to its @ and query: a new query clears it.
        if (current.refusal !== null && props.query !== current.query) cancelPending();
        else return;
      }
      const empty = emptyQuery.current;
      // Nothing matched what was typed, and the person went on writing: dismiss this @ for good, as Escape does.
      if (empty !== null && props.query.startsWith(empty) && props.query.length > empty.length) {
        const ed = editorRef.current;
        if (ed !== null && !ed.isDestroyed) exitSuggestion(ed.view, ENTRY_LINK);
        return;
      }
      const failed = failure.current !== null && failure.current.query === props.query ? failure.current.message : null;
      const loading = props.loading && failed === null;
      setMenu((was) => ({
        query: props.query,
        items: props.items,
        active: was && was.query === props.query ? Math.min(was.active, Math.max(0, props.items.length - 1)) : 0,
        rect: props.clientRect?.() ?? null,
        loading,
        error: failed,
        choose: (item) => props.command(item),
      }));
      const say = (key: string, message: string, loadingNow = false) => {
        if (said.current.key === key) return;
        said.current = { loading: loadingNow, key };
        ctx.announce(message);
      };
      if (loading) {
        if (!said.current.loading) say(`loading:${props.query}`, t("at.searching"), true);
      } else if (failed !== null) {
        say(`error:${props.query}:${failed}`, failed);
      } else if (props.items.length === 0) {
        say(`none:${props.query}`, t("at.none"));
      } else {
        say(`found:${props.query}:${props.items.length}`, t("slash.opened", { count: props.items.length }));
      }
    },
    onExit: () => {
      if (pendingRef.current !== null && pendingRef.current.refusal !== null) cancelPending();
      failure.current = null;
      said.current = { loading: false, key: "" };
      openFrom.current = null;
      setMenu(null);
    },
    onKeyDown: (event) => {
      if (event.key === "Escape") {
        const had = menuRef.current !== null || pendingRef.current !== null;
        cancelPending();
        return had;
      }
      const s = menuRef.current;
      if (s === null) return false;
      const current = pendingRef.current;
      if (event.key === "Enter" && (s.loading || (current !== null && current.refusal === null))) return true;
      const moved = event.key === "ArrowDown" || event.key === "ArrowUp" ? slashMove(event.key, s.active, s.items.length) : null;
      if (moved !== null) {
        setMenu({ ...s, active: moved });
        return true;
      }
      if (event.key === "Enter" || event.key === "Tab") {
        if (s.loading || s.error !== null || current !== null) return false;
        const item = s.items[s.active];
        if (!item) return false;
        s.choose(item);
        return true;
      }
      return false;
    },
  };

  return {
    menu,
    pending,
    api: apiRef,
    setActive: (active) => {
      if (menuRef.current !== null) setMenu({ ...menuRef.current, active });
    },
    cancel: cancelPending,
  };
}
