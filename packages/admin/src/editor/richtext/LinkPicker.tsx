// The link picker (docs/spec/13-admin.md#rich-text): one box that finds a page or takes an address, for the words chosen
// in the text, which stay marked while it is open (chosenWords.ts). Choosing a page or an address links them at once.
// With the caret in a link it says where the link leads, and changes or removes it. An address is checked with
// `isSafeHref`, as the core checks it. Under Options: a new tab, an anchor on the page, a title, and the link's text
// where no words were chosen. It stands beside the words, and on a phone is a sheet from the bottom, over the keyboard.
import { keepPreviousData, useQuery } from "@tanstack/react-query";
import { useCallback, useEffect, useId, useLayoutEffect, useRef, useState, type ReactNode } from "react";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import { isSafeHref } from "@aronia-cms/richtext";
import { useAccess, useApp, useSite } from "../../app.js";
import { Icon } from "../../components/icons.js";
import { ProblemNotice } from "../../components/Problem.js";
import { SharedOnlyChip, sharedOnly, useAddToChangeset } from "../../components/sharedDraft.js";
import { Button, EntryStatusBadge } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { typeLabel } from "../../model/form.js";
import { useDrawer } from "../../pages/preview/FieldSurface.js";
import { EDGE, GAP, type Box } from "../../pages/preview/fieldPlacement.js";
import { useVisible } from "../../pages/preview/useVisible.js";
import { creatableTypes } from "../CreateEntry.js";
import { useForm } from "../context.js";
import { useEntryTitle } from "../entryTitle.js";
import { EntryPicker } from "../Picker.js";
import { slashMove } from "../slash.js";
import { entryLinkAttrs, ENTRY_LINK_MAX_QUERY, readEntryTitle, searchEntryLinks, type EntryLink } from "./entryLinks.js";
import type { ChosenWords } from "./chosenWords.js";
import { RichIcon } from "./icons.js";
import type { LinkRef } from "./schema.js";

/** A link mark's attributes, as the format has them. */
export type LinkAttrs =
  | { kind: "external"; href: string; title?: string | undefined; newTab?: boolean | undefined; ref?: undefined; anchor?: undefined; query?: undefined }
  | { kind: "internal"; ref: LinkRef; title?: string | undefined; newTab?: boolean | undefined; anchor?: string | undefined; query?: string | undefined; href?: undefined };

const present = (value: string | undefined): value is string => typeof value === "string" && value.length > 0;

/** Where a link leads, by name: an address, or the entry's title (the one read with the link, else read by its id). */
export function LinkTarget({ link }: { link: LinkAttrs }) {
  const { t } = useI18n();
  const read = useEntryTitle(link.kind === "external" || link.ref.sys?.title ? null : link.ref.id);
  if (link.kind === "external") return <>{link.href}</>;
  return <>{(link.ref.sys?.title ?? read ?? t("entry.untitled")) + (present(link.query) ? `?${link.query}` : "") + (present(link.anchor) ? `#${link.anchor}` : "")}</>;
}

/**
 * The address typed in the box, or null for words to search for. `sure`: it can't be anything else (a scheme, a path);
 * "example.org" may be a title too, so it is offered after what the search finds.
 */
