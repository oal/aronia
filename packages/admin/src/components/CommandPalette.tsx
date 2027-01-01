// Find (docs/spec/13-admin.md#structure), one box at the top of the panel's Site tab. Ctrl/Cmd-K focuses it from anywhere,
// opening the panel where it is closed. Its results take the tab's place under the box: the entries of the tab's layer, those
// with the words in their title before those with them in their text (entries.search, drafts included), changesets by their title, people for those who manage them, the admin's
// sections, the entries this person opened last in this browser, each in the layer it was opened in (model/recent.ts),
// New … and Ask the assistant. A pasted address or path (`/about`, `https://www.example.com/about`) offers to open the page
// there: the published one (entries.get takes a path or URL wherever it takes an entry), else the one a preview of the tab's layer has. It is a combobox over
// a listbox (WAI-ARIA): arrows move the active option, Enter takes it, Escape clears it and then gives the focus back to
// where it was. The shortcut is Cmd-K on a Mac and Ctrl-K elsewhere.
import { useQuery } from "@tanstack/react-query";
import { useNavigate } from "@tanstack/react-router";
import { isAroniaError } from "@aronia-cms/client";
import { useCallback, useEffect, useId, useMemo, useRef, useState, type FocusEvent, type KeyboardEvent, type ReactNode } from "react";
import { flushSync } from "react-dom";
import { Button as AriaButton } from "react-aria-components";
import { describeProblem } from "../api.js";
import { managesPeople, mayRun, useAccessIn, useApp, useSessionInfo, useSite, useUiLanguage, useWorkingIn, type Access } from "../app.js";
import { mayCreate } from "../model/rights.js";
import { placeOf, siteLabelOf } from "../model/site.js";
import { tokenInput } from "../editor/preview/frame.js";
import { useI18n } from "../i18n/i18n.js";
import type { PlainKey } from "../i18n/types.js";
import { creationTarget, type CreationPlace, type CreationSite } from "../model/create.js";
import { typeLabel, type FormModel, type TypeDef } from "../model/form.js";
import { readRecent } from "../model/recent.js";
import { useContentModel, useSiteLocale } from "../pages/content/ContentLayout.js";
import { useAssistantIfAny } from "../assistant/AssistantProvider.js";
import { NewEntryDialog } from "../pages/content/NewEntry.js";
import { useNewPage } from "../pages/content/NewPage.js";
import { changesetTitle } from "../model/review.js";
import type { PanelTab } from "../model/panel.js";
import { asNoun } from "../pages/content/parts.js";
import { useToSharedDraft } from "../pages/content/scope.js";
import { Icon, type IconName } from "./icons.js";
import { useSections, type SectionPath } from "./sections.js";
import type { PanelState } from "./FramePanel.js";
import { EntryStatusBadge, StateBadge } from "./ui.js";

/** Whether the browser runs on a Mac (or an iPhone or iPad), where shortcuts take Cmd rather than Ctrl. */
export function isMac(): boolean {
  if (typeof navigator === "undefined") return false;
  const data = (navigator as Navigator & { userAgentData?: { platform?: string } }).userAgentData;
  return /Mac|iPhone|iPad/.test(data?.platform ?? navigator.platform);
}

/** Whether a key press goes to Find: Cmd-K on a Mac, Ctrl-K elsewhere (never both, nor with Alt or Shift). */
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
  group: "address" | "titles" | "texts" | "close" | "changesets" | "people" | "recent" | "assistant" | "actions" | "sections" | "newPage";
  label: string;
  icon: IconName;
  detail?: ReactNode;
  /** The words a screen reader hears beyond the label (type, status, address). */
  description?: string;
  run: () => void | Promise<void>;
}

/** The groups in the order they are drawn. What nothing answers may be made, after everything there is. */
const GROUPS: readonly Option["group"][] = ["address", "titles", "texts", "close", "changesets", "people", "recent", "assistant", "actions", "sections", "newPage"];
/** How many of the latest changesets are matched by name, and how many changesets and people show. */
const LATEST_CHANGESETS = 200;

