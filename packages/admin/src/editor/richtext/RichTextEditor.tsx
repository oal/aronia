// The rich-text field editor (docs/spec/13-admin.md#rich-text): TipTap on ProseMirror over Aronia' document format
// (schema.ts, convert.ts), loaded as its own chunk when a form shows a rich-text field (lazy.tsx). The `/` menu inserts
// blocks and components and the `@` menu links an entry (the same listbox, docs/spec/13-admin.md#the--menu). The field
// is written whole: every change the person makes is the field's new value, set through the form's edit buffer like any
// field (sent about a second later, at once on blur), and the core decides (node limit, nesting, allowed nodes and
// marks, links): a refusal shows on the field and the text stays as typed, held. A value from outside (a conflict's
// "take theirs", a restore, another person's save taken in) replaces the editor's content without an undo step; the
// editor's own value coming back (normalised by the core, or with a link's title read) leaves the text and the cursor
// alone.
import { Extension, type Editor, type Range } from "@tiptap/core";
import { closeHistory } from "@tiptap/pm/history";
import { Slice } from "@tiptap/pm/model";
import { NodeSelection, Plugin, PluginKey, Selection, TextSelection, type Transaction } from "@tiptap/pm/state";
import { exitSuggestion, Suggestion, type SuggestionProps } from "@tiptap/suggestion";
import { EditorContent, ReactNodeViewRenderer, useEditor, useEditorState } from "@tiptap/react";
import { useEffect, useId, useMemo, useRef, useState } from "react";
import type { JsonValue } from "@aronia-cms/client";
import { useApp } from "../../app.js";
import { describeProblem } from "../../api.js";
import { SharedOnlyChip, sharedOnly, useAddToChangeset } from "../../components/sharedDraft.js";
import { useI18n, type I18n } from "../../i18n/i18n.js";
import { canonical } from "../../model/diff.js";
import { typeLabel, type FormModel } from "../../model/form.js";
import { identityOf } from "../../model/patch.js";
import { useForm } from "../context.js";
import { defaultsOf, newItemKey } from "../lists.js";
import type { FieldEditorProps } from "../registry.js";
import { componentKeys, fixPastedComponents, insertComponent, moveComponent } from "./commands.js";
import { ComponentView, RichTextFieldContext } from "./ComponentView.js";
import { useEntryTitle } from "../entryTitle.js";
import { fromEditorNode, hasStructure, identityKey, looksLikeMarkdown, markdownToDoc, reduce, toEditorJson, type ComponentShape } from "./convert.js";
import { entryLinkAttrs, entryLinkItemId, entryLinkLabel, entryLinkPrefixAllowed, entryLinkQueryAllowed, entryLinkText, ENTRY_LINK_PREFIXES, searchEntryLinks, type EntryLink } from "./entryLinks.js";
import { RichIcon } from "./icons.js";
import { LinkDialog, linkName, type LinkAttrs } from "./LinkDialog.js";
import { allowedOf, richTextExtensions, type ComponentAttrs } from "./schema.js";
import { Toolbar } from "./Toolbar.js";
import { useElsewhere, type Elsewhere } from "../elsewhere.js";
import { filterSlash, SlashMenu, slashMove, slashOptionId, type SlashItem } from "../slash.js";
import { markdownHint, textSlashItems } from "./slashItems.js";
import { PLACE_BACK_EVENT } from "./events.js";

/** The `/` menu's plugin (one key: each editor has its own state under it). */
const SLASH = new PluginKey("aroniaSlash");

/** The `@` menu's plugin. */
const ENTRY_LINK = new PluginKey("aroniaEntryLink");


/** An item of the `/` menu in rich text: what choosing it does where the `/` was typed. */
type SlashEntry = SlashItem & { run: (editor: Editor, range: Range) => void };

/** The menu while it is open: what it shows, which item is active and where the caret is. */
interface SlashState {
  query: string;
  items: SlashEntry[];
  active: number;
  rect: DOMRect | null;
  choose: (item: SlashEntry) => void;
}

/** An entry the `@` menu offers, and what choosing it does where the `@` and its query were typed. */
type EntryLinkEntry = SlashItem & { entry: EntryLink; query: string; run: (editor: Editor, range: Range) => void };

/** The `@` menu while it is open: its entries, or why there are none yet. */
interface EntryLinkState {
  query: string;
  items: EntryLinkEntry[];
  active: number;
  rect: DOMRect | null;
  loading: boolean;
  error: string | null;
  choose: (item: EntryLinkEntry) => void;
}

