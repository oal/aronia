// The panel on the left of every page (docs/spec/13-admin.md#structure): where a person picks. Its tabs are the site with
// its pages (SiteTab.tsx), today, the comments on content, and the assistant where this host has one and the person may use it; its foot has Statistics,
// People and System, for those who have them, and the person. From 1180 px it stands beside the page, open until the
// person closes it, and is remembered per person (model/panel.ts). Below that it lies over the page, closed until it is
// opened, and closes when something is picked. A tab is drawn when it is first shown and kept from then on, hidden while
// another shows or the panel is closed, with the place it was scrolled to.
import { Link, useRouterState } from "@tanstack/react-router";
import { useCallback, useEffect, useImperativeHandle, useLayoutEffect, useMemo, useRef, useState, type MouseEvent, type Ref, type UIEvent } from "react";
import { Button as AriaButton } from "react-aria-components";
import { mayRun, useAccess, useSessionInfo } from "../app.js";
import { AssistantPanel } from "../assistant/AssistantPanel.js";
import { useAssistantIfAny } from "../assistant/AssistantProvider.js";
import { useWaitsWords, WaitsMark } from "../assistant/Waits.js";
import { useComments } from "../comments/CommentsProvider.js";
import { CommentsTab } from "../comments/CommentsTab.js";
import { tabIds, TabBar, useMediaQuery, type TabItem } from "../editor/preview/layout.js";
import { useI18n } from "../i18n/i18n.js";
import { FIRST_PANEL, readPanel, writePanel, type PanelChoice, type PanelTab } from "../model/panel.js";
import { SiteTab } from "../pages/content/SiteTab.js";
import type { Waiting } from "../pages/today/reads.js";
import { Today } from "../pages/today/Today.js";
import { Find, type FindKey } from "./CommandPalette.js";
import { PANEL_BESIDE, type PanelPlace } from "./frame.js";
import { Icon } from "./icons.js";
import { PersonMenu } from "./PersonMenu.js";
import { useSections, type SectionPath, type SectionPlace } from "./sections.js";

export interface PanelState {
  open: boolean;
  /** Beside the page, rather than over it. */
  beside: boolean;
  /** The tab shown: Site while the remembered one isn't there (the assistant, on a host without one). */
  tab: PanelTab;
  tabs: readonly PanelTab[];
  setOpen: (open: boolean) => void;
  /** Shows a tab. `quietly`: without the focus going into what it shows (moving along the tabs with the arrow keys). */
  select: (tab: PanelTab, quietly?: boolean) => void;
  /** Shows a page's tab in place of the person's own, until null or they pick another. Not while the assistant is open. */
  lend: (tab: PanelTab | null) => void;
  /** Puts the panel back as it was, leaving the focus alone. */
  restore: (open: boolean, tab: PanelTab) => void;
}

