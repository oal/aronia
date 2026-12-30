// The rich-text toolbar (docs/spec/13-admin.md#rich-text): only what the field allows, as a toolbar with a roving
// tabindex (one stop in the tab order; the arrow keys, Home and End move along it; Escape goes back to the text; Alt+F10
// in the text comes here), toggles with aria-pressed and their shortcuts named, and menus for the block type, inserting
// (components, a table, a horizontal line) and a table's rows and columns. Where it is drawn is its parent's choice
// (toolsSlot.tsx): it knows nothing about the field around it.
import type { Editor } from "@tiptap/core";
import { useEditorState } from "@tiptap/react";
import { useState, type ReactNode, type RefObject } from "react";
import { Button as AriaButton, Menu, MenuItem, MenuTrigger, Popover, Separator } from "react-aria-components";
import { useI18n } from "../../i18n/i18n.js";
import type { PlainKey } from "../../i18n/types.js";
import { typeLabel, type FormModel } from "../../model/form.js";
import { RichIcon, type RichIconName } from "./icons.js";
import type { Allowed } from "./schema.js";

const isMac = typeof navigator !== "undefined" && /Mac|iPhone|iPad/.test(navigator.platform);

/** A shortcut as the toolbar shows it ("Ctrl+B", "⌘B") and as aria-keyshortcuts names it ("Control+B"). */
function shortcut(keys: string): { shown: string; aria: string } {
  const parts = keys.split("-");
  const shown = parts.map((p) => (p === "Mod" ? (isMac ? "⌘" : "Ctrl") : p === "Shift" ? (isMac ? "⇧" : "Shift") : p === "Alt" ? (isMac ? "⌥" : "Alt") : p.toUpperCase()));
  return { shown: isMac ? shown.join("") : shown.join("+"), aria: parts.map((p) => (p === "Mod" ? (isMac ? "Meta" : "Control") : p.length === 1 ? p.toUpperCase() : p)).join("+") };
}

type Mark = "bold" | "italic" | "underline" | "strike" | "code" | "subscript" | "superscript";

const MARK_TOOLS: readonly { mark: Mark; icon: RichIconName; label: PlainKey; keys: string }[] = [
  { mark: "bold", icon: "bold", label: "rt.bold", keys: "Mod-B" },
  { mark: "italic", icon: "italic", label: "rt.italic", keys: "Mod-I" },
  { mark: "underline", icon: "underline", label: "rt.underline", keys: "Mod-U" },
  { mark: "strike", icon: "strike", label: "rt.strike", keys: "Mod-Shift-S" },
  { mark: "code", icon: "code", label: "rt.code", keys: "Mod-E" },
  { mark: "subscript", icon: "subscript", label: "rt.subscript", keys: "Mod-," },
  { mark: "superscript", icon: "superscript", label: "rt.superscript", keys: "Mod-." },
];

const HEADINGS = [1, 2, 3, 4, 5, 6] as const;

export interface ToolbarProps {
  editor: Editor;
  allowed: Allowed;
  model: FormModel;
  /** The field's label (the toolbar is named after it). */
  label: string;
  editorId: string;
  toolbarRef: RefObject<HTMLDivElement | null>;
  onLink: () => void;
  onInsertComponent: (type: string) => void;
  /** The field a picture goes in, as the text takes none, and the way there; null where the entry has none. */
  picture?: { label: string; go: () => void } | null;
  /** What stands between the tools and undo. */
  aside?: ReactNode;
}