/** One entry as an item of the `@` menu: its title, its type and its address, so same-named entries are told apart. */
function entryLinkItem(
  entry: EntryLink,
  model: FormModel,
  t: I18n["t"],
  group: string,
  changeset: string | null,
  query: string,
  run: (editor: Editor, range: Range, entry: EntryLink, query: string) => void,
): EntryLinkEntry {
  const onlyShared = sharedOnly(entry, changeset);
  return {
    id: entryLinkItemId(entry.id),
    group,
    icon: <RichIcon name="link" />,
    label: entryLinkLabel(entry, t("entry.untitled")),
    // Type and address on the line under the title, so two same-named entries are told apart and a long path wraps.
    hint: entry.url ? `${typeLabel(model, entry.type)} · ${entry.url}` : typeLabel(model, entry.type),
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

/** Where the caret is in a rich-text editor, to put it back exactly there (a ProseMirror bookmark). */
export function caretKeeper(editor: Editor): () => void {
  const bookmark = editor.state.selection.getBookmark();
  return () => {
    if (editor.isDestroyed) return;
    let selection: Selection;
    try {
      selection = bookmark.resolve(editor.state.doc);
    } catch {
      selection = Selection.atEnd(editor.state.doc);
    }
    editor.view.dispatch(editor.state.tr.setSelection(selection).scrollIntoView());
    editor.view.focus();
  };
}

/** The `/` menu's items: the field's own blocks, then (in write mode) the entry's other places. */
function slashEntries(own: readonly SlashEntry[], elsewhere: Elsewhere | null, path: string): SlashEntry[] {
  if (!elsewhere) return [...own];
  return [
    ...own,
    ...elsewhere.items(path).map(
      (item): SlashEntry => ({
        ...item,
        group: elsewhere.heading,
        run: (editor, range) => {
          editor.chain().focus().deleteRange(range).run();
          elsewhere.go(item, { path, restore: caretKeeper(editor) });
        },
      }),
    ),
  ];
}

/** A transaction that puts a value from outside into the editor (not the person's edit: not written back, not undone). */
const EXTERNAL = "aroniaExternal";

/**
 * Which events a component's node view keeps from the editor: everything in its form (inputs, pickers, a rich-text
 * field of its own) and its buttons. A drag from its handle (or its header) is the editor's: ProseMirror moves the node
 * (the drop keeps its key, `fixPastedComponents`); a click elsewhere on it selects it in the text.
 */
function stopEvent({ event }: { event: Event }): boolean {
  const target = event.target;
  if (!(target instanceof Element)) return false;
  if (target.closest("[data-rt-form]")) return true;
  if (target.closest("[data-drag-handle]")) return event.type === "mousedown";
  if (event.type.startsWith("drag") || event.type === "drop") return false;
  return target.closest("button, input, select, textarea, a") !== null;
}

export default function RichTextEditor(p: FieldEditorProps) {
  const i18n = useI18n();
  const { t } = i18n;
  const ctx = useForm();
  const { api } = useApp();
  // Adding a shared-draft-only entry to the working changeset before the link is written (the picker's own hook).
  const adding = useAddToChangeset(ctx.changeset);
  const addingRef = useRef(adding);
  addingRef.current = adding;
  const editorRef = useRef<Editor | null>(null);
  const allowKey = `${canonical((p.field.allow as unknown as JsonValue) ?? null)}|${p.field.components.join(",")}`;
  const allowed = useMemo(() => allowedOf(p.field.allow, p.field.components), [allowKey]);
  // The entry types an internal link may point at: those with an address (the link dialog's picker and `@` use these).
  const targets = useMemo(() => [...ctx.model.types.values()].filter((ty) => ty.hasRoute).map((ty) => ty.key), [ctx.model]);
  const toolbarRef = useRef<HTMLDivElement>(null);
  const [link, setLink] = useState<{ open: boolean; current: LinkAttrs | null; needsText: boolean }>({ open: false, current: null, needsText: false });
  // The latest props and handlers, read by the editor's callbacks (made once per editor).
  const latest = useRef({ p, ctx, allowed });
  latest.current = { p, ctx, allowed };
  const lastOut = useRef<JsonValue | undefined>(undefined);
  const openLinkRef = useRef<() => void>(() => {});
  const elsewhere = useElsewhere();
  const menuId = `${useId().replace(/:/g, "")}-slash`;
  const entryMenuId = `${useId().replace(/:/g, "")}-entry-link`;
  const hintId = `${p.id}-markdown`;
  // The `/` menu: its state, and what the editor's plugin calls (made once per editor, reading the latest).
  const [slash, setSlash] = useState<SlashState | null>(null);
  const slashRef = useRef<SlashState | null>(null);
  slashRef.current = slash;
  // The `@` menu: its state, the search's failure and last empty query, and what the plugin calls.
  const [entryMenu, setEntryMenu] = useState<EntryLinkState | null>(null);
  const entryMenuRef = useRef<EntryLinkState | null>(null);
  entryMenuRef.current = entryMenu;
  const entryFailure = useRef<{ query: string; message: string } | null>(null);
  const entryEmptyQuery = useRef<string | null>(null);
  const entrySaid = useRef<{ loading: boolean; key: string }>({ loading: false, key: "" });
  const entryOpenFrom = useRef<number | null>(null);
  const insertRef = useRef<(type: string) => void>(() => {});
  const slashApi = useRef({
    items: (_query: string): SlashEntry[] => [],
    show: (_props: SuggestionProps<SlashEntry, SlashEntry>) => {},
    hide: () => {},
    key: (_event: KeyboardEvent): boolean => false,
  });
  slashApi.current = {
    items: (query) => {
      const own = textSlashItems(allowed, ctx.model, i18n, (type) => insertRef.current(type)).map((item): SlashEntry => ({ ...item, run: item.apply }));
      return filterSlash(slashEntries(own, elsewhere, p.path), query);
    },
    show: (props) => {
      setSlash((was) => ({
        query: props.query,
        items: props.items,
        active: was && was.query === props.query ? Math.min(was.active, Math.max(0, props.items.length - 1)) : 0,
        rect: props.clientRect?.() ?? null,
        choose: (item) => props.command(item),
      }));
      if (!slashRef.current) ctx.announce(t("slash.opened", { count: props.items.length }));
    },
    hide: () => setSlash(null),
    key: (event) => {
      const s = slashRef.current;
      if (!s) return false;
      if (event.key === "Escape") return true;
      const moved = event.key === "ArrowDown" || event.key === "ArrowUp" ? slashMove(event.key, s.active, s.items.length) : null;
      if (moved !== null) {
        setSlash({ ...s, active: moved });
        return true;
      }
      if (event.key === "Enter" || event.key === "Tab") {
        const item = s.items[s.active];
        if (!item) return false;
        s.choose(item);
        return true;
      }
      return false;
    },
  };

  /**
   * Puts a link to an entry where `@` and its query were: the entry's title in the form's locale (else the listed
   * one, else the query, else its address) as the link's text, keeping the marks at `@` (bold stays bold). A
   * shared-draft-only entry is added to the working changeset first, and the range is mapped while that waits.
   */
  const insertEntryLink = async (editor: Editor, range: Range, entry: EntryLink, query: string) => {
    if (!editor.isEditable || editor.isDestroyed) return;
    let mapped = { from: range.from, to: range.to };
    const onTransaction = ({ transaction }: { transaction: Transaction }) => {
      if (!transaction.docChanged) return;
      mapped = { from: transaction.mapping.map(mapped.from), to: transaction.mapping.map(mapped.to) };
    };
    editor.on("transaction", onTransaction);
    try {
      if (sharedOnly(entry, ctx.changeset)) {
        const added = await addingRef.current.add(entry.id);
        if (!added) return;
      }
      if (!editor.isEditable || editor.isDestroyed) return;
      let title = entry.title;
      if (ctx.model.types.get(entry.type)?.localized === true) {
        try {
          const read = await api.call("entries.get", {
            entry: entry.id,
            ...(ctx.locale ? { locale: ctx.locale } : {}),
            ...(ctx.changeset ? { changeset: ctx.changeset } : {}),
          });
          if (typeof read.sys.title === "string" && read.sys.title.trim().length > 0) title = read.sys.title;
        } catch {
          // The title listed by the search stands when the entry can't be read now.
        }
      }
      if (!editor.isEditable || editor.isDestroyed) return;
      const text = entryLinkText(title, query, entry.url);
      if (text === null) return;
      const attrs = entryLinkAttrs(entry, title);
      const atNode = editor.state.doc.nodeAt(mapped.from);
      const inherited = (atNode?.marks ?? editor.state.doc.resolve(mapped.from).marks())
        .filter((m) => m.type.name !== "link")
        .map((m) => ({ type: m.type.name, attrs: m.attrs }));
      editor
        .chain()
        .focus()
        // One undo takes the link back to the @ and the query as typed, even right after typing them.
        .command(({ tr }) => {
          closeHistory(tr);
          return true;
        })
        .insertContentAt(mapped, { type: "text", text, marks: [...inherited, { type: "link", attrs }] })
        .run();
      ctx.titles.remember(entry.id, { title, type: entry.type, url: entry.url });
      ctx.announce(t("rt.link.applied"));
    } finally {
      editor.off("transaction", onTransaction);
    }
  };

  // The `@` menu, and what the editor's plugin calls (made once per editor, reading the latest).
  const entryLinkApi = useRef({
    items: async (_query: string, _signal: AbortSignal): Promise<EntryLinkEntry[]> => [],
    show: (_props: SuggestionProps<EntryLinkEntry, EntryLinkEntry>) => {},
    hide: () => {},
    key: (_event: KeyboardEvent): boolean => false,
  });
  entryLinkApi.current = {
    items: async (query, signal) => {
      const previousEmpty = entryEmptyQuery.current;
      if (previousEmpty !== null && query.startsWith(previousEmpty) && query.length > previousEmpty.length) return [];
      try {
        const entries = await searchEntryLinks(api, { types: targets, site: ctx.site, changeset: ctx.changeset }, query, signal);
        if (signal.aborted) return [];
        entryFailure.current = null;
        const typed = query.trim();
        const offered = entries.filter((entry) => {
          // An untitled entry with no address has nothing to write as its link text when nothing was typed.
          const text = entryLinkText(entry.title, typed, entry.url);
          return text !== null;
        });
        entryEmptyQuery.current = typed.length > 0 && offered.length === 0 ? query : null;
        return offered.map((entry) => entryLinkItem(entry, ctx.model, t, t("at.group"), ctx.changeset, query, insertEntryLink));
      } catch (error) {
        if (signal.aborted) return [];
        entryFailure.current = { query, message: describeProblem(error, i18n).message };
        entryEmptyQuery.current = null;
        return [];
      }
    },
    show: (props) => {
      const empty = entryEmptyQuery.current;
      // Nothing matched what was typed, and the person went on writing: dismiss this @ for good, as Escape does.
      if (empty !== null && props.query.startsWith(empty) && props.query.length > empty.length) {
        const ed = editorRef.current;
        if (ed !== null && !ed.isDestroyed) exitSuggestion(ed.view, ENTRY_LINK);
        return;
      }
      const failed = entryFailure.current !== null && entryFailure.current.query === props.query ? entryFailure.current.message : null;
      const loading = props.loading && failed === null;
      setEntryMenu((was) => ({
        query: props.query,
        items: props.items,
        active: was && was.query === props.query ? Math.min(was.active, Math.max(0, props.items.length - 1)) : 0,
        rect: props.clientRect?.() ?? null,
        loading,
        error: failed,
        choose: (item) => props.command(item),
      }));
      const say = (key: string, message: string, loadingNow = false) => {
        if (entrySaid.current.key === key) return;
        entrySaid.current = { loading: loadingNow, key };
        ctx.announce(message);
      };
      if (loading) {
        if (!entrySaid.current.loading) say(`loading:${props.query}`, t("at.searching"), true);
      } else if (failed !== null) {
        say(`error:${props.query}:${failed}`, failed);
      } else if (props.items.length === 0) {
        say(`none:${props.query}`, t("at.none"));
      } else {
        say(`found:${props.query}:${props.items.length}`, t("slash.opened", { count: props.items.length }));
      }
    },
    hide: () => {
      entryFailure.current = null;
      entrySaid.current = { loading: false, key: "" };
      entryOpenFrom.current = null;
      setEntryMenu(null);
    },
    key: (event) => {
      const s = entryMenuRef.current;
      if (!s) return false;
      if (event.key === "Escape") return true;
      if (event.key === "Enter" && (s.loading || addingRef.current.pending !== null)) return true;
      const moved = event.key === "ArrowDown" || event.key === "ArrowUp" ? slashMove(event.key, s.active, s.items.length) : null;
      if (moved !== null) {
        setEntryMenu({ ...s, active: moved });
        return true;
      }
      if (event.key === "Enter" || event.key === "Tab") {
        const item = s.items[s.active];
        if (!item || s.loading || s.error !== null) return false;
        s.choose(item);
        return true;
      }
      return false;
    },
  };

  const extensions = useMemo(() => {
    const shape: ComponentShape = {
      defaults: (type) => defaultsOf(latest.current.ctx.model.types.get(type)?.fields ?? []),
      bodyField: (type) => latest.current.ctx.model.types.get(type)?.fields.find((f) => f.kind === "richText" && !f.retired)?.key ?? null,
    };
    const keys = Extension.create({
      name: "aroniaKeys",
      addKeyboardShortcuts() {
        return {
          ...(allowed.marks.has("link")
            ? {
                "Mod-k": () => {
                  openLinkRef.current();
                  return true;
                },
              }
            : {}),
          "Alt-F10": () => {
            const first = toolbarRef.current?.querySelector<HTMLElement>("[data-rt-item][tabindex='0'], [data-rt-item]:not([disabled])");
            first?.focus();
            return first !== undefined && first !== null;
          },
          // A selected component moves with Alt+Up and Alt+Down, as its buttons move it.
          "Alt-ArrowUp": ({ editor }) => moveSelected(editor, -1),
          "Alt-ArrowDown": ({ editor }) => moveSelected(editor, 1),
          // In write mode, ArrowUp at the very start of the text goes back to the place before it.
          ArrowUp: ({ editor }) => {
            if (latest.current.p.appearance !== "place") return false;
            const sel = editor.state.selection;
            if (!sel.empty || sel.from !== Selection.atStart(editor.state.doc).from) return false;
            editor.view.dom.dispatchEvent(new CustomEvent(PLACE_BACK_EVENT, { bubbles: true }));
            return true;
          },
        };
      },
    });
    const paste = Extension.create({
      name: "aroniaPaste",
      addProseMirrorPlugins() {
        return [
          new Plugin({
            key: new PluginKey("aroniaPaste"),
            props: {
              // Markdown pasted as plain text is read with fromMarkdown (directives become components); HTML with
              // structure is left to the schema (which keeps only what the field allows); other text is paragraphs.
              handlePaste: (view, event) => {
                const data = event.clipboardData;
                if (!data || view.state.selection.$from.parent.type.spec.code) return false;
                const html = data.getData("text/html");
                const text = data.getData("text/plain");
                if ((html && hasStructure(html)) || !text || !looksLikeMarkdown(text)) return false;
                const doc = markdownToDoc(text, latest.current.allowed, shape, newItemKey, componentKeys(view.state.doc));
                if (!doc) return false;
                const node = view.state.schema.nodeFromJSON(toEditorJson(doc));
                // Text that starts and ends as paragraphs joins the paragraph it is pasted into; anything else (a
                // heading, a list, a component) goes in as its own blocks.
                const inline = node.firstChild?.type.name === "paragraph" && node.lastChild?.type.name === "paragraph";
                const slice = inline ? Slice.maxOpen(node.content) : new Slice(node.content, 0, 0);
                view.dispatch(view.state.tr.replaceSelection(slice).scrollIntoView().setMeta("paste", true).setMeta("uiEvent", "paste"));
                return true;
              },
              transformPasted: (slice, view) => fixPastedComponents(slice, view, latest.current.allowed.components, newItemKey),
            },
          }),
        ];
      },
    });
    // The `/` menu (docs/spec/13-admin.md#the--menu), before the other keys: its arrows and Enter go to the menu.
    const slashMenu = Extension.create({
      name: "aroniaSlash",
      priority: 1000,
      addProseMirrorPlugins() {
        return [
          Suggestion<SlashEntry, SlashEntry>({
            editor: this.editor,
            pluginKey: SLASH,
            char: "/",
            allowedPrefixes: [" "],
            items: ({ query }) => slashApi.current.items(query),
            command: ({ editor: e, range, props: item }) => item.run(e, range),
            render: () => ({
              onStart: (props) => slashApi.current.show(props),
              onUpdate: (props) => slashApi.current.show(props),
              onExit: () => slashApi.current.hide(),
              onKeyDown: ({ event }) => slashApi.current.key(event),
            }),
          }),
        ];
      },
    });
    // The `@` menu (docs/spec/13-admin.md#the--menu): links to entries this field may link to, searched as the entry
    // picker searches. Off where links aren't allowed, in code, and in read-only fields.
    const entryLinks = Extension.create({
      name: "aroniaEntryLinks",
      priority: 999,
      addProseMirrorPlugins() {
        return [
          Suggestion<EntryLinkEntry, EntryLinkEntry>({
            editor: this.editor,
            pluginKey: ENTRY_LINK,
            char: "@",
            allowSpaces: true,
            allowedPrefixes: [...ENTRY_LINK_PREFIXES],
            debounce: 250,
            items: ({ query, signal }) => entryLinkApi.current.items(query, signal),
            command: ({ editor: e, range, props: item }) => item.run(e, range),
            allow: ({ editor: e }) => allowed.marks.has("link") && e.isEditable,
            shouldShow: ({ query, range, transaction }) => {
              if (!entryLinkQueryAllowed(query)) return false;
              // Opens on a typed change only: never on a caret moved into old text, a paste or an external change.
              if (transaction.getMeta(EXTERNAL) || transaction.getMeta("paste") || transaction.getMeta("uiEvent") === "paste") return false;
              if (entryOpenFrom.current !== range.from && !transaction.docChanged) return false;
              if (!entryLinkPrefixAllowed(transaction.doc, range.from)) return false;
              // Nowhere links aren't allowed: code blocks and inline code (checked on the text as it is being written).
              if (transaction.doc.resolve(range.from).parent.type.spec.code) return false;
              const typed = transaction.doc.nodeAt(range.from);
              if (typed !== null && typed.marks.some((m) => m.type.name === "code")) return false;
              return true;
            },
            render: () => ({
              onStart: (props) => {
                entryOpenFrom.current = props.range.from;
                entryFailure.current = null;
                entryEmptyQuery.current = null;
                entrySaid.current = { loading: false, key: "" };
                entryLinkApi.current.show(props);
              },
              onUpdate: (props) => entryLinkApi.current.show(props),
              onExit: () => entryLinkApi.current.hide(),
              onKeyDown: ({ event }) => entryLinkApi.current.key(event),
            }),
          }),
        ];
      },
    });
    return richTextExtensions({
      allowed,
      componentView: allowed.components.length > 0 ? ReactNodeViewRenderer(ComponentView, { stopEvent, className: "rt-component-view" }) : null,
      placeholder: () => latest.current.p.placeholder ?? t("rt.placeholder"),
      extra: [keys, paste, slashMenu, entryLinks],
    });
  }, [allowed, t]);

  const editor = useEditor(
    {
      extensions,
      content: toEditorJson(reduce(p.value, allowed)),
      editable: !p.readOnly,
      injectCSS: false,
      immediatelyRender: true,
      shouldRerenderOnTransaction: false,
      editorProps: { attributes: { class: "rt-editor" } },
      onUpdate: ({ editor: e, transaction }) => {
        if (transaction.getMeta(EXTERNAL)) return;
        const out = fromEditorNode(e.state.doc);
        lastOut.current = out;
        latest.current.p.onChange(out);
      },
      onBlur: ({ event, editor: e }) => {
        // A menu is driven from the text: when focus leaves the text (a click on the toolbar, elsewhere), it closes.
        if (!e.isDestroyed) {
          if (SLASH.getState(e.state)?.active) exitSuggestion(e.view, SLASH);
          if (ENTRY_LINK.getState(e.state)?.active) exitSuggestion(e.view, ENTRY_LINK);
        }
        // Focus going to the toolbar or into a component's form stays in the field: written when it leaves.
        const next = event.relatedTarget;
        const root = (event.currentTarget as Element | null)?.closest(".rt");
        if (next instanceof Node && root?.contains(next)) return;
        latest.current.p.onBlur();
      },
    },
    [extensions],
  );
  editorRef.current = editor;

  openLinkRef.current = () => {
    const current = editor.isActive("link") ? (editor.getAttributes("link") as LinkAttrs) : null;
    setLink({ open: true, current, needsText: current === null && editor.state.selection.empty });
  };

  // The editor's element: labelled by the field's label, described by its help and problems.
  const labelId = `${p.id}-label`;
  const slashOpen = slash !== null;
  const slashActive = slash && slash.items.length > 0 ? slash.active : null;
  const entryMenuOpen = entryMenu !== null;
  const entryMenuActive = entryMenu && entryMenu.items.length > 0 ? entryMenu.active : null;
  const menuOpen = slashOpen || entryMenuOpen;
  const openMenu = slashOpen
    ? { id: menuId, active: slashActive }
    : entryMenuOpen
      ? { id: entryMenuId, active: entryMenuActive }
      : null;
  useEffect(() => {
    if (editor.isDestroyed) return;
    const attributes: { [name: string]: string } = {
      id: p.id,
      class: "rt-editor",
      role: "textbox",
      "aria-multiline": "true",
      "aria-labelledby": labelId,
      ...(p.describedBy || !p.readOnly ? { "aria-describedby": [p.describedBy, p.readOnly ? null : hintId].filter(Boolean).join(" ") } : {}),
      ...(p.invalid ? { "aria-invalid": "true" } : {}),
      ...(p.readOnly ? { "aria-readonly": "true" } : {}),
      // The open menu is driven from the text: it names the listbox and its active option while it is open.
      ...(openMenu ? { "aria-controls": openMenu.id, ...(openMenu.active !== null ? { "aria-activedescendant": slashOptionId(openMenu.id, openMenu.active) } : {}) } : {}),
    };
    editor.setOptions({ editorProps: { ...editor.options.editorProps, attributes } });
  }, [editor, p.id, labelId, p.describedBy, p.invalid, p.readOnly, hintId, menuId, entryMenuId, openMenu?.id, openMenu?.active]);

  useEffect(() => {
    if (editor.isDestroyed) return;
    if (editor.isEditable === p.readOnly) editor.setEditable(!p.readOnly, false);
    // A field that turns read-only has no menu to choose from any more.
    if (p.readOnly) {
      if (SLASH.getState(editor.state)?.active) exitSuggestion(editor.view, SLASH);
      if (ENTRY_LINK.getState(editor.state)?.active) exitSuggestion(editor.view, ENTRY_LINK);
    }
  }, [editor, p.readOnly]);

  // A refusal to add a shared draft to the changeset is said aloud too; the menu shows it (role="alert").
  useEffect(() => {
    if (adding.error === null) return;
    ctx.announce(describeProblem(adding.error.error, i18n).message);
    // The announcement is for the refusal this render's ctx and i18n read.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [adding.error]);

  // A value from outside replaces the content (kept out of the undo history); the editor's own value is left alone.
  useEffect(() => {
    if (editor.isDestroyed || p.value === lastOut.current) return;
    const incoming = identityKey(editor.schema, p.value, allowed);
    if (incoming === canonical(identityOf(fromEditorNode(editor.state.doc)))) return;
    const node = editor.schema.nodeFromJSON(toEditorJson(reduce(p.value, allowed)));
    const { from } = editor.state.selection;
    const tr = editor.state.tr.replaceWith(0, editor.state.doc.content.size, node.content).setMeta(EXTERNAL, true).setMeta("addToHistory", false);
    tr.setSelection(TextSelection.near(tr.doc.resolve(Math.min(from, tr.doc.content.size))));
    editor.view.dispatch(tr);
  }, [editor, p.value, allowed]);

  const linkState = useEditorState({
    editor,
    selector: ({ editor: e }) => (e.isActive("link") ? (e.getAttributes("link") as LinkAttrs) : null),
    equalityFn: (a, b) => canonical((a as unknown as JsonValue) ?? null) === canonical((b as unknown as JsonValue) ?? null),
  });

  const fieldInfo = useMemo(() => ({ path: p.path, label: p.label, readOnly: p.readOnly }), [p.path, p.label, p.readOnly]);

  const insert = (type: string) => {
    const taken = componentKeys(editor.state.doc);
    let key = newItemKey();
    while (taken.has(key)) key = newItemKey();
    const attrs: ComponentAttrs = { key, componentType: type, fields: defaultsOf(ctx.model.types.get(type)?.fields ?? []) };
    if (insertComponent(editor, attrs) === null) return;
    ctx.announce(t("editor.components.added", { type: typeLabel(ctx.model, type) }));
    requestAnimationFrame(() => {
      const view = editor.view.dom.querySelector(`[data-component-key="${CSS.escape(key)}"]`);
      view?.querySelector<HTMLElement>("[data-rt-form] :is(input, textarea, select, [contenteditable='true'])")?.focus();
    });
  };
  insertRef.current = insert;

  const untitled = t("entry.untitled");
  return (
    <RichTextFieldContext.Provider value={fieldInfo}>
      <div
        className={`rt${p.readOnly ? " rt-readonly" : ""}${p.invalid ? " rt-invalid" : ""}${p.appearance ? ` rt-${p.appearance}` : ""}`}
        data-testid="rich-text"
        data-path={p.path}
        data-slash-open={menuOpen ? "" : undefined}
      >
        {p.readOnly ? null : (
          <Toolbar
            editor={editor}
            allowed={allowed}
            model={ctx.model}
            label={p.label}
            editorId={p.id}
            toolbarRef={toolbarRef}
            onLink={() => openLinkRef.current()}
            onInsertComponent={insert}
          />
        )}
        {linkState && !p.readOnly ? (
          <div className="rt-linkbar" data-testid="rt-linkbar">
            <RichIcon name="link" />
            <span className="rt-linkbar-target">
              {linkState.kind === "internal" ? <InternalTarget link={linkState} untitled={untitled} /> : t("rt.link.toAddress", { href: linkName(linkState, untitled) })}
            </span>
            {linkState.newTab === true ? <span className="rt-linkbar-note muted">{t("rt.link.opensInNewTab")}</span> : null}
            <button type="button" className="button button-quiet button-sm" onClick={() => openLinkRef.current()}>
              {t("rt.link.edit")}
            </button>
            <button
              type="button"
              className="button button-quiet button-sm"
              onClick={() => {
                editor.chain().focus().extendMarkRange("link").unsetMark("link").run();
                ctx.announce(t("rt.link.removed"));
              }}
            >
              <RichIcon name="unlink" />
              {t("rt.link.remove")}
            </button>
          </div>
        ) : null}
        <EditorContent editor={editor} className="rt-content" />
        {p.readOnly ? null : (
          <p className="rt-hint" id={hintId}>
            {markdownHint(allowed, i18n)}
          </p>
        )}
        {slash ? (
          <SlashMenu
            id={menuId}
            label={t("slash.label", { label: p.label })}
            items={slash.items}
            active={slash.active}
            rect={slash.rect}
            onActive={(active) => setSlash({ ...slash, active })}
            onPick={(item) => slash.choose(item)}
          />
        ) : null}
        {entryMenu ? (
          <SlashMenu
            id={entryMenuId}
            label={t("at.label", { label: p.label })}
            items={entryMenu.items}
            active={entryMenu.active}
            rect={entryMenu.rect}
            loading={adding.pending !== null ? t("shared.adding") : entryMenu.loading ? t("at.searching") : undefined}
            error={entryMenu.error ?? (adding.error !== null ? describeProblem(adding.error.error, i18n).message : undefined)}
            empty={t("at.none")}
            onActive={(active) => setEntryMenu({ ...entryMenu, active })}
            onPick={(item) => entryMenu.choose(item)}
          />
        ) : null}
        <LinkDialog
          isOpen={link.open}
          onOpenChange={(open) => {
            setLink((l) => ({ ...l, open }));
            if (!open) requestAnimationFrame(() => editor.commands.focus());
          }}
          current={link.current}
          needsText={link.needsText}
          targets={targets}
          onApply={(attrs, text) => {
            const chain = editor.chain().focus();
            if (text) chain.insertContent({ type: "text", text, marks: [{ type: "link", attrs }] }).run();
            else if (editor.isActive("link")) chain.extendMarkRange("link").setMark("link", attrs).run();
            else chain.setMark("link", attrs).run();
            ctx.announce(t("rt.link.applied"));
          }}
          onRemove={() => {
            editor.chain().focus().extendMarkRange("link").unsetMark("link").run();
            ctx.announce(t("rt.link.removed"));
          }}
        />
      </div>
    </RichTextFieldContext.Provider>
  );
}

/** Moves a selected component past its neighbour (Alt+Up, Alt+Down). */
function moveSelected(editor: Editor, direction: -1 | 1): boolean {
  const sel = editor.state.selection;
  if (!(sel instanceof NodeSelection) || sel.node.type.name !== "component") return false;
  return moveComponent(editor, sel.from, direction) !== null;
}


/**
 * An internal link's target in the link bar: the title a read gave the link, else the entry's title read by its id (a
 * link pasted from HTML carries no title of its own: one there could say anything), else Untitled.
 */
function InternalTarget({ link, untitled }: { link: Extract<LinkAttrs, { kind: "internal" }>; untitled: string }) {
  const { t } = useI18n();
  const read = useEntryTitle(link.ref.sys?.title ? null : link.ref.id);
  const query = typeof link.query === "string" && link.query.length > 0 ? `?${link.query}` : "";
  const anchor = typeof link.anchor === "string" && link.anchor.length > 0 ? `#${link.anchor}` : "";
  return <>{t("rt.link.toEntry", { title: (link.ref.sys?.title ?? read ?? untitled) + query + anchor })}</>;
}
