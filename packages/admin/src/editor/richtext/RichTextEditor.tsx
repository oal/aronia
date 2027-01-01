// The rich-text field editor (docs/spec/13-admin.md#rich-text): TipTap on ProseMirror over Aronia' document format
// (schema.ts, convert.ts), loaded as its own chunk when a form shows a rich-text field (lazy.tsx). The `/` menu inserts
// blocks and components and the `@` menu links an entry (the same listbox, docs/spec/13-admin.md#the--menu). The field
// is written whole: every change the person makes is the field's new value, set through the form's edit buffer like any
// field (sent about a second later, at once on blur), and the core decides (node limit, nesting, allowed nodes and
// marks, links): a refusal shows on the field and the text stays as typed, held. A value from outside (a conflict's
// "take theirs", a restore, another person's save taken in) changes what differs, without an undo step (takeIn.ts); the
// editor's own value coming back (normalised by the core, or with a link's title read) leaves the text and the cursor
// alone.
import { Extension, type Editor, type Range } from "@tiptap/core";
import { Slice } from "@tiptap/pm/model";
import { NodeSelection, Plugin, PluginKey, Selection, type Transaction } from "@tiptap/pm/state";
import { exitSuggestion, Suggestion, type SuggestionProps } from "@tiptap/suggestion";
import { EditorContent, ReactNodeViewRenderer, useEditor, useEditorState } from "@tiptap/react";
import { useEffect, useId, useMemo, useRef, useState } from "react";
import type { JsonValue } from "@aronia-cms/client";
import { useApp } from "../../app.js";
import { useI18n } from "../../i18n/i18n.js";
import { canonical } from "../../model/diff.js";
import { typeLabel } from "../../model/form.js";
import { identityOf } from "../../model/patch.js";
import { useForm } from "../context.js";
import { defaultsOf, newItemKey } from "../lists.js";
import type { FieldEditorProps } from "../registry.js";
import { componentKeys, fixPastedComponents, insertComponent, moveComponent } from "./commands.js";
import { ComponentView, RichTextFieldContext } from "./ComponentView.js";
import { fromEditorNode, hasStructure, identityKey, looksLikeMarkdown, markdownToDoc, reduce, toEditorJson, withStylesRenamed, type ComponentShape } from "./convert.js";
import { useEntryLinkMenu, type EntryLinkEntry } from "./entryLinkMenu.js";
import { ENTRY_LINK, ENTRY_LINK_PREFIXES, EXTERNAL_CHANGE } from "./entryLinks.js";
import { chosenBox, chosenNow, ChosenWordsMark, linkChosen, markChosen, unlinkChosen, wordsToLink, type ChosenWords } from "./chosenWords.js";
import { LinkPicker, type LinkAttrs } from "./LinkPicker.js";
import { NoPictures, pictureIn, usePictureField } from "./NoPictures.js";
import { withPastedLists } from "./pastedLists.js";
import { takeIn } from "./takeIn.js";
import { allowedOf, richTextExtensions, type ComponentAttrs } from "./schema.js";
import { Toolbar } from "./Toolbar.js";
import { useTextTools } from "./toolsSlot.js";
import { OnSite } from "../onSite.js";
import { useElsewhere, type Elsewhere } from "../elsewhere.js";
import { filterSlash, SlashMenu, slashMove, slashOptionId, type SlashItem } from "../slash.js";
import { markdownHint, textSlashItems } from "./slashItems.js";
import { PLACE_BACK_EVENT } from "./events.js";
import { revealPath } from "../reveal.js";

/** The `/` menu's plugin (one key: each editor has its own state under it). */
const SLASH = new PluginKey("aroniaSlash");
/** Marks a change that came from outside this editor (a colleague's save, the same field open over the page). */
const TAKEN_IN = "aroniaTakenIn";