export function typedAddress(text: string): { href: string; sure: boolean } | null {
  const typed = text.trim();
  if (typed.length === 0 || /\s/.test(typed)) return null;
  if (/^([a-z][a-z0-9+.-]*:|[/\\#?]|\.\.?\/)/i.test(typed)) return { href: typed, sure: true };
  if (/^[^@/]+@[^@/]+\.[a-z]{2,}$/i.test(typed)) return { href: `mailto:${typed}`, sure: true };
  if (/^www\./i.test(typed)) return { href: `https://${typed}`, sure: true };
  if (/^[\p{L}\p{N}-]+(\.[\p{L}\p{N}-]+)*\.\p{L}{2,}([/?#].*)?$/u.test(typed)) return { href: `https://${typed}`, sure: false };
  return null;
}

type Choice = { kind: "address"; href: string } | { kind: "entry"; entry: EntryLink };

/** The words in a heading: no longer than a line or two. */
const short = (text: string) => (text.length > 60 ? `${text.slice(0, 59).trimEnd()}…` : text);

export interface LinkPickerProps {
  /** What it links, or null while it is closed. */
  words: ChosenWords | null;
  /** The entry types a link may point at (those with an address). */
  targets: readonly string[];
  /** Where the words are drawn, which it stands beside. */
  anchor: () => Box | null;
  /** Closed in any way: chosen, removed, Escape, Close, a press outside. */
  onClose: () => void;
  /** It is gone from the page, so the text can take the focus: nothing holds it in the picker any more. */
  onClosed: () => void;
  /** The link, and the text to put in where no words were chosen. */
  onApply: (link: LinkAttrs, text: string) => void;
  onRemove: () => void;
}

export function LinkPicker({ words, targets, anchor, onClose, onClosed, onApply, onRemove }: LinkPickerProps) {
  const sheet = useDrawer();
  // Its last words stay on it while it closes.
  const last = useRef(words);
  if (words !== null) last.current = words;
  const closed = useRef(onClosed);
  closed.current = onClosed;
  const open = useRef(false);
  open.current = words !== null;
  // Strict mode takes effects down once while it is open.
  const gone = useCallback(() => {
    if (!open.current) closed.current();
  }, []);
  return (
    <ModalOverlay className="link-picker-overlay" isOpen={words !== null} onOpenChange={(open) => !open && onClose()} isDismissable data-sheet={sheet ? "" : undefined}>
      <Modal className="link-picker-place">
        <Dialog className="link-picker" data-testid="link-picker">
          {last.current ? (
            <Placed sheet={sheet} anchor={anchor}>
              <Picker words={last.current} targets={targets} gone={gone} onClose={onClose} onApply={onApply} onRemove={onRemove} />
            </Placed>
          ) : null}
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}

/** The height at the top of a phone that the admin's header takes: words scrolled there would be behind it. */
const HEADER = 100;

/** Puts the picker under the words, or over them where there is more room; on a phone on the bottom, above the keyboard. */
function Placed({ sheet, anchor, children }: { sheet: boolean; anchor: () => Box | null; children: ReactNode }) {
  const inner = useRef<HTMLDivElement>(null);
  const visible = useVisible();
  const at = useRef(anchor);
  at.current = anchor;
  useLayoutEffect(() => {
    const el = inner.current?.closest<HTMLElement>(".link-picker-place");
    if (!el) return;
    const set = (values: { [name: string]: number | null }) => {
      for (const [name, value] of Object.entries(values)) {
        if (value === null) el.style.removeProperty(name);
        else el.style.setProperty(name, `${Math.round(value)}px`);
      }
    };
    if (sheet) {
      set({ left: 0, right: 0, top: null, bottom: visible.under, "max-height": Math.max(160, visible.height - 2 * EDGE) });
      return;
    }
    const width = document.documentElement.clientWidth || window.innerWidth;
    const words = at.current() ?? { left: width / 2, right: width / 2, top: visible.height / 3, bottom: visible.height / 3 };
    const under = visible.height - words.bottom - GAP - EDGE;
    const over = words.top - GAP - EDGE;
    const below = under >= 440 || under >= over;
    set({
      left: Math.max(EDGE, Math.min(words.left, width - el.offsetWidth - EDGE)),
      right: null,
      // Over the words it grows upwards, and never over them.
      top: below ? words.bottom + GAP : null,
      bottom: below ? null : window.innerHeight - words.top + GAP,
      "max-height": Math.max(160, below ? under : over),
    });
  }, [sheet, visible]);
  useEffect(() => {
    const el = inner.current?.closest<HTMLElement>(".link-picker-place");
    if (!sheet || !el) return;
    // The page scrolls behind the sheet until the words stand over it, and again when the sheet grows with what it found.
    let room = 0;
    const show = () => {
      const words = at.current();
      if (!words) return;
      const top = window.innerHeight - visible.under - el.offsetHeight;
      const by = Math.min(words.bottom + 2 * GAP - top, words.top - HEADER);
      if (by <= 0) return;
      // Words at the end of the page have nothing below them to scroll by: the page gets that room while the sheet is open.
      const page = document.documentElement;
      const missing = Math.ceil(by - (page.scrollHeight - window.innerHeight - window.scrollY));
      if (missing > 0) document.body.style.setProperty("padding-bottom", `${(room += missing)}px`);
      window.scrollBy(0, by);
    };
    show();
    const grown = new ResizeObserver(show);
    grown.observe(el);
    return () => {
      grown.disconnect();
      document.body.style.removeProperty("padding-bottom");
    };
  }, [sheet, visible]);
  return (
    <div ref={inner} className="link-picker-inner">
      {children}
    </div>
  );
}

function useSettled(value: string, ms: number): string {
  const [settled, setSettled] = useState(value);
  useEffect(() => {
    const timer = setTimeout(() => setSettled(value), ms);
    return () => clearTimeout(timer);
  }, [value, ms]);
  return settled;
}

function Picker({ words, targets, gone, onClose, onApply, onRemove }: { words: ChosenWords; targets: readonly string[]; gone: () => void } & Pick<LinkPickerProps, "onClose" | "onApply" | "onRemove">) {
  const { t } = useI18n();
  const { api } = useApp();
  const ctx = useForm();
  const access = useAccess();
  const { sites, ready } = useSite();
  const current = words.link;
  const first = current?.kind === "external" ? current.href : "";
  const [text, setText] = useState(first);
  const [active, setActive] = useState<number | null>(null);
  const [title, setTitle] = useState(current?.title ?? "");
  const [anchor, setAnchor] = useState(current?.anchor ?? "");
  const [anchorTyped, setAnchorTyped] = useState(false);
  const [newTab, setNewTab] = useState(current?.newTab === true);
  const [label, setLabel] = useState("");
  const [optionsOpen, setOptionsOpen] = useState(title !== "" || anchor !== "" || newTab);
  const [creating, setCreating] = useState(false);
  const [busy, setBusy] = useState(false);
  const box = useRef<HTMLInputElement>(null);
  const alive = useRef(true);
  const ids = useId();
  const id = (name: string) => `${ids}-${name}`;
  useEffect(() => {
    alive.current = true;
    // The address there is, to type over.
    box.current?.select();
    return () => {
      alive.current = false;
    };
  }, []);
  // In the step that takes the picker away: later, and the overlay has given the focus back itself, with the caret at the start.
  useLayoutEffect(() => gone, [gone]);

  const typed = text.trim();
  const changed = typed !== first;
  const address = changed ? typedAddress(typed) : null;
  const unsafe = address !== null && !isSafeHref(address.href);
  // An address that is one for sure isn't searched for; neither is the one the link has.
  const query = address?.sure === true || !changed ? "" : typed.slice(0, ENTRY_LINK_MAX_QUERY);
  const q = useSettled(query, 250);
  const found = useQuery({
    queryKey: ["link-picker", targets, ctx.changeset, ctx.site, q],
    queryFn: ({ signal }) => searchEntryLinks(api, { types: targets, site: ctx.site, changeset: ctx.changeset }, q, signal),
    placeholderData: keepPreviousData,
  });
  const waiting = q !== query || found.isPending || found.isPlaceholderData;
  const entries = address?.sure === true ? [] : (found.data ?? []).map((entry): Choice => ({ kind: "entry", entry }));
  const typedChoice: Choice[] = address !== null && !unsafe ? [{ kind: "address", href: address.href }] : [];
  const choices = address?.sure === true ? typedChoice : [...entries, ...typedChoice];
  // Something typed makes its first answer the one Enter takes; with nothing typed Enter takes none until an arrow does.
  const chosen = active !== null ? Math.min(active, choices.length - 1) : query.length > 0 || address !== null ? Math.min(0, choices.length - 1) : -1;

  const options = () => ({ title: title.trim() || undefined, newTab: newTab || undefined });
  const apply = (link: LinkAttrs, name: string) => {
    onClose();
    onApply(link, label.trim() || name);
  };
  const toAddress = (href: string) => apply({ kind: "external", href, ...options() }, href);
  const adding = useAddToChangeset(ctx.changeset);
  const toEntry = async (entry: EntryLink) => {
    if (busy) return;
    setBusy(true);
    // An entry that is only in the shared draft goes into the changeset first, or the link wouldn't publish with it.
    const held = !sharedOnly(entry, ctx.changeset) || (await adding.add(entry.id));
    const name = held ? await readEntryTitle(api, ctx, entry) : null;
    // Closed meanwhile: the link isn't wanted any more.
    if (!alive.current) return;
    setBusy(false);
    if (!held) return;
    ctx.titles.remember(entry.id, { title: name, type: entry.type, url: entry.url });
    const same = current?.kind === "internal" && current.ref.id === entry.id ? current : null;
    // Another page has other anchors: the old one goes unless it was typed for this one.
    apply({ ...entryLinkAttrs(entry, name), ...options(), anchor: (anchorTyped || same ? anchor.trim() : "") || undefined, query: same?.query } as LinkAttrs, name ?? entry.url ?? t("entry.untitled"));
  };
  const choose = (choice: Choice) => (choice.kind === "address" ? toAddress(choice.href) : void toEntry(choice.entry));
  /** Enter in the box, or in an option: what the list has active, else the options on the link there is. */
  const submit = () => {
    const choice = choices[chosen];
    if (choice) {
      if (choice.kind === "address" || !waiting) choose(choice);
    } else if (current && !changed) save();
  };
  const save = () => {
    if (current?.kind === "external") apply({ kind: "external", href: current.href, ...options() }, "");
    else if (current) apply({ kind: "internal", ref: current.ref, ...options(), anchor: anchor.trim() || undefined, query: current.query }, "");
  };

  const reference = { site: ctx.site, required: false };
  const mayCreate = creatableTypes(ctx.model, targets, access.data, reference, sites, ready).length > 0;
  const listed = choices.length > 0 && !unsafe;
  const named = short(words.text.trim());
  return (
    <>
    <form
      onSubmit={(e) => {
        e.preventDefault();
        // The form is drawn inside the entry's, which has a submit of its own.
        e.stopPropagation();
        submit();
      }}
      // A browser sends a form of several text inputs with Enter only when it has a submit button, and it has one for a link's options alone.
      onKeyDown={(e) => {
        if (e.key !== "Enter" || e.nativeEvent.isComposing || !(e.target instanceof HTMLInputElement) || e.target.type === "checkbox") return;
        e.preventDefault();
        submit();
      }}
    >
      <header className="link-picker-head">
        <Heading slot="title" className="link-picker-title">
          {current ? (
            <>
              {t("rt.link.leadsTo", { text: named })} <strong>
                <LinkTarget link={current} />
              </strong>
            </>
          ) : named ? (
            t("rt.link.words", { text: named })
          ) : (
            t("rt.link.addTitle")
          )}
        </Heading>
        <Button variant="quiet" size="sm" className="link-picker-close" aria-label={t("common.close")} onPress={onClose}>
          <Icon name="close" />
        </Button>
        {current ? (
          <Button
            size="sm"
            className="link-picker-remove"
            onPress={() => {
              onClose();
              onRemove();
            }}
          >
            <RichIcon name="unlink" />
            {t("rt.link.remove")}
          </Button>
        ) : named ? null : (
          <p className="link-picker-note">{t("rt.link.noWords")}</p>
        )}
      </header>
      <div className="link-picker-find">
        <label className="field-label" htmlFor={id("box")}>
          {current ? t("rt.link.change") : t("rt.link.find")}
        </label>
        <input
          ref={box}
          id={id("box")}
          className="input"
          autoFocus
          type="text"
          role="combobox"
          aria-expanded={listed}
          aria-controls={id("list")}
          aria-autocomplete="list"
          aria-activedescendant={listed && chosen >= 0 ? id(`choice-${chosen}`) : undefined}
          aria-invalid={unsafe || undefined}
          aria-describedby={unsafe ? id("unsafe") : undefined}
          autoComplete="off"
          autoCapitalize="none"
          spellCheck={false}
          enterKeyHint="done"
          placeholder={t("rt.link.findHint")}
          value={text}
          onChange={(e) => {
            setText(e.target.value);
            setActive(null);
          }}
          onKeyDown={(e) => {
            if ((e.key !== "ArrowDown" && e.key !== "ArrowUp") || choices.length === 0) return;
            e.preventDefault();
            const next = chosen < 0 ? (e.key === "ArrowDown" ? 0 : choices.length - 1) : slashMove(e.key, chosen, choices.length);
            if (next === null) return;
            setActive(next);
            document.getElementById(id(`choice-${next}`))?.scrollIntoView?.({ block: "nearest" });
          }}
        />
        {unsafe ? (
          <p className="field-local-error" id={id("unsafe")} role="alert">
            {t("rt.link.unsafe")}
          </p>
        ) : null}
      </div>
      {found.isError && address?.sure !== true ? <ProblemNotice error={found.error} /> : null}
      {adding.error ? <ProblemNotice error={adding.error.error} /> : null}
      <p className="link-picker-status" role="status" data-shown={!listed && !unsafe && !found.isError ? "" : undefined}>
        {busy ? t("at.linking") : waiting && !listed ? t("at.searching") : listed ? t("rt.link.found", { count: choices.length }) : unsafe || found.isError ? "" : t("at.none")}
      </p>
      <ul className="link-picker-list" role="listbox" id={id("list")} aria-label={t("picker.results")} aria-busy={waiting || busy} hidden={!listed}>
        {choices.map((choice, i) => (
          <li
            key={choice.kind === "address" ? "address" : choice.entry.id}
            id={id(`choice-${i}`)}
            role="option"
            aria-selected={i === chosen}
            tabIndex={-1}
            className="link-picker-choice"
            data-active={i === chosen ? "" : undefined}
            // The focus stays in the box, whose arrows drive the list.
            onMouseDown={(e) => e.preventDefault()}
            onClick={() => choose(choice)}
          >
            {choice.kind === "address" ? (
              <>
                <RichIcon name="link" />
                <span className="link-picker-name">{t("rt.link.toThis", { href: choice.href })}</span>
              </>
            ) : (
              <>
                <Icon name="file" />
                <span className="link-picker-name">{choice.entry.title?.trim() ? choice.entry.title : t("entry.untitled")}</span>
                <span className="link-picker-where">
                  {typeLabel(ctx.model, choice.entry.type)}
                  {choice.entry.url ? ` · ${choice.entry.url}` : ""}
                </span>
                {choice.entry.status === "unpublished" || sharedOnly(choice.entry, ctx.changeset) ? (
                  <span className="link-picker-badges">
                    {choice.entry.status === "unpublished" ? <EntryStatusBadge status={choice.entry.status} /> : null}
                    {sharedOnly(choice.entry, ctx.changeset) ? (
                      <>
                        <SharedOnlyChip />
                        <span>{t("shared.addThenChoose")}</span>
                      </>
                    ) : null}
                  </span>
                ) : null}
              </>
            )}
          </li>
        ))}
      </ul>
      <details className="link-picker-options" open={optionsOpen} onToggle={(e) => setOptionsOpen(e.currentTarget.open)}>
        <summary>{t("rt.link.options")}</summary>
        <div className="link-picker-fields">
          <label className="radio">
            <input type="checkbox" checked={newTab} onChange={(e) => setNewTab(e.target.checked)} />
            <span>{t("rt.link.newTab")}</span>
          </label>
          {current === null && !named ? (
            <div className="field">
              <label className="field-label" htmlFor={id("label")}>
                {t("rt.link.text")}
              </label>
              <input id={id("label")} className="input" value={label} onChange={(e) => setLabel(e.target.value)} />
            </div>
          ) : null}
          {address === null && !(current?.kind === "external" && !changed) ? (
            <div className="field">
              <label className="field-label" htmlFor={id("anchor")}>
                {t("editor.link.anchor")}
              </label>
              <input
                id={id("anchor")}
                className="input"
                spellCheck={false}
                autoCapitalize="none"
                value={anchor}
                onChange={(e) => {
                  setAnchor(e.target.value);
                  setAnchorTyped(true);
                }}
              />
            </div>
          ) : null}
          <div className="field">
            <label className="field-label" htmlFor={id("title")}>
              {t("rt.link.title")}
            </label>
            <input id={id("title")} className="input" value={title} onChange={(e) => setTitle(e.target.value)} />
          </div>
          {current ? (
            <Button size="sm" variant="primary" className="link-picker-save" onPress={save}>
              {t("rt.link.save")}
            </Button>
          ) : null}
        </div>
      </details>
      {mayCreate ? (
        <Button size="sm" variant="quiet" icon="plus" className="link-picker-create" onPress={() => setCreating(true)}>
          {t("picker.create.open")}
        </Button>
      ) : null}
    </form>
      <EntryPicker
        isOpen={creating}
        onOpenChange={setCreating}
        start="create"
        targets={targets}
        model={ctx.model}
        changeset={ctx.changeset}
        site={ctx.site ?? undefined}
        reference={reference}
        title={t("editor.link.pickTitle")}
        onPick={(entry) => void toEntry({ id: entry.id, type: entry.type, title: entry.title, url: entry.url ?? null })}
      />
    </>
  );
}