/** The words as a search for any of them (the core's `or`), or null for a text of one word, or with the core's own syntax in it. */
export function anyOfTheWords(text: string): string | null {
  if (/["“”]|(^|\s)(-\S|or(\s|$))/i.test(text)) return null;
  const words = [...new Set(text.toLowerCase().match(/[\p{L}\p{N}\p{M}]{3,}/gu) ?? [])];
  const all = text.split(/\s+/).filter((word) => word.length > 0);
  return all.length > 1 && words.length > 0 ? words.join(" or ") : null;
}
const SHOWN_BESIDE = 4;

/**
 * The types New … offers: entries and top-level pages that creationTarget says may be created for `place` (in the
 * switcher's site when possible, in the only possible site, or asking in the create step).
 */
function quickTypes(model: FormModel | null, access: Access | undefined, place: CreationPlace, sites: readonly CreationSite[]): TypeDef[] {
  if (!model) return [];
  return [...model.types.values()].filter(
    (type) =>
      type.kind !== "component" &&
      !type.singleton &&
      type.assetKind === null &&
      (!type.tree || type.parentTypes === null) &&
      creationTarget({ type, place, sites, may: (of, at) => mayCreate(access, at, of) }).offered,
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

/** Where the person was when Ctrl/Cmd-K took them to the box. */
interface Origin {
  focus: HTMLElement | null;
  open: boolean;
  tab: PanelTab;
}

export interface FindKey {
  /** How many times the key was pressed: the box takes the focus each time. */
  asked: number;
  /** The words to find, when a page asked with some; null leaves what is typed. */
  words?: string | null;
  /** Escape in the empty box: the panel and the focus as they were before the key. False when the person came by themselves. */
  back: () => boolean;
  /** Something was picked: a panel that was closed before the key closes again. */
  done: () => void;
  /** The box was left: the place before the key is no longer where Escape goes. */
  left: () => void;
}

/** Ctrl/Cmd-K from anywhere in the frame: the panel's Site tab, with the focus in Find. `ask` does the same with words of a page's. */
export function useFindKey(panel: PanelState): FindKey & { ask: (words: string) => void } {
  const [{ asked, words }, setAsked] = useState<{ asked: number; words: string | null }>({ asked: 0, words: null });
  const origin = useRef<Origin | null>(null);
  const latest = useRef(panel);
  latest.current = panel;
  const mac = isMac();
  const go = useCallback((next: string | null) => {
    const { open, tab, select } = latest.current;
    const focus = document.activeElement;
    // Pressed again in the box: where the person came from stays.
    if (!(focus instanceof HTMLElement && focus.closest(".find"))) origin.current = { focus: focus instanceof HTMLElement && focus !== document.body ? focus : null, open, tab };
    select("site");
    setAsked((before) => ({ asked: before.asked + 1, words: next }));
  }, []);
  useEffect(() => {
    // A shortcut handled below it wins: Mod-K in the rich-text editor is its link picker (ProseMirror prevents the
    // default when its keymap takes a key).
    const onKey = (event: globalThis.KeyboardEvent) => {
      if (event.defaultPrevented || !isPaletteKey(event, mac)) return;
      event.preventDefault();
      // A dialog keeps the focus until it closes.
      if (document.querySelector(".modal-overlay") !== null) return;
      go(null);
    };
    document.addEventListener("keydown", onKey);
    return () => document.removeEventListener("keydown", onKey);
  }, [mac, go]);
  const back = useCallback(() => {
    const from = origin.current;
    origin.current = null;
    if (from === null) return false;
    // The page is inert until a panel over it has closed.
    flushSync(() => latest.current.restore(from.open, from.tab));
    if (from.focus?.isConnected) from.focus.focus();
    return true;
  }, []);
  const done = useCallback(() => {
    const from = origin.current;
    origin.current = null;
    if (from === null || from.open || !latest.current.beside) return;
    latest.current.restore(false, "site");
    // A new page takes the focus itself; the page already there wouldn't.
    requestAnimationFrame(() => {
      if (document.activeElement === null || document.activeElement === document.body) document.getElementById("main")?.focus();
    });
  }, []);
  const left = useCallback(() => {
    origin.current = null;
  }, []);
  return useMemo(() => ({ asked, words, back, done, left, ask: go }), [asked, words, back, done, left, go]);
}

export interface FindProps {
  find: FindKey;
  /** Whether the results show, in the place of the rest of the tab. */
  finding: boolean;
  onFinding: (finding: boolean) => void;
  /** Something was picked. */
  onPick: () => void;
  onToday: () => void;
  /** What is typed when it is first drawn (a story's; empty otherwise). */
  initialText?: string;
}

/** The box, with its results under it while the person is finding something. */
export function Find({ find, finding, onFinding, onPick, onToday, initialText = "" }: FindProps) {
  const { t } = useI18n();
  const [text, setText] = useState(initialText);
  const [creating, setCreating] = useState<{ type: TypeDef; title: string | undefined } | null>(null);
  const { site, scope, allSites } = useSite();
  const { changeset } = useWorkingIn();
  const { model } = useContentModel();
  const root = useRef<HTMLDivElement>(null);
  const input = useRef<HTMLInputElement>(null);
  const keys = useRef<((event: KeyboardEvent<HTMLInputElement>) => void) | null>(null);
  const listId = useId();
  const [option, setOption] = useState<{ count: number; active: string | undefined }>({ count: 0, active: undefined });
  const { asked, words = null, back, done, left } = find;
  const latestFinding = useRef(onFinding);
  latestFinding.current = onFinding;
  useEffect(() => {
    if (asked === 0) return;
    latestFinding.current(true);
    if (words !== null) setText(words);
    input.current?.focus();
    input.current?.select();
  }, [asked, words]);
  const close = useCallback(() => {
    setText("");
    onFinding(false);
  }, [onFinding]);
  const picked = useCallback(() => {
    close();
    done();
    onPick();
  }, [close, done, onPick]);
  const onKeyDown = (event: KeyboardEvent<HTMLInputElement>) => {
    if (event.key === "Escape") {
      if (text.length > 0) {
        event.preventDefault();
        setText("");
      } else if (finding) {
        event.preventDefault();
        onFinding(false);
        back();
      }
      return;
    }
    if (!finding) {
      if (event.key !== "ArrowDown") return;
      event.preventDefault();
      onFinding(true);
      return;
    }
    keys.current?.(event);
  };
  // Leaving the empty box is being done with it; words typed keep their results.
  const onBlur = (event: FocusEvent<HTMLDivElement>) => {
    // Its own create dialog has the focus, or the window lost it, not the box.
    if (!finding || root.current?.contains(event.relatedTarget) || document.querySelector(".modal-overlay") !== null || document.activeElement === input.current) return;
    left();
    if (text.length === 0) onFinding(false);
  };
  const mac = isMac();
  return (
    <div ref={root} className="find" data-finding={finding ? "" : undefined} onBlur={onBlur}>
      <div className="find-box">
        <Icon name="search" />
        <input
          ref={input}
          className="find-field"
          type="text"
          enterKeyHint="go"
          role="combobox"
          aria-expanded={finding && option.count > 0}
          aria-controls={listId}
          aria-autocomplete="list"
          aria-activedescendant={finding ? option.active : undefined}
          aria-keyshortcuts={mac ? "Meta+K" : "Control+K"}
          aria-label={t("palette.label")}
          placeholder={t("palette.placeholder")}
          value={text}
          autoComplete="off"
          spellCheck={false}
          onChange={(e) => {
            setText(e.target.value);
            onFinding(true);
          }}
          onClick={() => onFinding(true)}
          onKeyDown={onKeyDown}
          data-testid="palette-input"
        />
        {finding ? (
          <AriaButton
            className="icon-button find-close"
            aria-label={t(text.length > 0 ? "palette.clear" : "palette.close")}
            onPress={() => {
              if (text.length === 0) {
                onFinding(false);
                if (!back()) input.current?.focus();
                return;
              }
              setText("");
              input.current?.focus();
            }}
            data-testid="palette-close"
          >
            <Icon name="close" />
          </AriaButton>
        ) : (
          <kbd className="find-key" aria-hidden="true">
            {mac ? "⌘K" : "Ctrl K"}
          </kbd>
        )}
      </div>
      {finding ? (
        <Results
          text={text}
          listId={listId}
          keys={keys}
          onOption={setOption}
          site={site}
          scope={scope}
          changeset={changeset}
          onClose={picked}
          onCreated={picked}
          onCreate={(type, title) => setCreating({ type, title })}
          onToday={() => {
            close();
            done();
            onToday();
          }}
          onAssistant={() => {
            close();
            done();
          }}
        />
      ) : null}
      {creating && model ? <QuickCreate type={creating.type} title={creating.title} site={allSites ? null : site} changeset={changeset} onCreated={picked} onClose={() => setCreating(null)} /> : null}
    </div>
  );
}

/** New {type} from Find: the Content section's create step, for the tab's site and layer. */
function QuickCreate({ type, title, site, changeset, onClose, onCreated }: { type: TypeDef; title: string | undefined; site: string | null; changeset: string | null; onClose: () => void; onCreated: () => void }) {
  const { t } = useI18n();
  const { model } = useContentModel();
  const locale = useSiteLocale();
  if (!model) return null;
  return <NewEntryDialog isOpen onClose={onClose} types={[type]} scope={{ model, site, changeset, locale }} title={title} from="palette" onCreated={onCreated} heading={t("content.list.newOf", { type: asNoun(typeLabel(model, type.key)) })} />;
}

function Results({
  text,
  listId,
  keys,
  onOption,
  site,
  scope,
  changeset,
  onClose,
  onCreated,
  onCreate,
  onToday,
  onAssistant,
}: {
  text: string;
  listId: string;
  /** Given what the box's keys do to the list. */
  keys: { current: ((event: KeyboardEvent<HTMLInputElement>) => void) | null };
  /** Told how many options there are, and the active one's id. */
  onOption: (option: { count: number; active: string | undefined }) => void;
  site: string | null;
  /** The site the search follows (the switcher's; null: All sites). */
  scope: string | null;
  changeset: string | null;
  onClose: () => void;
  onCreated: () => void;
  /** Opens New {type}, with the title typed. */
  onCreate: (type: TypeDef, title?: string) => void;
  onToday: () => void;
  onAssistant: () => void;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const sections = useSections();
  const { api, resolvePreview } = useApp();
  const access = useAccessIn(useWorkingIn().changeset);
  const navigate = useNavigate();
  const { model } = useContentModel();
  const assistant = useAssistantIfAny();
  // Everything kept here belongs to the words it was for: what is active (an option by its id, never by its place), an
  // Enter that waits, and an address being opened or refused. With other words in the box it is as if it weren't there.
  const [chosen, setChosen] = useState<{ words: string; id: string } | null>(null);
  const [opening, setOpening] = useState<string | null>(null);
  const [refused, setRefused] = useState<{ words: string; message: string } | null>(null);
  const waits = useRef<string | null>(null);
  const optionId = (id: string) => `${listId}-${id}`;
  const trimmed = text.trim();
  const address = isAddress(trimmed);
  const words = useRef<string | null>(null);
  useEffect(() => {
    words.current = trimmed;
    waits.current = null;
    return () => {
      words.current = null;
    };
  }, [trimmed]);
  const debounced = useDebounced(address ? "" : trimmed, 200);
  const q = debounced === trimmed ? debounced : "";
  const userId = useSessionInfo()?.user.id ?? null;
  const recent = useMemo(() => readRecent(userId), [userId]);

  // With a site chosen, its entries and the shared ones (entries.search's `site`); under All sites, every site's.
  const { sites, ready, allSites } = useSite();
  const search = useQuery({
    queryKey: ["palette", q, changeset, scope],
    enabled: q.length > 0 && ready,
    queryFn: () => api.call("entries.search", { q, ...(changeset ? { changeset } : {}), ...(scope ? { site: scope } : {}), limit: 8 }),
  });
  // Nothing has every word: what has some of them, before anything new is offered.
  const none = search.isSuccess && !search.isFetching && search.data.items.length === 0;
  const some = none ? anyOfTheWords(q) : null;
  const close = useQuery({
    queryKey: ["palette", "close", some, changeset, scope],
    enabled: some !== null && ready,
    queryFn: () => api.call("entries.search", { q: some!, ...(changeset ? { changeset } : {}), ...(scope ? { site: scope } : {}), limit: 5 }),
  });
  const closeKnown = some === null || (!close.isFetching && (close.isSuccess || close.isError));
  // changesets.list has no search of its own: the latest ones are matched by their names here.
  const changesets = useQuery({
    queryKey: ["changesets", "find", scope],
    enabled: q.length > 0 && ready && mayRun(access.data, "changesets.list"),
    staleTime: 30_000,
    queryFn: () => api.call("changesets.list", { limit: LATEST_CHANGESETS, ...(scope ? { site: scope } : {}) }),
  });
  const mayFindPeople = managesPeople(access.data);
  const people = useQuery({
    queryKey: ["people", "find", q],
    enabled: q.length > 0 && mayFindPeople,
    queryFn: () => api.call("users.list", { q, limit: SHOWN_BESIDE }),
  });
  const newPage = useNewPage(model, allSites ? null : site, onCreated, true);
  // Where a hit is, with more than one site: "Shared" for an entry of no site, and under All sites each one's site.
  const whereOf = (entrySite: string | null): string | null =>
    sites.length <= 1 ? null : entrySite === null ? t("site.shared") : scope === null ? siteLabelOf(sites, entrySite, i18n.lang) : null;

  const toSharedDraft = useToSharedDraft();
  // An entry opens in the tab's layer, or a recent one in the layer it was opened in (the tab follows it there).
  const openEntry = useCallback(
    (id: string, locale: string | null, layer: string | null = changeset) => {
      onClose();
      if (layer === null && changeset !== null) toSharedDraft();
      void navigate({ to: "/entries/$id", params: { id }, search: { ...(locale ? { locale } : {}), ...(layer ? { changeset: layer } : {}) } });
    },
    [navigate, onClose, changeset, toSharedDraft],
  );

  const language = useUiLanguage();
  // A page of the tab's layer that isn't published (at that address): the core resolves the address as a preview of the layer does.
  const mayPreview = mayRun(access.data, "preview.createToken");
  const findUnpublished = useCallback(
    async (address: string) => {
      const known = sites.find((s) => s.id === site);
      const at = address.startsWith("/") ? (known ? { site: known, path: address.replace(/[?#].*$/, ""), locale: null } : null) : placeOf(sites, address);
      if (!mayPreview || at === null) return null;
      const token = await api.call("preview.createToken", tokenInput(at.site.id, changeset, "layer", language)).catch(() => null);
      return !token?.secret ? null : resolvePreview(at.site.id, at.path, token.secret, at.site.urlStrategy === "hostPerLocale" ? (at.locale ?? at.site.defaultLocale ?? null) : null);
    },
    [api, resolvePreview, mayPreview, sites, site, changeset, language],
  );
  const openAddress = useCallback(async () => {
    setRefused(null);
    setOpening(trimmed);
    try {
      // A bare path is the current site's (`main:/about`); a URL names its site by its host.
      const entry = trimmed.startsWith("/") && site ? `${site}:${trimmed}` : trimmed;
      const found = await api.call("entries.get", { entry, ...(changeset ? { changeset } : {}) });
      if (words.current === trimmed) openEntry(found.id, null);
    } catch (error) {
      const drafted = isAroniaError(error, "not_found") ? await findUnpublished(trimmed) : null;
      if (words.current !== trimmed) return;
      if (drafted !== null) return openEntry(drafted.entry, drafted.locale);
      setRefused({ words: trimmed, message: describeProblem(error, i18n).message });
    } finally {
      setOpening((now) => (now === trimmed ? null : now));
    }
  }, [api, trimmed, site, changeset, openEntry, findUnpublished, i18n]);

  const options: Option[] = [];
  const matches = (label: string) => trimmed.length === 0 || address || label.toLowerCase().includes(trimmed.toLowerCase());
  if (address) {
    options.push({ id: "address", group: "address", label: t("palette.openAddress", { address: trimmed }), icon: "link", run: openAddress });
  }
  if (!address && q.length > 0) {
    for (const hit of none ? (some === null ? [] : (close.data?.items ?? [])) : (search.data?.items ?? [])) {
      const entry = hit.entry;
      const type = model ? typeLabel(model, entry.type) : entry.type;
      const where = whereOf(entry.site);
      options.push({
        id: `e:${entry.id}`,
        group: none ? "close" : hit.inTitle ? "titles" : "texts",
        label: entry.title ?? t("entry.untitled"),
        icon: "content",
        description: [type, where, t(`status.${entry.status}` as PlainKey), entry.address].filter(Boolean).join(", "),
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
            {entry.address ? <span className="mono muted palette-path">{entry.address}</span> : null}
          </>
        ),
        run: () => openEntry(entry.id, hit.matchedLocale ?? entry.locale),
      });
    }
  }
  if (!address && q.length > 0) {
    const lower = q.toLowerCase();
    const named = (changesets.data?.items ?? []).map((item) => ({ item, title: changesetTitle(item, i18n) })).filter(({ title }) => title.toLowerCase().includes(lower));
    for (const { item, title } of named.slice(0, SHOWN_BESIDE))
      options.push({
        id: `c:${item.id}`,
        group: "changesets",
        label: title,
        icon: "changesets",
        description: t(`state.${item.state}` as PlainKey),
        detail: <StateBadge state={item.state} />,
        run: () => {
          onClose();
          void navigate({ to: "/changesets/$id", params: { id: item.id }, search: {} });
        },
      });
    for (const user of mayFindPeople ? (people.data?.items ?? []) : [])
      options.push({
        id: `u:${user.id}`,
        group: "people",
        label: user.name ?? user.email ?? user.id,
        icon: "people",
        ...(user.name && user.email ? { description: user.email, detail: <span>{user.email}</span> } : {}),
        run: () => {
          onClose();
          void navigate({ to: "/people/$id", params: { id: user.id } });
        },
      });
  }
  if (trimmed.length === 0) {
    for (const r of recent) {
      const type = model ? typeLabel(model, r.type) : r.type;
      const where = r.changeset ? t("palette.inChangeset") : changeset !== null ? t("palette.inShared") : null;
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
          onAssistant();
          // Its tab takes the panel, and the focus, once Find has let them go.
          setTimeout(() => assistant.setOpen(true), 0);
        },
      });
  }
  if (!address && mayRun(access.data, "entries.create")) {
    const place: CreationPlace = { from: "palette", site: allSites ? null : site, locale: sites.find((s) => s.id === site)?.defaultLocale ?? null };
    for (const type of quickTypes(model, access.data, place, sites)) {
      const label = t("palette.new", { type: asNoun(typeLabel(model!, type.key)) });
      if (matches(label)) options.push({ id: `n:${type.key}`, group: "actions", label, icon: "plus", run: () => onCreate(type) });
    }
  }
  if (!address) {
    const today = t("palette.goTo", { section: t("panel.today") });
    if (matches(today)) options.push({ id: "s:today", group: "sections", label: today, icon: "clock", run: onToday });
    for (const section of sections) {
      const label = t("palette.goTo", { section: section.label });
      if (matches(label) || matches(section.label))
        options.push({
          id: `s:${section.to}`,
          group: "sections",
          label,
          icon: section.icon,
          run: () => {
            onClose();
            if (section.extension !== undefined) void navigate({ to: "/$section/$", params: { section: section.extension, _splat: "" } });
            else void navigate({ to: section.to as SectionPath });
          },
        });
    }
  }

  // Whether what is typed has its answer: until then nothing is active by itself, and Enter waits.
  const answered = address || trimmed.length === 0 || (q.length > 0 && !search.isFetching && (search.isSuccess || search.isError) && closeKnown);
  const found = !address && answered && q.length > 0 && search.isSuccess ? search.data.items.length : null;
  const nothing = found === 0;
  const near = nothing && some !== null ? (close.data?.items.length ?? 0) : 0;
  // The changesets and the people have answered too: what is offered never stands first and moves down as they come.
  if (nothing && !changesets.isLoading && !people.isLoading) {
    const label = t("palette.newPage", { title: trimmed });
    // Under All sites the create step asks which site the page goes in.
    const pages = allSites && mayRun(access.data, "entries.create") ? quickTypes(model, access.data, { from: "palette", site: null, locale: null }, sites).filter((type) => type.tree) : [];
    if (newPage.open !== null) options.push({ id: "new-page", group: "newPage", label, icon: "plus", run: () => newPage.open?.(trimmed) });
    else for (const type of pages) options.push({ id: `p:${type.key}`, group: "newPage", label: t("palette.newOf", { type: asNoun(typeLabel(model!, type.key)), title: trimmed }), icon: "plus", run: () => onCreate(type, trimmed) });
  }
  // The arrows go through them in the order they are drawn.
  options.sort((a, b) => GROUPS.indexOf(a.group) - GROUPS.indexOf(b.group));

  const count = options.length;
  const active = chosen?.words === trimmed ? chosen.id : answered ? options[0]?.id : undefined;
  const current = options.findIndex((o) => o.id === active);
  const activate = (option: Option | undefined) => option && setChosen({ words: trimmed, id: option.id });
  const latest = useRef(options);
  latest.current = options;
  useEffect(() => {
    if (active === undefined) return;
    // The first of the answer stays the active one, whatever a slower list puts above it.
    setChosen((now) => (now?.words === trimmed ? now : { words: trimmed, id: active }));
    if (waits.current !== trimmed) return;
    waits.current = null;
    // Enter came before the answer: its first hit opens, if the person is still in the box.
    if (found && document.activeElement?.getAttribute("aria-controls") === listId) void latest.current.find((o) => o.id === active)?.run();
  }, [active, trimmed, found, listId]);

  const activeId = current >= 0 ? optionId(options[current]!.id) : undefined;
  useEffect(() => {
    if (activeId !== undefined) document.getElementById(activeId)?.scrollIntoView({ block: "nearest" });
  }, [activeId]);
  const tell = useRef(onOption);
  tell.current = onOption;
  useEffect(() => tell.current({ count, active: activeId }), [count, activeId]);
  keys.current = (event) => {
    if (event.key === "Enter" && !answered && current < 0) {
      event.preventDefault();
      waits.current = trimmed;
      return;
    }
    if (count === 0) return;
    switch (event.key) {
      case "ArrowDown":
        event.preventDefault();
        activate(options[(current + 1) % count]);
        break;
      case "ArrowUp":
        event.preventDefault();
        activate(options[current <= 0 ? count - 1 : current - 1]);
        break;
      case "Home":
        if (event.ctrlKey) {
          event.preventDefault();
          activate(options[0]);
        }
        break;
      case "End":
        if (event.ctrlKey) {
          event.preventDefault();
          activate(options[count - 1]);
        }
        break;
      case "Enter":
        event.preventDefault();
        if (current >= 0) void options[current]!.run();
        break;
    }
  };

  const status = address
    ? t("palette.status.address")
    : nothing
      ? near > 0
        ? t("palette.status.close", { count: near })
        : t("palette.noMatches", { text: trimmed })
      : found !== null
        ? t("palette.status.results", { count: found })
        : "";

  const failure = refused?.words === trimmed ? refused.message : null;
  return (
    <>
      {/* A press on a result leaves the focus in the box. */}
      <div className="find-results" onMouseDown={(event) => event.preventDefault()} data-testid="palette">
        {!answered || opening === trimmed ? <span className="find-busy" aria-hidden="true" /> : null}
        <div className="visually-hidden" role="status" aria-live="polite" data-testid="palette-status">
          {status}
        </div>
        {failure ? (
          <p className="palette-failure" role="alert" data-testid="palette-failure">
            {failure}
          </p>
        ) : null}
        {search.isError ? <p className="palette-failure">{describeProblem(search.error, i18n).message}</p> : null}
        {nothing ? (
          <p className="find-nothing" aria-hidden="true">
            {t(near > 0 ? "palette.noneWithAll" : "palette.noMatches", { text: trimmed })}
          </p>
        ) : null}
        <ul id={listId} role="listbox" aria-label={t("palette.results")} className="palette-list" data-testid="palette-list">
          {GROUPS.map((group) => {
            const inGroup = options.map((o, i) => ({ o, i })).filter(({ o }) => o.group === group);
            if (inGroup.length === 0) return null;
            const headingId = `${listId}-${group}`;
            return (
              <li key={group} role="presentation" className="palette-group">
                <div id={headingId} className="palette-group-label" role="presentation">
                  {t(`palette.group.${group}`)}
                </div>
                <ul role="group" aria-labelledby={headingId} className="palette-group-list">
                  {inGroup.map(({ o, i }) => (
                    <li
                      key={o.id}
                      id={optionId(o.id)}
                      role="option"
                      aria-selected={i === current}
                      aria-describedby={o.description ? `${optionId(o.id)}-d` : undefined}
                      className="palette-option"
                      data-active={i === current ? "" : undefined}
                      onPointerMove={() => activate(o)}
                      onClick={() => void o.run()}
                      data-testid="palette-option"
                    >
                      <Icon name={o.icon} className="palette-option-icon" />
                      <span className="palette-option-text">
                        <span className="palette-option-label">{o.label}</span>
                        {o.detail ? <span className="palette-option-detail">{o.detail}</span> : null}
                        {o.description ? (
                          <span id={`${optionId(o.id)}-d`} className="visually-hidden">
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
        <p className="palette-keys muted" aria-hidden="true">
          {t("palette.keys")}
        </p>
      </div>
      {/* Outside the results, which keep presses to themselves. */}
      {newPage.dialog}
    </>
  );
}
