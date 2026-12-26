// A link in rich text (docs/spec/13-admin.md#rich-text): internal (an entry through the entry picker, with Create new)
// or external (an address, checked with `isSafeHref`, as the core checks it), with an optional title and the choice of
// a new tab. Opened from the toolbar, Mod-K or the link bar under the toolbar; edits or removes the link around the
// cursor, or adds one to the selected text (or to text typed here when nothing is selected).
import { useId, useState } from "react";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import { isSafeHref } from "@aronia-cms/richtext";
import { Button } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { typeLabel } from "../../model/form.js";
import { useForm } from "../context.js";
import { EntryPicker } from "../Picker.js";
import type { LinkRef } from "./schema.js";

/** A link mark's attributes, as the format has them. */
export type LinkAttrs =
  | { kind: "external"; href: string; title?: string | undefined; newTab?: boolean | undefined; ref?: undefined; anchor?: undefined; query?: undefined }
  | { kind: "internal"; ref: LinkRef; title?: string | undefined; newTab?: boolean | undefined; anchor?: string | undefined; query?: string | undefined; href?: undefined };

export function linkName(link: LinkAttrs, untitled: string): string {
  if (link.kind === "external") return link.href;
  const query = typeof link.query === "string" && link.query.length > 0 ? `?${link.query}` : "";
  const anchor = typeof link.anchor === "string" && link.anchor.length > 0 ? `#${link.anchor}` : "";
  return (link.ref.sys?.title ?? untitled) + query + anchor;
}