export function Toolbar({ editor, allowed, model, label, editorId, toolbarRef, onLink, onInsertComponent, picture = null, aside }: ToolbarProps) {
  const { t } = useI18n();
  const [active, setActive] = useState<string | null>(null);
  const s = useEditorState({
    editor,
    // The editor of this render, not the one handed in: that is still the last one after the field has made a new one,
    // and every tool would stay off until something changed in the text.
    selector: () => {
      const e = editor;
      const can = e.can();
      const marks = Object.fromEntries(MARK_TOOLS.map(({ mark }) => [mark, { on: e.isActive(mark), can: allowed.marks.has(mark) && can.toggleMark(mark) }])) as {
        [M in Mark]: { on: boolean; can: boolean };
      };
      const level = e.isActive("heading") ? Number(e.getAttributes("heading")["level"]) : 0;
      return {
        marks,
        level,
        link: e.isActive("link"),
        canLink: allowed.marks.has("link") && (e.isActive("link") || can.setMark("link")),
        bulletList: e.isActive("bulletList"),
        orderedList: e.isActive("orderedList"),
        blockquote: e.isActive("blockquote"),
        codeBlock: e.isActive("codeBlock"),
        inTable: e.isActive("table"),
        canUndo: can.undo(),
        canRedo: can.redo(),
      };
    },
  });
  if (!s) return null;
  const n = allowed.nodes;
  const toggle = (name: string, icon: RichIconName, key: PlainKey, pressed: boolean, enabled: boolean, run: () => void, keys?: string) => ({ name, icon, key, pressed, enabled, run, keys });
  const groups: ReturnType<typeof toggle>[][] = [];
  const markGroup = MARK_TOOLS.filter((m) => allowed.marks.has(m.mark)).map((m) => toggle(m.mark, m.icon, m.label, s.marks[m.mark].on, s.marks[m.mark].can, () => editor.chain().focus().toggleMark(m.mark).run(), m.keys));
  // After bold and italic: where the toolbar is one row that scrolls (a phone), it is in sight.
  if (allowed.marks.has("link")) markGroup.splice(markGroup.filter((m) => m.name === "bold" || m.name === "italic").length, 0, toggle("link", "link", "rt.link", s.link, s.canLink, onLink, "Mod-K"));
  const blockGroup = [
    ...(n.has("bulletList") ? [toggle("bulletList", "bulletList", "rt.bulletList", s.bulletList, true, () => editor.chain().focus().toggleBulletList().run(), "Mod-Shift-8")] : []),
    ...(n.has("orderedList") ? [toggle("orderedList", "orderedList", "rt.orderedList", s.orderedList, true, () => editor.chain().focus().toggleOrderedList().run(), "Mod-Shift-7")] : []),
    ...(n.has("blockquote") ? [toggle("blockquote", "blockquote", "rt.blockquote", s.blockquote, true, () => editor.chain().focus().toggleBlockquote().run(), "Mod-Shift-B")] : []),
    ...(n.has("codeBlock") ? [toggle("codeBlock", "codeBlock", "rt.codeBlock", s.codeBlock, true, () => editor.chain().focus().toggleCodeBlock().run(), "Mod-Alt-C")] : []),
  ];
  const historyGroup = [
    toggle("undo", "undo", "rt.undo", false, s.canUndo, () => editor.chain().focus().undo().run(), "Mod-Z"),
    toggle("redo", "redo", "rt.redo", false, s.canRedo, () => editor.chain().focus().redo().run(), "Mod-Shift-Z"),
  ];
  const headings = n.has("heading");
  const inserts = allowed.components.length > 0 || n.has("table") || n.has("horizontalRule") || picture !== null;
  for (const g of [markGroup, blockGroup]) if (g.length > 0) groups.push(g);

  // The roving stop: the tool last used or focused while it is enabled, else the first enabled one.
  const all = [...(headings ? [{ name: "block", enabled: true }] : []), ...groups.flat().map((g) => ({ name: g.name, enabled: g.enabled })), ...(inserts ? [{ name: "insert", enabled: true }] : []), ...(s.inTable && n.has("table") ? [{ name: "table", enabled: true }] : []), ...historyGroup.map((g) => ({ name: g.name, enabled: g.enabled }))];
  const stop = all.find((x) => x.name === active && x.enabled)?.name ?? all.find((x) => x.enabled)?.name ?? null;
  const tabIndexOf = (name: string) => (name === stop ? 0 : -1);
  const afterMenu = () => requestAnimationFrame(() => requestAnimationFrame(() => editor.commands.focus()));
  const blockLabel = s.level > 0 ? t("rt.heading", { level: s.level }) : s.codeBlock ? t("rt.codeBlock") : t("rt.paragraph");

  const button = (tool: ReturnType<typeof toggle>) => {
    const keys = tool.keys ? shortcut(tool.keys) : null;
    const name = t(tool.key);
    return (
      <button
        key={tool.name}
        type="button"
        className="rt-tool"
        data-rt-item={tool.name}
        tabIndex={tabIndexOf(tool.name)}
        aria-pressed={tool.name === "undo" || tool.name === "redo" ? undefined : tool.pressed}
        aria-label={name}
        aria-keyshortcuts={keys?.aria}
        title={keys ? `${name} (${keys.shown})` : name}
        disabled={!tool.enabled}
        onMouseDown={(e) => e.preventDefault()}
        onFocus={() => setActive(tool.name)}
        onClick={() => {
          setActive(tool.name);
          tool.run();
        }}
      >
        <RichIcon name={tool.icon} />
      </button>
    );
  };

  return (
    <div
      ref={toolbarRef}
      className="rt-toolbar"
      role="toolbar"
      aria-label={t("rt.toolbar", { label })}
      aria-controls={editorId}
      data-testid="rt-toolbar"
      // Beside its tools a press leaves the caret and the chosen words in the text. (Its menus' presses come through here too.)
      onMouseDown={(e) => {
        if (e.target instanceof Element && e.currentTarget.contains(e.target) && !e.target.closest("button")) e.preventDefault();
      }}
      onKeyDown={(e) => {
        const root = toolbarRef.current;
        if (!root || !(e.target instanceof Node) || !root.contains(e.target)) return;
        if (e.key === "Escape") {
          e.preventDefault();
          editor.commands.focus();
          return;
        }
        const list = [...root.querySelectorAll<HTMLElement>("[data-rt-item]")].filter((el) => !el.hasAttribute("disabled"));
        const i = list.findIndex((el) => el === document.activeElement);
        const next = e.key === "ArrowRight" ? (i + 1) % list.length : e.key === "ArrowLeft" ? (i - 1 + list.length) % list.length : e.key === "Home" ? 0 : e.key === "End" ? list.length - 1 : -1;
        if (next < 0 || list.length === 0) return;
        e.preventDefault();
        const target = list[next]!;
        target.focus();
        setActive(target.dataset["rtItem"] ?? null);
      }}
    >
      {headings ? (
        <MenuTrigger>
          <AriaButton className="rt-tool rt-tool-menu rt-block" excludeFromTabOrder={tabIndexOf("block") < 0} onFocus={() => setActive("block")} aria-label={t("rt.blockType", { current: blockLabel })} {...{ "data-rt-item": "block" }}>
            <span className="rt-block-label">{blockLabel}</span>
            <RichIcon name="chevronDown" />
          </AriaButton>
          <Popover className="popover" placement="bottom start" offset={4}>
            <Menu
              className="menu"
              aria-label={t("rt.blockTypeMenu")}
              onAction={(key) => {
                const k = String(key);
                if (k === "p") editor.chain().setParagraph().run();
                else editor.chain().setHeading({ level: Number(k.slice(1)) as (typeof HEADINGS)[number] }).run();
                afterMenu();
              }}
            >
              <MenuItem id="p" className="menu-item">
                {t("rt.paragraph")}
              </MenuItem>
              {HEADINGS.map((level) => (
                <MenuItem key={level} id={`h${level}`} className="menu-item" textValue={t("rt.heading", { level })}>
                  <span className={`rt-menu-heading rt-menu-h${level}`}>{t("rt.heading", { level })}</span>
                </MenuItem>
              ))}
            </Menu>
          </Popover>
        </MenuTrigger>
      ) : null}
      {groups.map((group, gi) => (
        <span key={gi} className="rt-group">
          {(headings || gi > 0) && <span className="rt-separator" role="separator" aria-orientation="vertical" />}
          {group.map(button)}
        </span>
      ))}
      {inserts ? (
        <span className="rt-group">
          <span className="rt-separator" role="separator" aria-orientation="vertical" />
          <MenuTrigger>
            <AriaButton className="rt-tool rt-tool-menu" excludeFromTabOrder={tabIndexOf("insert") < 0} onFocus={() => setActive("insert")} aria-label={t("rt.insert")} {...{ "data-rt-item": "insert" }}>
              <RichIcon name="insert" />
              <span>{t("rt.insertShort")}</span>
            </AriaButton>
            <Popover className="popover" placement="bottom start" offset={4}>
              <Menu
                className="menu"
                aria-label={t("rt.insert")}
                data-testid="rt-insert-menu"
                onAction={(key) => {
                  const k = String(key);
                  if (k === "picture") return void requestAnimationFrame(() => requestAnimationFrame(() => picture?.go()));
                  if (k === "table") editor.chain().focus().insertTable({ rows: 3, cols: 3, withHeaderRow: true }).run();
                  else if (k === "rule") editor.chain().focus().setHorizontalRule().run();
                  else return onInsertComponent(k.slice("component:".length));
                  afterMenu();
                }}
              >
                {allowed.components.map((type) => (
                  <MenuItem key={type} id={`component:${type}`} className="menu-item" textValue={typeLabel(model, type)}>
                    {typeLabel(model, type)}
                  </MenuItem>
                ))}
                {allowed.components.length > 0 && (n.has("table") || n.has("horizontalRule")) ? <Separator className="menu-separator" /> : null}
                {n.has("table") ? (
                  <MenuItem id="table" className="menu-item">
                    {t("rt.table")}
                  </MenuItem>
                ) : null}
                {n.has("horizontalRule") ? (
                  <MenuItem id="rule" className="menu-item">
                    {t("rt.horizontalRule")}
                  </MenuItem>
                ) : null}
                {picture !== null ? (
                  <>
                    {allowed.components.length > 0 || n.has("table") || n.has("horizontalRule") ? <Separator className="menu-separator" /> : null}
                    <MenuItem id="picture" className="menu-item" textValue={t("rt.insert.picture")}>
                      <span className="menu-item-text">
                        <span>{t("rt.insert.picture")}</span>
                        <span className="menu-item-detail">{t("rt.insert.picture.field", { field: picture.label })}</span>
                      </span>
                    </MenuItem>
                  </>
                ) : null}
              </Menu>
            </Popover>
          </MenuTrigger>
        </span>
      ) : null}
      {s.inTable && n.has("table") ? (
        <MenuTrigger>
          <AriaButton className="rt-tool rt-tool-menu" excludeFromTabOrder={tabIndexOf("table") < 0} onFocus={() => setActive("table")} aria-label={t("rt.tableMenu")} {...{ "data-rt-item": "table" }}>
            <RichIcon name="table" />
            <RichIcon name="chevronDown" />
          </AriaButton>
          <Popover className="popover" placement="bottom start" offset={4}>
            <Menu
              className="menu"
              aria-label={t("rt.tableMenu")}
              onAction={(key) => {
                const c = editor.chain().focus();
                switch (String(key)) {
                  case "rowBefore":
                    c.addRowBefore().run();
                    break;
                  case "rowAfter":
                    c.addRowAfter().run();
                    break;
                  case "colBefore":
                    c.addColumnBefore().run();
                    break;
                  case "colAfter":
                    c.addColumnAfter().run();
                    break;
                  case "deleteRow":
                    c.deleteRow().run();
                    break;
                  case "deleteCol":
                    c.deleteColumn().run();
                    break;
                  case "header":
                    c.toggleHeaderRow().run();
                    break;
                  case "deleteTable":
                    c.deleteTable().run();
                    break;
                }
                afterMenu();
              }}
            >
              <MenuItem id="rowBefore" className="menu-item">
                {t("rt.table.rowBefore")}
              </MenuItem>
              <MenuItem id="rowAfter" className="menu-item">
                {t("rt.table.rowAfter")}
              </MenuItem>
              <MenuItem id="colBefore" className="menu-item">
                {t("rt.table.colBefore")}
              </MenuItem>
              <MenuItem id="colAfter" className="menu-item">
                {t("rt.table.colAfter")}
              </MenuItem>
              <MenuItem id="header" className="menu-item">
                {t("rt.table.header")}
              </MenuItem>
              <Separator className="menu-separator" />
              <MenuItem id="deleteRow" className="menu-item">
                {t("rt.table.deleteRow")}
              </MenuItem>
              <MenuItem id="deleteCol" className="menu-item">
                {t("rt.table.deleteCol")}
              </MenuItem>
              <MenuItem id="deleteTable" className="menu-item">
                {t("rt.table.delete")}
              </MenuItem>
            </Menu>
          </Popover>
        </MenuTrigger>
      ) : null}
      {aside}
      <span className="rt-group rt-group-history">
        <span className="rt-separator" role="separator" aria-orientation="vertical" />
        {historyGroup.map(button)}
      </span>
    </div>
  );
}

