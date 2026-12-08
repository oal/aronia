// The rich-text field editor (docs/spec/13-admin.md#rich-text): TipTap on ProseMirror over Aronia' document format
// (schema.ts, convert.ts), loaded as its own chunk when a form shows a rich-text field (lazy.tsx). The field is written
// whole: every change the person makes is the field's new value, set through the form's edit buffer like any field
// (sent about a second later, at once on blur), and the core decides (node limit, nesting, allowed nodes and marks,
// links): a refusal shows on the field and the text stays as typed, held. A value from outside (a conflict's "take
// theirs", a restore, another person's save taken in) replaces the editor's content without an undo step; the editor's
// own value coming back (normalised by the core, or with a link's title read) leaves the text and the cursor alone.
import { Extension, type Editor } from "@tiptap/core";
import { Slice } from "@tiptap/pm/model";
import { NodeSelection, Plugin, PluginKey, TextSelection } from "@tiptap/pm/state";
import { EditorContent, ReactNodeViewRenderer, useEditor, useEditorState } from "@tiptap/react";
import { useEffect, useMemo, useRef, useState } from "react";
import type { JsonValue } from "@aronia-cms/client";
import { useI18n } from "../../i18n/i18n.js";
import { canonical } from "../../model/diff.js";
import { typeLabel } from "../../model/form.js";
import { identityOf } from "../../model/patch.js";
import { useForm } from "../context.js";
import { defaultsOf, newItemKey } from "../lists.js";
import type { FieldEditorProps } from "../registry.js";
import { componentKeys, fixPastedComponents, insertComponent, moveComponent } from "./commands.js";
import { ComponentView, RichTextFieldContext, useEntryTitle } from "./ComponentView.js";
import { fromEditorNode, hasStructure, identityKey, looksLikeMarkdown, markdownToDoc, reduce, toEditorJson, type ComponentShape } from "./convert.js";
import { RichIcon } from "./icons.js";
import { LinkDialog, linkName, type LinkAttrs } from "./LinkDialog.js";
import { allowedOf, richTextExtensions, type ComponentAttrs } from "./schema.js";
import { Toolbar } from "./Toolbar.js";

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
  const allowKey = `${canonical((p.field.allow as unknown as JsonValue) ?? null)}|${p.field.components.join(",")}`;
  const allowed = useMemo(() => allowedOf(p.field.allow, p.field.components), [allowKey]);
  const toolbarRef = useRef<HTMLDivElement>(null);
  const [link, setLink] = useState<{ open: boolean; current: LinkAttrs | null; needsText: boolean }>({ open: false, current: null, needsText: false });
  // The latest props and handlers, read by the editor's callbacks (made once per editor).
  const latest = useRef({ p, ctx, allowed });
  latest.current = { p, ctx, allowed };
  const lastOut = useRef<JsonValue | undefined>(undefined);
  const openLinkRef = useRef<() => void>(() => {});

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
    return richTextExtensions({
      allowed,
      componentView: allowed.components.length > 0 ? ReactNodeViewRenderer(ComponentView, { stopEvent, className: "rt-component-view" }) : null,
      placeholder: t("rt.placeholder"),
      extra: [keys, paste],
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
      onBlur: ({ event }) => {
        // Focus going to the toolbar or into a component's form stays in the field: written when it leaves.
        const next = event.relatedTarget;
        const root = (event.currentTarget as Element | null)?.closest(".rt");
        if (next instanceof Node && root?.contains(next)) return;
        latest.current.p.onBlur();
      },
    },
    [extensions],
  );

  openLinkRef.current = () => {
    const current = editor.isActive("link") ? (editor.getAttributes("link") as LinkAttrs) : null;
    setLink({ open: true, current, needsText: current === null && editor.state.selection.empty });
  };

  // The editor's element: labelled by the field's label, described by its help and problems.
  const labelId = `${p.id}-label`;
  useEffect(() => {
    if (editor.isDestroyed) return;
    const attributes: { [name: string]: string } = {
      id: p.id,
      class: "rt-editor",
      role: "textbox",
      "aria-multiline": "true",
      "aria-labelledby": labelId,
      ...(p.describedBy ? { "aria-describedby": p.describedBy } : {}),
      ...(p.invalid ? { "aria-invalid": "true" } : {}),
      ...(p.readOnly ? { "aria-readonly": "true" } : {}),
    };
    editor.setOptions({ editorProps: { ...editor.options.editorProps, attributes } });
  }, [editor, p.id, labelId, p.describedBy, p.invalid, p.readOnly]);

  useEffect(() => {
    if (!editor.isDestroyed && editor.isEditable === p.readOnly) editor.setEditable(!p.readOnly, false);
  }, [editor, p.readOnly]);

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

  const targets = useMemo(() => [...ctx.model.types.values()].filter((ty) => ty.hasRoute).map((ty) => ty.key), [ctx.model]);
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

  const untitled = t("entry.untitled");
  return (
    <RichTextFieldContext.Provider value={fieldInfo}>
      <div className={`rt${p.readOnly ? " rt-readonly" : ""}${p.invalid ? " rt-invalid" : ""}`} data-testid="rich-text" data-path={p.path}>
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
  return <>{t("rt.link.toEntry", { title: link.ref.sys?.title ?? read ?? untitled })}</>;
}