export function LinkDialog({
  isOpen,
  onOpenChange,
  current,
  needsText,
  targets,
  onApply,
  onRemove,
}: {
  isOpen: boolean;
  onOpenChange: (open: boolean) => void;
  /** The link the cursor is in, when editing one. */
  current: LinkAttrs | null;
  /** Nothing is selected: the dialog asks for the link's text too. */
  needsText: boolean;
  /** The entry types an internal link may point at (those with an address). */
  targets: readonly string[];
  onApply: (link: LinkAttrs, text: string | null) => void;
  onRemove: () => void;
}) {
  return (
    <ModalOverlay className="modal-overlay" isOpen={isOpen} onOpenChange={onOpenChange} isDismissable>
      <Modal className="modal">
        <Dialog className="dialog" data-testid="link-dialog">
          {({ close }) => (
            <LinkForm
              current={current}
              needsText={needsText}
              targets={targets}
              onCancel={close}
              onApply={(link, text) => {
                close();
                onApply(link, text);
              }}
              onRemove={() => {
                close();
                onRemove();
              }}
            />
          )}
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}

function LinkForm({
  current,
  needsText,
  targets,
  onCancel,
  onApply,
  onRemove,
}: {
  current: LinkAttrs | null;
  needsText: boolean;
  targets: readonly string[];
  onCancel: () => void;
  onApply: (link: LinkAttrs, text: string | null) => void;
  onRemove: () => void;
}) {
  const { t } = useI18n();
  const ctx = useForm();
  const [kind, setKind] = useState<"internal" | "external">(current?.kind ?? "internal");
  const [href, setHref] = useState(current?.kind === "external" ? current.href : "");
  const [ref, setRef] = useState<LinkRef | null>(current?.kind === "internal" ? current.ref : null);
  const [title, setTitle] = useState(current?.title ?? "");
  const [anchor, setAnchor] = useState(current?.kind === "internal" ? (current.anchor ?? "") : "");
  const [query, setQuery] = useState(current?.kind === "internal" ? (current.query ?? "") : "");
  const [newTab, setNewTab] = useState(current?.newTab === true);
  const [text, setText] = useState("");
  const [picking, setPicking] = useState(false);
  const name = useId();
  const hrefId = useId();
  const anchorId = useId();
  const titleId = useId();
  const textId = useId();
  const errorId = useId();
  const trimmed = href.trim();
  const unsafe = kind === "external" && trimmed.length > 0 && !isSafeHref(trimmed);
  const valid = (kind === "external" ? trimmed.length > 0 && !unsafe : ref !== null) && (!needsText || text.trim().length > 0);
  const refType = ref?.type;
  const apply = () => {
    if (!valid) return;
    // Attributes the other kind or an earlier value had are cleared with undefined: TipTap's setMark keeps old attrs.
    const titleValue = title.trim().length > 0 ? title.trim() : undefined;
    const newTabValue = newTab ? true : undefined;
    const link: LinkAttrs =
      kind === "internal"
        ? { kind: "internal", ref: ref!, title: titleValue, newTab: newTabValue, anchor: anchor.length > 0 ? anchor : undefined, query: query.length > 0 ? query : undefined, href: undefined }
        : { kind: "external", href: trimmed, title: titleValue, newTab: newTabValue, ref: undefined, anchor: undefined, query: undefined };
    onApply(link, needsText ? text.trim() : null);
  };
  return (
    <form
      className="rt-link-form"
      onSubmit={(e) => {
        e.preventDefault();
        apply();
      }}
    >
      <Heading slot="title" className="dialog-title">
        {current ? t("rt.link.editTitle") : t("rt.link.addTitle")}
      </Heading>
      {needsText ? (
        <div className="field">
          <label className="field-label" htmlFor={textId}>
            {t("rt.link.text")}
          </label>
          <input id={textId} className="input" value={text} onChange={(e) => setText(e.target.value)} autoFocus />
        </div>
      ) : null}
      <div className="radios radios-inline" role="radiogroup" aria-label={t("rt.link.kind")}>
        <label className="radio">
          <input type="radio" name={name} checked={kind === "internal"} onChange={() => setKind("internal")} />
          <span>{t("editor.link.internal")}</span>
        </label>
        <label className="radio">
          <input type="radio" name={name} checked={kind === "external"} onChange={() => setKind("external")} />
          <span>{t("editor.link.external")}</span>
        </label>
      </div>
      {kind === "internal" ? (
        <div className="ref-editor rt-link-target" data-testid="link-target">
          {ref ? (
            <span className="ref-chip" title={ref.id}>
              <span className="ref-title">{ref.sys?.title ?? ctx.titles.get(ref.id)?.title ?? t("entry.untitled")}</span>
              {refType ? <span className="chip">{typeLabel(ctx.model, refType)}</span> : null}
            </span>
          ) : (
            <span className="muted">{t("editor.ref.none")}</span>
          )}
          <Button size="sm" onPress={() => setPicking(true)}>
            {ref ? t("editor.ref.change") : t("editor.ref.choose")}
          </Button>
          {ref ? (
            <div className="field">
              <label className="field-label" htmlFor={anchorId}>
                {t("editor.link.anchor")}
              </label>
              <input id={anchorId} className="input" value={anchor} onChange={(e) => setAnchor(e.target.value)} />
            </div>
          ) : null}
        </div>
      ) : (
        <div className="field">
          <label className="field-label" htmlFor={hrefId}>
            {t("editor.link.href")}
          </label>
          <input
            id={hrefId}
            className="input"
            type="url"
            spellCheck={false}
            value={href}
            aria-invalid={unsafe || undefined}
            aria-describedby={unsafe ? errorId : undefined}
            onChange={(e) => setHref(e.target.value)}
            autoFocus={!needsText}
          />
          {unsafe ? (
            <p className="field-local-error" id={errorId} role="alert">
              {t("rt.link.unsafe")}
            </p>
          ) : null}
        </div>
      )}
      <div className="field">
        <label className="field-label" htmlFor={titleId}>
          {t("rt.link.title")}
        </label>
        <input id={titleId} className="input" value={title} onChange={(e) => setTitle(e.target.value)} />
      </div>
      <label className="radio">
        <input type="checkbox" checked={newTab} onChange={(e) => setNewTab(e.target.checked)} />
        <span>{t("rt.link.newTab")}</span>
      </label>
      <div className="dialog-actions">
        {current ? (
          <Button variant="danger" onPress={onRemove} className="rt-link-remove">
            {t("rt.link.remove")}
          </Button>
        ) : null}
        <Button onPress={onCancel}>{t("common.cancel")}</Button>
        <Button variant="primary" type="submit" isDisabled={!valid}>
          {t("rt.link.apply")}
        </Button>
      </div>
      <EntryPicker
        isOpen={picking}
        onOpenChange={setPicking}
        targets={targets}
        model={ctx.model}
        changeset={ctx.changeset}
        site={ctx.site ?? undefined}
        reference={{ site: ctx.site, required: false }}
        title={t("editor.link.pickTitle")}
        onPick={(entry) => {
          ctx.titles.remember(entry.id, { title: entry.title, type: entry.type, url: entry.url ?? null });
          setRef({ id: entry.id, type: entry.type, sys: { title: entry.title, url: entry.url ?? null } });
          setAnchor("");
          setQuery("");
          setKind("internal");
        }}
      />
    </form>
  );
}