/** The panel's state: what the person chose, over the page or beside it, in step with the tab's assistant. */
export function usePanel(): PanelState {
  const user = useSessionInfo()?.user.id ?? null;
  const assistant = useAssistantIfAny();
  const available = assistant?.available ?? false;
  // Until what the person may do is read the tab is left out, and the choice of it kept.
  const access = useAccess().data;
  const comments = access !== undefined && mayRun(access, "comments.list");
  // The assistant may be open already: the frame shows it then.
  const asked = assistant?.open ?? false;
  const beside = useMediaQuery(PANEL_BESIDE);
  // The first time, `/admin` begins with what waits for the person; a link to something else with the site it is on.
  const atStart = useRouterState({ select: (s) => /^(?:\/admin)?\/?$/.test(s.location.pathname) });
  const read = (): PanelChoice => readPanel(user) ?? (atStart ? { open: true, tab: "today" } : FIRST_PANEL);
  const [choice, setChoice] = useState<PanelChoice>(() => (asked ? { open: true, tab: "assistant" } : read()));
  const [over, setOver] = useState(asked);
  const change = useCallback(
    (next: PanelChoice) => {
      setChoice(next);
      writePanel(user, next);
    },
    [user],
  );
  // Someone else's choice is theirs: read again when the person changes.
  const readFor = useRef(user);
  const latestRead = useRef(read);
  latestRead.current = read;
  useEffect(() => {
    const first = latestRead.current();
    // `/admin` goes on to a page, and that page loaded again shows the same tab.
    if (readPanel(user) === null && first.tab === "today") writePanel(user, first);
    if (readFor.current === user) return;
    readFor.current = user;
    setChoice(first);
  }, [user]);
  const [lent, setLent] = useState<PanelTab | null>(null);
  const tab: PanelTab = lent ?? ((choice.tab === "assistant" && !available) || (choice.tab === "comments" && !comments) ? "site" : choice.tab);
  const open = beside ? choice.open : over;
  const tabs = useMemo<readonly PanelTab[]>(() => ["site", "today", ...(comments ? (["comments"] as const) : []), ...(available ? (["assistant"] as const) : [])], [available, comments]);

  // Whether the panel is open over the page isn't remembered: it starts closed there each time.
  const show = useCallback(
    (nextOpen: boolean, nextTab: PanelTab) => {
      if (!beside) setOver(nextOpen);
      if (lent !== null && nextTab !== lent) setLent(null);
      const next = { open: beside ? nextOpen : choice.open, tab: nextTab === lent ? choice.tab : nextTab };
      if (next.open !== choice.open || next.tab !== choice.tab) change(next);
    },
    [beside, choice, change, lent],
  );
  const setAssistant = assistant?.setOpen;
  const select = useCallback(
    (next: PanelTab, quietly = false) => {
      show(true, next);
      setAssistant?.(next === "assistant", quietly);
    },
    [show, setAssistant],
  );
  const setOpen = useCallback(
    (next: boolean) => {
      show(next, tab);
      setAssistant?.(next && tab === "assistant");
    },
    [show, tab, setAssistant],
  );

  const restore = useCallback(
    (nextOpen: boolean, nextTab: PanelTab) => {
      show(nextOpen, nextTab);
      setAssistant?.(nextOpen && nextTab === "assistant", true);
    },
    [show, setAssistant],
  );

  // The assistant is open while its tab shows. Opened from elsewhere (Find), its tab is shown; shown without a
  // press (remembered from the last visit, or the window made wider), it opens and leaves the focus where it is.
  const shown = open && tab === "assistant";
  const latest = useRef({ show, shown });
  latest.current = { show, shown };
  const lend = useCallback((next: PanelTab | null) => setLent(latest.current.shown ? null : next), []);
  useEffect(() => {
    if (asked && !latest.current.shown) latest.current.show(true, "assistant");
  }, [asked]);
  const wasShown = useRef(asked);
  useEffect(() => {
    if (shown === wasShown.current) return;
    wasShown.current = shown;
    if (shown !== asked) setAssistant?.(shown, true);
  }, [shown, asked, setAssistant]);

  return { open, beside, tab, tabs, setOpen, select, restore, lend };
}

const TAB_LABELS = { site: "panel.site", today: "panel.today", comments: "comments.tab", assistant: "assistant.open" } as const;

/** The letters the tabs have room for, with two counts, in the panel beside the page. */
const WORDS_FIT = 25;

const TAB_ICONS = { site: "site", today: "clock", comments: "comment", assistant: "spark" } as const;

export interface FramePanelProps {
  ref?: Ref<HTMLElement>;
  panel: PanelState;
  /** The reviews that wait for the person. */
  waiting: Waiting;
  /** The section the page belongs to when its own address isn't in one (an entry's editor). */
  owner: string | null;
  /** Closes the panel, with the focus back on the button that opens it. */
  onClose: () => void;
  /** A link in the panel was followed. */
  onPick: () => void;
  find: FindKey;
  /** Given the elements a page's own content is drawn into, at the top of a tab. */
  slotRef: (place: PanelPlace) => Ref<HTMLDivElement>;
  /** The page's own content has the Site tab: the site's pages wait behind it. */
  taken: boolean;
}

