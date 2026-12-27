// Global search (docs/spec/13-admin.md#structure): Ctrl/Cmd-K anywhere opens a command palette. Typing searches the
// entries of the tab's layer (entries.search, drafts included) and lists each with its type, status and address; a
// pasted site address or path (`/about`, `https://www.example.com/about`) offers to open the page published there (the
// core resolves it, entries.get takes a path or URL wherever it takes an entry); it also offers quick actions (new
// entry of a type, go to a section) and the entries this person opened last in this browser, each in the layer it was
// opened in (model/recent.ts), and Ask the assistant where it is on (M22). It is a combobox over a listbox (WAI-ARIA): arrows move the active option, Enter takes
// it, Escape closes. The shortcut is Cmd-K on a Mac and Ctrl-K elsewhere.
import { useQuery } from "@tanstack/react-query";
import { useNavigate } from "@tanstack/react-router";
import { useCallback, useEffect, useId, useMemo, useRef, useState, type KeyboardEvent, type ReactNode } from "react";
import { Button as AriaButton, Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import { describeProblem } from "../api.js";
import { mayRun, useAccess, useApp, useSessionInfo, useSite, useWorkingIn } from "../app.js";
import { siteLabelOf } from "../model/site.js";
import { useI18n } from "../i18n/i18n.js";
import type { PlainKey } from "../i18n/types.js";
import { creationTarget, type CreationPlace, type CreationSite } from "../model/create.js";
import { typeLabel, type FormModel, type TypeDef } from "../model/form.js";
import { readRecent } from "../model/recent.js";
import { useContentModel, useSiteLocale } from "../pages/content/ContentLayout.js";
import { useAssistantIfAny } from "../assistant/AssistantProvider.js";
import { NewEntryDialog } from "../pages/content/NewEntry.js";
import { asNoun } from "../pages/content/parts.js";
import { Icon, type IconName } from "./icons.js";
import { SECTIONS } from "./sections.js";
import { EntryStatusBadge } from "./ui.js";

/** Whether the browser runs on a Mac (or an iPhone or iPad), where shortcuts take Cmd rather than Ctrl. */
export function isMac(): boolean {
  if (typeof navigator === "undefined") return false;
  const data = (navigator as Navigator & { userAgentData?: { platform?: string } }).userAgentData;
  return /Mac|iPhone|iPad/.test(data?.platform ?? navigator.platform);
}

/** Whether a key press opens the palette: Cmd-K on a Mac, Ctrl-K elsewhere (never both, nor with Alt or Shift). */
export function isPaletteKey(event: Pick<globalThis.KeyboardEvent, "key" | "ctrlKey" | "metaKey" | "altKey" | "shiftKey">, mac: boolean): boolean {
  const mod = mac ? event.metaKey && !event.ctrlKey : event.ctrlKey && !event.metaKey;
  return mod && !event.altKey && !event.shiftKey && event.key.toLowerCase() === "k";
}

/** Whether the text is a site address or a path to open rather than words to search for. */
export function isAddress(text: string): boolean {
  return /^(https?:\/\/\S+|\/\S*)$/i.test(text.trim());
}


interface Option {
  id: string;
  group: "address" | "results" | "recent" | "assistant" | "actions" | "sections";
  label: string;
  icon: IconName;
  detail?: ReactNode;
  /** The words a screen reader hears beyond the label (type, status, address). */
  description?: string;
  run: () => void | Promise<void>;
}

/**
 * The types New … offers: entries and top-level pages that creationTarget says may be created for `place` (in the
 * switcher's site when possible, in the only possible site, or asking in the create step).
 */
function quickTypes(model: FormModel | null, place: CreationPlace, sites: readonly CreationSite[]): TypeDef[] {
  if (!model) return [];
  return [...model.types.values()].filter(
    (type) =>
      type.kind !== "component" &&
      !type.singleton &&
      type.assetKind === null &&
      (!type.tree || type.parentTypes === null) &&
      creationTarget({ type, place, sites }).offered,
  );
}

function useDebounced(value: string, ms: number): string {
  const [debounced, setDebounced] = useState(value);
  useEffect(() => {
    const timer = setTimeout(() => setDebounced(value), ms);
    return () => clearTimeout(timer);
  }, [value, ms]);
  return debounced;
}

/** The panel's search button: it opens the palette, as Ctrl/Cmd-K does from anywhere. */
export function SearchButton({ onPress }: { onPress: () => void }) {
  const { t } = useI18n();
  const mac = isMac();
  return (
    <button type="button" className="search-button" onClick={onPress} aria-keyshortcuts={mac ? "Meta+K" : "Control+K"} data-testid="search-button">
      <Icon name="search" />
      <span className="search-button-label">{t("palette.open")}</span>
      <kbd className="search-button-key" aria-hidden="true">
        {mac ? "⌘K" : "Ctrl K"}
      </kbd>
    </button>
  );
}

/** The palette, opened by the frame's search button and with Ctrl/Cmd-K from anywhere. */
export function CommandPalette({ isOpen, onOpenChange, initialText = "" }: { isOpen: boolean; onOpenChange: (open: boolean) => void; initialText?: string }) {
  const { t } = useI18n();
  const [creating, setCreating] = useState<TypeDef | null>(null);
  const { site, scope } = useSite();
  const { changeset } = useWorkingIn();
  const mac = isMac();
  useEffect(() => {
    // A shortcut handled below it wins: Mod-K in the rich-text editor is its link picker (ProseMirror prevents the
    // default when its keymap takes a key).
    const onKey = (event: globalThis.KeyboardEvent) => {
      if (event.defaultPrevented) return;
      if (isPaletteKey(event, mac)) {
        event.preventDefault();
        onOpenChange(true);
      }
    };
    document.addEventListener("keydown", onKey);
    return () => document.removeEventListener("keydown", onKey);
  }, [mac, onOpenChange]);
  return (
    <>
      <ModalOverlay className="modal-overlay palette-overlay" isOpen={isOpen} onOpenChange={onOpenChange} isDismissable>
        <Modal className="modal palette-modal">
          <Dialog className="dialog palette" aria-label={t("palette.title")} data-testid="palette">
            {({ close }) => (
              <PaletteBody
                initialText={initialText}
                site={site}
                scope={scope}
                changeset={changeset}
                onClose={close}
                onCreate={(type) => {
                  close();
                  setCreating(type);
                }}
              />
            )}
          </Dialog>
        </Modal>
      </ModalOverlay>
      {creating ? <QuickCreate type={creating} site={scope} changeset={changeset} onClose={() => setCreating(null)} /> : null}
    </>
  );
}

/** New {type} from the palette: the Content section's create step, for the tab's site and layer. */
function QuickCreate({ type, site, changeset, onClose }: { type: TypeDef; site: string | null; changeset: string | null; onClose: () => void }) {
  const { t } = useI18n();
  const { model } = useContentModel();
  const locale = useSiteLocale();
  if (!model) return null;
  return <NewEntryDialog isOpen onClose={onClose} types={[type]} scope={{ model, site, changeset, locale }} from="palette" heading={t("content.list.newOf", { type: asNoun(typeLabel(model, type.key)) })} />;
}

function PaletteBody({
  initialText,
  site,
  scope,
  changeset,
  onClose,
  onCreate,
}: {
  /** What is typed when it opens (a story's; empty otherwise). */
  initialText: string;
  site: string | null;
  /** The site the search follows (the switcher's; null: All sites). */
  scope: string | null;
  changeset: string | null;
  onClose: () => void;
  onCreate: (type: TypeDef) => void;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const access = useAccess();
  const navigate = useNavigate();
  const { model } = useContentModel();
  const assistant = useAssistantIfAny();
  const [text, setText] = useState(initialText);
  const [active, setActive] = useState(0);
  const [failure, setFailure] = useState<string | null>(null);
  const [opening, setOpening] = useState(false);
  const input = useRef<HTMLInputElement>(null);
  const listId = useId();
  const optionId = (i: number) => `${listId}-o${i}`;
  const trimmed = text.trim();
  const address = isAddress(trimmed);
  const q = useDebounced(address ? "" : trimmed, 200);
  const userId = useSessionInfo()?.user.id ?? null;
  const recent = useMemo(() => readRecent(userId), [userId]);
  // The dialog focuses itself as it opens; the field takes focus right after.
  useEffect(() => {
    const timer = setTimeout(() => input.current?.focus(), 0);
    return () => clearTimeout(timer);
  }, []);
  useEffect(() => {
    setActive(0);
    setFailure(null);
  }, [trimmed]);

  // With a site chosen, its entries and the shared ones (entries.search's `site`); under All sites, every site's.
  const { sites, ready } = useSite();
  const search = useQuery({
    queryKey: ["palette", q, changeset, scope],
    enabled: q.length > 0 && ready,
    queryFn: () => api.call("entries.search", { q, ...(changeset ? { changeset } : {}), ...(scope ? { site: scope } : {}), limit: 8 }),
  });
  // Where a hit is, with more than one site: "Shared" for an entry of no site, and under All sites each one's site.
  const whereOf = (entrySite: string | null): string | null =>
    sites.length <= 1 ? null : entrySite === null ? t("site.shared") : scope === null ? siteLabelOf(sites, entrySite, i18n.lang) : null;

  // An entry opens in the tab's layer, or a recent one in the layer it was opened in (the tab follows it there).
  const openEntry = useCallback(
    (id: string, locale: string | null, layer: string | null = changeset) => {
      onClose();
      void navigate({ to: "/entries/$id", params: { id }, search: { ...(locale ? { locale } : {}), ...(layer ? { changeset: layer } : {}) } });
    },
    [navigate, onClose, changeset],
  );

  const openAddress = useCallback(async () => {
    setFailure(null);
    setOpening(true);
    try {
      // A bare path is the current site's (`main:/about`); a URL names its site by its host.
      const entry = trimmed.startsWith("/") && site ? `${site}:${trimmed}` : trimmed;
      const found = await api.call("entries.get", { entry, ...(changeset ? { changeset } : {}) });
      openEntry(found.id, null);
    } catch (error) {
      setFailure(describeProblem(error, i18n).message);
    } finally {
      setOpening(false);
    }
  }, [api, trimmed, site, changeset, openEntry, i18n]);

  const options: Option[] = [];
  const matches = (label: string) => trimmed.length === 0 || address || label.toLowerCase().includes(trimmed.toLowerCase());
  if (address) {
    options.push({ id: "address", group: "address", label: t("palette.openAddress", { address: trimmed }), icon: "link", run: openAddress });
  }
  if (!address && q.length > 0) {
    for (const hit of search.data?.items ?? []) {
      const entry = hit.entry;
      const type = model ? typeLabel(model, entry.type) : entry.type;
      const where = whereOf(entry.site);
      options.push({
        id: `e:${entry.id}`,
        group: "results",
        label: entry.title ?? t("entry.untitled"),
        icon: "content",
        description: [type, where, t(`status.${entry.status}` as PlainKey), entry.url].filter(Boolean).join(", "),
        detail: (
          <>
            <span className="chip">{type}</span>
            {where ? (
              <span className="chip chip-site" data-testid="palette-site">
                {entry.site !== null ? <Icon name="site" /> : null}
                {where}
              </span>
            ) : null}
            <EntryStatusBadge status={entry.status} />
            {entry.url ? <span className="mono muted palette-path">{entry.url}</span> : null}
          </>
        ),
        run: () => openEntry(entry.id, hit.matchedLocale ?? entry.locale),
      });
    }
  }
  if (trimmed.length === 0) {
    for (const r of recent) {
      const type = model ? typeLabel(model, r.type) : r.type;
      const where = r.changeset ? t("palette.inChangeset") : null;
      options.push({
        id: `r:${r.id}:${r.changeset ?? ""}`,
        group: "recent",
        label: r.title ?? t("entry.untitled"),
        icon: "history",
        description: [type, where].filter(Boolean).join(", "),
        detail: (
          <>
            <span className="chip">{type}</span>
            {where ? <span className="muted">{where}</span> : null}
          </>
        ),
        run: () => openEntry(r.id, r.locale, r.changeset),
      });
    }
  }
  if (!address && assistant?.available) {
    const label = t("palette.askAssistant");
    if (matches(label))
      options.push({
        id: "assistant",
        group: "assistant",
        label,
        icon: "spark",
        run: () => {
          onClose();
          // The palette gives focus back to where it was opened from as it closes; the panel takes it after that.
          setTimeout(() => assistant.setOpen(true), 0);
        },
      });
  }
  if (!address && mayRun(access.data, "entries.create")) {
    const place: CreationPlace = { from: "palette", site: scope, locale: sites.find((s) => s.id === site)?.defaultLocale ?? null };
    for (const type of quickTypes(model, place, sites)) {
      const label = t("palette.new", { type: asNoun(typeLabel(model!, type.key)) });
      if (matches(label)) options.push({ id: `n:${type.key}`, group: "actions", label, icon: "plus", run: () => onCreate(type) });
    }
  }
  if (!address) {
    for (const section of SECTIONS.filter((s) => s.shows?.(access.data) ?? true)) {
      const label = t("palette.goTo", { section: t(section.label) });
      if (matches(label) || matches(t(section.label)))
        options.push({
          id: `s:${section.to}`,
          group: "sections",
          label,
          icon: section.icon,
          run: () => {
            onClose();
            void navigate({ to: section.to });
          },
        });
    }
  }

  const count = options.length;
  const current = count > 0 ? Math.min(active, count - 1) : -1;
  useEffect(() => {
    if (current >= 0) document.getElementById(optionId(current))?.scrollIntoView({ block: "nearest" });
  }, [current]);

  const onKeyDown = (event: KeyboardEvent<HTMLInputElement>) => {
    if (count === 0) return;
    switch (event.key) {
      case "ArrowDown":
        event.preventDefault();
        setActive((current + 1) % count);
        break;
      case "ArrowUp":
        event.preventDefault();
        setActive((current - 1 + count) % count);
        break;
      case "Home":
        if (event.ctrlKey) {
          event.preventDefault();
          setActive(0);
        }
        break;
      case "End":
        if (event.ctrlKey) {
          event.preventDefault();
          setActive(count - 1);
        }
        break;
      case "Enter":
        event.preventDefault();
        if (current >= 0) void options[current]!.run();
        break;
    }
  };

  const groups: { key: Option["group"]; label: PlainKey }[] = [
    { key: "address", label: "palette.group.address" },
    { key: "results", label: "palette.group.results" },
    { key: "recent", label: "palette.group.recent" },
    { key: "assistant", label: "palette.group.assistant" },
    { key: "actions", label: "palette.group.actions" },
    { key: "sections", label: "palette.group.sections" },
  ];
  const searching = q.length > 0 && search.isFetching;
  const status = address
    ? t("palette.status.address")
    : q.length > 0 && search.isSuccess
      ? t("palette.status.results", { count: search.data.items.length })
      : "";

  return (
    <>
      <Heading slot="title" className="visually-hidden">
        {t("palette.title")}
      </Heading>
      <div className="palette-input">
        <Icon name="search" />
        <input
          ref={input}
          className="palette-field"
          type="text"
          role="combobox"
          aria-expanded={count > 0}
          aria-controls={listId}
          aria-autocomplete="list"
          aria-activedescendant={current >= 0 ? optionId(current) : undefined}
          aria-label={t("palette.label")}
          placeholder={t("palette.placeholder")}
          value={text}
          autoComplete="off"
          spellCheck={false}
          onChange={(e) => setText(e.target.value)}
          onKeyDown={onKeyDown}
          data-testid="palette-input"
        />
        {searching || opening ? <span className="palette-busy" aria-hidden="true" /> : null}
        <AriaButton className="icon-button palette-close" aria-label={t("palette.close")} onPress={onClose} data-testid="palette-close">
          <Icon name="close" />
        </AriaButton>
      </div>
      <div className="visually-hidden" role="status" aria-live="polite" data-testid="palette-status">
        {status}
      </div>
      {failure ? (
        <p className="palette-failure" role="alert" data-testid="palette-failure">
          {failure}
        </p>
      ) : null}
      {search.isError ? <p className="palette-failure">{describeProblem(search.error, i18n).message}</p> : null}
      <div className="palette-results">
        <ul id={listId} role="listbox" aria-label={t("palette.results")} className="palette-list" data-testid="palette-list">
          {groups.map((group) => {
            const inGroup = options.map((o, i) => ({ o, i })).filter(({ o }) => o.group === group.key);
            if (inGroup.length === 0) return null;
            const headingId = `${listId}-${group.key}`;
            return (
              <li key={group.key} role="presentation" className="palette-group">
                <div id={headingId} className="palette-group-label" role="presentation">
                  {t(group.label)}
                </div>
                <ul role="group" aria-labelledby={headingId} className="palette-group-list">
                  {inGroup.map(({ o, i }) => (
                    <li
                      key={o.id}
                      id={optionId(i)}
                      role="option"
                      aria-selected={i === current}
                      aria-describedby={o.description ? `${optionId(i)}-d` : undefined}
                      className="palette-option"
                      data-active={i === current ? "" : undefined}
                      onPointerMove={() => setActive(i)}
                      onClick={() => void o.run()}
                      data-testid="palette-option"
                    >
                      <Icon name={o.icon} className="palette-option-icon" />
                      <span className="palette-option-text">
                        <span className="palette-option-label">{o.label}</span>
                        {o.detail ? <span className="palette-option-detail">{o.detail}</span> : null}
                        {o.description ? (
                          <span id={`${optionId(i)}-d`} className="visually-hidden">
                            {o.description}
                          </span>
                        ) : null}
                      </span>
                    </li>
                  ))}
                </ul>
              </li>
            );
          })}
        </ul>
        {count === 0 && q.length > 0 && search.isSuccess ? <p className="muted palette-empty">{t("palette.noMatches")}</p> : null}
      </div>
      <p className="palette-keys muted" aria-hidden="true">
        {t("palette.keys")}
      </p>
    </>
  );
}