/** Whether a change may open a menu: what comes from outside only leaves an open one open, as the person isn't typing here. */
function opensHere(editor: Editor, transaction: Transaction, menu: PluginKey): boolean {
  return transaction.getMeta(TAKEN_IN) !== true || (menu.getState(editor.state) as { active?: boolean } | undefined)?.active === true;
}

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
  const editorRef = useRef<Editor | null>(null);
  const allowKey = `${canonical((p.field.allow as unknown as JsonValue) ?? null)}|${p.field.components.join(",")}`;
  const allowed = useMemo(() => allowedOf(p.field.allow, p.field.components), [allowKey]);
  // The entry types an internal link may point at: those with an address (the link picker and `@` use these).
  const targets = useMemo(() => [...ctx.model.types.values()].filter((ty) => ty.hasRoute).map((ty) => ty.key), [ctx.model]);
  // The `@` menu: its search, dismissal and pending choice (entryLinkMenu.tsx).
  const entryLinks = useEntryLinkMenu({ editorRef, api, ctx, i18n, targets, allowsLinks: allowed.marks.has("link") });
  const toolbarRef = useRef<HTMLDivElement>(null);
  const rootRef = useRef<HTMLDivElement>(null);
  const tools = useTextTools(rootRef);
  // What the link picker is open for (LinkPicker.tsx); null while it is closed.
  const [linking, setLinking] = useState<ChosenWords | null>(null);
  // The latest props and handlers, read by the editor's callbacks (made once per editor).
  const latest = useRef({ p, ctx, allowed });
  latest.current = { p, ctx, allowed };
  const lastOut = useRef<string | undefined>(undefined);
  // A picture was pasted or dropped here, which a text doesn't hold.
  const [noPictures, setNoPictures] = useState(false);
  const openLinkRef = useRef<() => void>(() => {});
  const elsewhere = useElsewhere();
  const menuId = `${useId().replace(/:/g, "")}-slash`;
  const entryMenuId = `${useId().replace(/:/g, "")}-entry-link`;
  const hintId = `${p.id}-markdown`;
  // The `/` menu: its state, and what the editor's plugin calls (made once per editor, reading the latest).
  const [slash, setSlash] = useState<SlashState | null>(null);
  const slashRef = useRef<SlashState | null>(null);
  slashRef.current = slash;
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
                const picture = pictureIn(data);
                setNoPictures(picture !== null);
                if (picture === "only") return true;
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
              // A file dropped anywhere else than on a text that takes it would open in the browser.
              handleDOMEvents: {
                drop: (view, event) => {
                  if (view.dragging) return false;
                  const picture = pictureIn(event.dataTransfer);
                  setNoPictures(picture !== null);
                  if (picture !== "only") return false;
                  event.preventDefault();
                  return true;
                },
              },
              transformPastedHTML: (html) => withPastedLists(withStylesRenamed(html)),
              transformPasted: (slice, view) => fixPastedComponents(slice, view, latest.current.allowed.components, newItemKey),
            },
          }),
        ];
      },
    });
    // The `/` menu (docs/spec/13-admin.md#the--menu), before the other keys: its arrows and Enter go to the menu. Both menus
    // open only where the person types (`opensHere`).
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
            shouldShow: ({ editor: e, transaction }) => opensHere(e, transaction, SLASH),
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
    const atMenu = Extension.create({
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
            items: ({ query, signal }) => entryLinks.api.current.items(query, signal),
            command: ({ editor: e, range, props: item }) => item.run(e, range),
            allow: ({ editor: e }) => entryLinks.api.current.allow({ editor: e }),
            shouldShow: ({ editor: e, query, range, transaction }) => opensHere(e, transaction, ENTRY_LINK) && entryLinks.api.current.shouldShow({ query, range, transaction }),
            render: () => ({
              onStart: (props) => entryLinks.api.current.onStart(props),
              onUpdate: (props) => entryLinks.api.current.onUpdate(props),
              onExit: () => entryLinks.api.current.onExit(),
              onKeyDown: ({ event }) => entryLinks.api.current.onKeyDown(event),
            }),
          }),
        ];
      },
    });
    return richTextExtensions({
      allowed,
      componentView: allowed.components.length > 0 ? ReactNodeViewRenderer(ComponentView, { stopEvent, className: "rt-component-view" }) : null,
      placeholder: () => latest.current.p.placeholder ?? t("rt.placeholder"),
      extra: [keys, paste, slashMenu, atMenu, ChosenWordsMark],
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
        if (transaction.getMeta(EXTERNAL_CHANGE)) return;
        const out = fromEditorNode(e.state.doc);
        lastOut.current = identityKey(e.schema, out, latest.current.allowed);
        latest.current.p.onChange(out);
      },
      onBlur: ({ event, editor: e }) => {
        // A menu is driven from the text: when focus leaves the text (a click on the toolbar, elsewhere), it closes and
        // a pending choice is canceled.
        entryLinks.cancel();
        if (!e.isDestroyed) {
          if (SLASH.getState(e.state)?.active) exitSuggestion(e.view, SLASH);
          if (ENTRY_LINK.getState(e.state)?.active) exitSuggestion(e.view, ENTRY_LINK);
        }
        // Focus going to the toolbar or into a component's form stays in the field: written when it leaves.
        const next = event.relatedTarget;
        const root = (event.currentTarget as Element | null)?.closest(".rt");
        if (next instanceof Node && (root?.contains(next) || toolbarRef.current?.contains(next))) return;
        latest.current.p.onBlur();
      },
    },
    [extensions],
  );
  editorRef.current = editor;

  openLinkRef.current = () => {
    const words = wordsToLink(editor.state);
    if (!words) return;
    markChosen(editor, words);
    setLinking(words);
  };
  // The words as they are in the text now: they follow changes from outside, and can be gone.
  const chosen = useEditorState({ editor, selector: ({ editor: e }) => (e.isDestroyed ? null : chosenNow(e.state)) });
  // However the picker closes, the text has the caret or the selection it had. It takes the focus itself, at once: a
  // focus given back by the overlay a frame later has the caret at the start until ProseMirror puts it right.
  const linkClosed = () => {
    if (!editor.isDestroyed && editor.view.dom.isConnected) editor.view.focus();
  };
  const applyLink = (attrs: LinkAttrs, text: string) => {
    ctx.announce(t(linkChosen(editor, attrs, text) ? "rt.link.applied" : "at.notInserted"));
  };
  const removeLink = () => {
    if (unlinkChosen(editor)) ctx.announce(t("rt.link.removed"));
  };
  // The marks go with the picker, after what it did to the words they mark.
  useEffect(() => {
    if (linking === null) markChosen(editor, null);
  }, [editor, linking]);

  // The editor's element: labelled by the field's label, described by its help and problems.
  const labelId = `${p.id}-label`;
  const slashOpen = slash !== null;
  const slashActive = slash && slash.items.length > 0 ? slash.active : null;
  const entryMenuOpen = entryLinks.menu !== null;
  const entryMenuActive = entryLinks.menu && entryLinks.menu.items.length > 0 ? entryLinks.menu.active : null;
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
      ...(p.readOnly ? {} : { "aria-keyshortcuts": "Alt+F10" }),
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
    // A field that turns read-only has no menu, link picker or pending choice any more.
    if (p.readOnly) {
      setLinking(null);
      entryLinks.cancel();
      if (SLASH.getState(editor.state)?.active) exitSuggestion(editor.view, SLASH);
      if (ENTRY_LINK.getState(editor.state)?.active) exitSuggestion(editor.view, ENTRY_LINK);
    }
  }, [editor, p.readOnly]);

  // A value from outside is taken in where it differs (`takeIn`); the editor's own value is left alone.
  useEffect(() => {
    if (editor.isDestroyed) return;
    // By identity, not by reference: a save's answer can hand back a copy of what was last written, which must not
    // replace what someone else changed in the editor meanwhile.
    const incoming = identityKey(editor.schema, p.value, allowed);
    if (incoming === lastOut.current) return;
    if (incoming === canonical(identityOf(fromEditorNode(editor.state.doc)))) return;
    const tr = takeIn(editor.state, editor.schema.nodeFromJSON(toEditorJson(reduce(p.value, allowed))), editor.view.hasFocus());
    if (tr) editor.view.dispatch(tr.setMeta(TAKEN_IN, true));
  }, [editor, p.value, allowed]);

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
  // A picture goes in the entry's field for it: as from the `/` menu in write mode, with the way back, else as after a paste.
  const pictureField = usePictureField();
  const toPicture = (key: string) => {
    const place = elsewhere?.items(p.path).find((item) => item.id === `asset:${key}`);
    if (elsewhere && place) elsewhere.go(place, { path: p.path, restore: () => void (editor.isDestroyed || editor.commands.focus()) });
    else (ctx.goTo ?? revealPath)(key);
  };

  return (
    <RichTextFieldContext.Provider value={fieldInfo}>
      <div
        ref={rootRef}
        onFocus={tools.onFocus}
        className={`rt${p.readOnly ? " rt-readonly" : ""}${p.invalid ? " rt-invalid" : ""}${p.appearance ? ` rt-${p.appearance}` : ""}`}
        data-testid="rich-text"
        data-path={p.path}
        data-slash-open={menuOpen ? "" : undefined}
      >
        <div className="rt-box">
          {p.readOnly
            ? null
            : tools.place(
                <Toolbar
                  editor={editor}
                  allowed={allowed}
                  model={ctx.model}
                  label={p.label}
                  editorId={p.id}
                  toolbarRef={toolbarRef}
                  onLink={() => openLinkRef.current()}
                  onInsertComponent={insert}
                  picture={pictureField === null ? null : { label: pictureField.label, go: () => toPicture(pictureField.key) }}
                  aside={tools.apart ? <OnSite path={p.path} value={p.value} /> : null}
                />,
              )}
          <EditorContent editor={editor} className="rt-content" />
          {noPictures && !p.readOnly ? <NoPictures components={allowed.components} onInsert={insert} onClose={() => setNoPictures(false)} /> : null}
        </div>
        {p.readOnly ? null : (
          <p
            className="rt-hint"
            id={hintId}
            // Its room is there while its text doesn't show, and looks like the end of the text: a click there writes on.
            onMouseDown={(e) => {
              if (e.button !== 0 || editor.isFocused) return;
              e.preventDefault();
              editor.commands.focus("end");
            }}
          >
            {markdownHint(allowed, i18n)}
            <span className="keys-only"> {t("tools.keys", { keys: "Alt+F10" })}</span>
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
        {entryLinks.menu ? (
          <SlashMenu
            id={entryMenuId}
            label={t("at.label", { label: p.label })}
            items={entryLinks.menu.items}
            active={entryLinks.menu.active}
            rect={entryLinks.menu.rect}
            loading={
              entryLinks.pending !== null && entryLinks.pending.refusal === null
                ? t("at.linking")
                : entryLinks.menu.loading
                  ? t("at.searching")
                  : undefined
            }
            error={entryLinks.pending?.refusal ?? entryLinks.menu.error ?? undefined}
            empty={t("at.none")}
            onActive={entryLinks.setActive}
            onPick={(item) => entryLinks.menu?.choose(item)}
          />
        ) : null}
        <LinkPicker words={linking && (chosen ?? linking)} targets={targets} anchor={() => chosenBox(editor)} onClose={() => setLinking(null)} onClosed={linkClosed} onApply={applyLink} onRemove={removeLink} />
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