export function FramePanel({ ref, panel, waiting, owner, onClose, onPick, find, slotRef, taken }: FramePanelProps) {
  const { t } = useI18n();
  const { open, tab } = panel;
  const waits = useAssistantIfAny()?.waits ?? null;
  const words = useWaitsWords(waits);
  const [finding, setFinding] = useState(false);
  const openComments = useComments()?.site.total ?? 0;
  // Four tabs don't fit in words in any language, and three not in the longest (French).
  const crowded = panel.tabs.length > 3 || panel.tabs.reduce((letters, id) => letters + t(TAB_LABELS[id]).length, 0) > WORDS_FIT;
  const number = (shown: number | string, words: string) => ({ drawn: <span className="tab-number">{shown}</span>, words });
  const markOf = (id: PanelTab): NonNullable<TabItem<PanelTab>["mark"]> | null => {
    if (id === "today") return waiting.count === null ? null : number(waiting.count, t("today.tab", { count: waiting.count }));
    if (id === "comments") return openComments === 0 ? null : number(openComments > 99 ? "99+" : openComments, t("comments.tab.open", { count: openComments }));
    return id === "assistant" && waits !== null && words !== null ? { drawn: <WaitsMark waits={waits} />, words } : null;
  };
  const items: TabItem<PanelTab>[] = panel.tabs.map((id) => ({
    id,
    label: t(TAB_LABELS[id]),
    // Where the words don't fit, the one shown says its name and the others are their icons.
    ...(crowded && id !== tab ? { icon: TAB_ICONS[id], short: true } : {}),
    mark: markOf(id),
  }));
  const root = useRef<HTMLElement>(null);
  useImperativeHandle(ref, () => root.current!, []);
  const drawn = useRef(new Set<PanelTab>());
  if (open) drawn.current.add(tab);
  // Where each tab was scrolled to, and Find's results, which take the Site tab's place. In a low window the panel scrolls instead of the tab (styles.css), so both are kept.
  const scrolled = useRef(new Map<PanelTab | "find" | "list", { panel: number; body: number }>());
  const showing = tab === "site" && finding ? "find" : tab === "site" && taken ? "list" : tab;
  const bodyOf = (id: PanelTab) => document.getElementById(tabIds("panel", id).panel);
  const onScroll = (event: UIEvent<HTMLElement>) => {
    const body = bodyOf(tab);
    if (open && root.current && (event.target === root.current || event.target === body)) scrolled.current.set(showing, { panel: root.current.scrollTop, body: body?.scrollTop ?? 0 });
  };
  useLayoutEffect(() => {
    const body = bodyOf(tab);
    if (!open || !root.current || !body) return;
    // Results begin at their top each time.
    const at = showing === "find" ? undefined : scrolled.current.get(showing);
    root.current.scrollTop = at?.panel ?? 0;
    body.scrollTop = at?.body ?? 0;
    // The assistant's tab may have taken the focus as it showed: that stays in view.
    if (body.contains(document.activeElement)) document.activeElement?.scrollIntoView?.({ block: "nearest" });
  }, [open, tab, showing]);
  const picked = (event: MouseEvent) => {
    // A link opened in another tab leaves this one as it is.
    if (event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
    if ((event.target as Element).closest("a[href]")) onPick();
  };
  return (
    <aside ref={root} id="panel" className="side-panel" aria-label={t("panel.label")} hidden={!open} onClick={picked} onScrollCapture={onScroll} data-testid="panel">
      <TabBar
        className="panel-tabs"
        label={t("panel.tabs")}
        prefix="panel"
        tabs={items}
        selected={tab}
        onSelect={(id, by) => panel.select(id, by === "keys")}
        end={
          <AriaButton className="icon-button" aria-label={t("panel.close")} onPress={onClose} data-testid="panel-close">
            <Icon name="close" />
          </AriaButton>
        }
      />
      {panel.tabs.map((id) => {
        const ids = tabIds("panel", id);
        return (
          <div key={id} id={ids.panel} className="side-panel-body" data-tab={id} role="tabpanel" aria-labelledby={ids.tab} hidden={id !== tab}>
            {id === "site" && drawn.current.has(id) ? <Find find={find} finding={finding} onFinding={setFinding} onPick={onPick} onToday={() => panel.select("today")} /> : null}
            {id === "assistant" || id === "comments" ? null : <div className="panel-slot" ref={slotRef(id)} hidden={id === "site" && finding} />}
            {!drawn.current.has(id) ? null : id === "site" ? (
              <div className="site-tab" hidden={finding || taken}>
                <SiteTab shown={open && id === tab && !finding && !taken} onPick={onPick} />
              </div>
            ) : id === "today" ? (
              <Today shown={open && id === tab} waiting={waiting} onPick={onPick} />
            ) : id === "comments" ? (
              <CommentsTab shown={open && id === tab} />
            ) : (
              <AssistantPanel variant="tab" shown={open && id === tab} onClose={onClose} />
            )}
          </div>
        );
      })}
      <div className="side-panel-foot">
        <PanelLinks place="foot" label={t("panel.more")} owner={owner} />
        <PersonMenu />
      </div>
    </aside>
  );
}

/** The sections of one place in the panel, those the person has. */
function PanelLinks({ place, label, owner }: { place: SectionPlace; label: string; owner: string | null }) {
  const sections = useSections().filter((s) => s.place === place);
  if (sections.length === 0) return null;
  return (
    <nav className={place === "foot" ? "panel-nav panel-nav-foot" : "panel-nav"} aria-label={label}>
      <ul className="nav-list">
        {sections.map((s) => {
          const content = (
            <>
              <Icon name={s.icon} />
              <span>{s.label}</span>
            </>
          );
          return (
            <li key={s.to}>
              {s.extension !== undefined ? (
                <Link to="/$section/$" params={{ section: s.extension, _splat: "" }} className="nav-link" title={s.label} activeOptions={{ exact: s.exact }} activeProps={{ "aria-current": "page" }} {...(owner === s.to ? { "aria-current": "true" as const } : {})}>
                  {content}
                </Link>
              ) : (
                <Link to={s.to as SectionPath} className="nav-link" activeOptions={{ exact: s.exact }} activeProps={{ "aria-current": "page" }} {...(owner === s.to ? { "aria-current": "true" as const } : {})}>
                  {content}
                </Link>
              )}
            </li>
          );
        })}
      </ul>
    </nav>
  );
}
