// What the `/` menu offers in rich text (docs/spec/13-admin.md#the--menu): the blocks the field allows, the same set the
// toolbar offers (`allowedOf`), each with the Markdown that makes it as you type, then its components. The Markdown is
// TipTap's own input rules, which the field's extensions bring: `## ` a heading, `- ` a bulleted list, `1. ` a numbered
// one, `> ` a quote, ```` ``` ```` code, `---` a line. The hint under the field says the same.
import type { Editor, Range } from "@tiptap/core";
import type { I18n } from "../../i18n/i18n.js";
import { typeLabel, type FormModel } from "../../model/form.js";
import type { SlashItem } from "../slash.js";
import { RichIcon } from "./icons.js";
import type { Allowed } from "./schema.js";

/** An item of the field's own: what it does to the text where the `/` was typed (the query already taken out). */
export interface TextSlashItem extends SlashItem {
  apply: (editor: Editor, range: Range) => void;
}

/** A component type's description in the UI language. */
export function typeDescription(model: FormModel, type: string): string | null {
  return model.labels[`${type}:description`] ?? model.types.get(type)?.description ?? null;
}

export function textSlashItems(allowed: Allowed, model: FormModel, i18n: Pick<I18n, "t">, insertComponent: (type: string) => void): TextSlashItem[] {
  const { t } = i18n;
  const n = allowed.nodes;
  const group = t("slash.inText");
  const run = (editor: Editor, range: Range) => editor.chain().focus().deleteRange(range);
  const out: TextSlashItem[] = [
    {
      id: "paragraph",
      group,
      icon: <span className="slash-glyph">¶</span>,
      label: t("rt.paragraph"),
      hint: null,
      to: null,
      keywords: "text p",
      apply: (e, r) => run(e, r).setParagraph().run(),
    },
  ];
  if (n.has("heading")) {
    for (const level of [2, 3, 4] as const) {
      out.push({
        id: `h${level}`,
        group,
        icon: <span className="slash-glyph">H{level}</span>,
        label: t("rt.heading", { level }),
        hint: t("slash.md.heading", { marks: "#".repeat(level) }),
        to: null,
        keywords: `h${level} title`,
        apply: (e, r) => run(e, r).setHeading({ level }).run(),
      });
    }
  }
  if (n.has("bulletList")) out.push({ id: "bulletList", group, icon: <RichIcon name="bulletList" />, label: t("rt.bulletList"), hint: t("slash.md.bullet"), to: null, keywords: "list ul", apply: (e, r) => run(e, r).toggleBulletList().run() });
  if (n.has("orderedList")) out.push({ id: "orderedList", group, icon: <RichIcon name="orderedList" />, label: t("rt.orderedList"), hint: t("slash.md.ordered"), to: null, keywords: "list ol number", apply: (e, r) => run(e, r).toggleOrderedList().run() });
  if (n.has("blockquote")) out.push({ id: "blockquote", group, icon: <RichIcon name="blockquote" />, label: t("rt.blockquote"), hint: t("slash.md.quote"), to: null, keywords: "blockquote quotation", apply: (e, r) => run(e, r).toggleBlockquote().run() });
  if (n.has("codeBlock")) out.push({ id: "codeBlock", group, icon: <RichIcon name="codeBlock" />, label: t("rt.codeBlock"), hint: t("slash.md.code"), to: null, keywords: "code pre", apply: (e, r) => run(e, r).toggleCodeBlock().run() });
  if (n.has("horizontalRule")) out.push({ id: "horizontalRule", group, icon: <span className="slash-glyph">—</span>, label: t("rt.horizontalRule"), hint: t("slash.md.rule"), to: null, keywords: "divider rule hr line", apply: (e, r) => run(e, r).setHorizontalRule().run() });
  if (n.has("table")) out.push({ id: "table", group, icon: <RichIcon name="table" />, label: t("rt.table"), hint: t("slash.table"), to: null, keywords: "grid", apply: (e, r) => run(e, r).insertTable({ rows: 3, cols: 3, withHeaderRow: true }).run() });
  for (const type of allowed.components) {
    out.push({
      id: `component:${type}`,
      group,
      icon: <RichIcon name="insert" />,
      label: typeLabel(model, type),
      hint: typeDescription(model, type),
      to: null,
      keywords: `${type.toLowerCase()} component`,
      apply: (e, r) => {
        run(e, r).run();
        insertComponent(type);
      },
    });
  }
  return out;
}

/** The hint under a rich-text field: `/` and the Markdown its blocks take, as far as it allows them. */
export function markdownHint(allowed: Allowed, i18n: Pick<I18n, "t" | "list">): string {
  const { t } = i18n;
  const n = allowed.nodes;
  const parts = [
    n.has("heading") ? t("slash.hint.heading") : null,
    n.has("bulletList") ? t("slash.hint.bullet") : null,
    n.has("orderedList") ? t("slash.hint.ordered") : null,
    n.has("blockquote") ? t("slash.hint.quote") : null,
    n.has("horizontalRule") ? t("slash.hint.rule") : null,
  ].filter((p): p is string => p !== null);
  return parts.length > 0 ? t("slash.hint.withMarkdown", { markdown: i18n.list(parts) }) : t("slash.hint.slash");
}
