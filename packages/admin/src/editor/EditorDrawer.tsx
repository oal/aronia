// The entry's drawer (docs/spec/13-admin.md#the-drawer), on the right of the stage: every field of the entry, what a check
// found, its details and its history, as tabs. From 821 px it stands beside the stage; on a phone it lies over it, with
// the bar still there. It is closed at first; what the person opens or closes beside the page is remembered (model/drawer.ts),
// and what the editor opens for them (a problem's field, a region clicked) isn't.
import { useCallback, useEffect, useRef, useState, type RefObject } from "react";
import { Button as AriaButton } from "react-aria-components";
import { useSessionInfo } from "../app.js";
import { Icon } from "../components/icons.js";
import { useI18n } from "../i18n/i18n.js";
import { readDrawer, writeDrawer, type DrawerChoice, type DrawerTab } from "../model/drawer.js";
import { TabBar, useMediaQuery, type TabItem } from "./preview/layout.js";

/** From this width the drawer stands beside the stage; below it, it lies over it. */
export const DRAWER_BESIDE = "(min-width: 821px)";

/** The prefix of the drawer's tabs and panels (`tabIds`). */
export const DRAWER_TABS = "editor-inspector";

export interface DrawerState {
  open: boolean;
  /** Beside the stage, rather than over it. */
  beside: boolean;
  tab: DrawerTab;
  /** Opens at a tab for the person: not remembered. */
  show: (tab: DrawerTab) => void;
  /** The person's own choice: remembered where the drawer stands beside the stage. */
  choose: (choice: Partial<DrawerChoice>) => void;
  /** Closes it where it lies over the stage. */
  uncover: () => void;
}

/** The drawer's state; `element` is the drawer itself. */
export function useDrawer(element: RefObject<HTMLElement | null>): DrawerState {
  const user = useSessionInfo()?.user.id ?? null;
  const beside = useMediaQuery(DRAWER_BESIDE);
  const [state, setState] = useState<DrawerChoice>(() => readDrawer(user));
  // Whether it is open over the stage isn't remembered: it starts closed there each time.
  const [over, setOver] = useState(false);
  // The person is known a moment after the page opens: their choice is read again then.
  const readFor = useRef(user);
  useEffect(() => {
    if (readFor.current === user) return;
    readFor.current = user;
    setState(readDrawer(user));
  }, [user]);
  // The phone turned, or the window went over the breakpoint: a drawer the person is writing in stays open.
  const [was, setWas] = useState(beside);
  if (was !== beside) {
    setWas(beside);
    if ((was ? state.open : over) && element.current?.contains(document.activeElement)) {
      if (beside) setState((now) => ({ ...now, open: true }));
      else setOver(true);
    }
  }
  const open = beside ? state.open : over;
  const latest = useRef({ state, open });
  latest.current = { state, open };
  const change = useCallback(
    (next: DrawerChoice) => {
      if (beside) setState(next);
      else {
        setOver(next.open);
        setState((now) => ({ ...now, tab: next.tab }));
      }
    },
    [beside],
  );
  const show = useCallback((tab: DrawerTab) => change({ open: true, tab }), [change]);
  const choose = useCallback(
    (choice: Partial<DrawerChoice>) => {
      const next = { open: latest.current.open, tab: latest.current.state.tab, ...choice };
      change(next);
      if (beside) writeDrawer(user, next);
    },
    [change, beside, user],
  );
  const uncover = useCallback(() => setOver(false), []);
  return { open, beside, tab: state.tab, show, choose, uncover };
}

/** The drawer's head: the entry's name and type, the button that closes it, and its tabs. */
export function DrawerHead({ title, typeName, tabs, tab, onTab, onClose }: { title: string; typeName: string; tabs: readonly TabItem<DrawerTab>[]; tab: DrawerTab; onTab: (tab: DrawerTab) => void; onClose: () => void }) {
  const { t } = useI18n();
  return (
    <header className="editor-drawer-head">
      <div className="editor-drawer-name">
        <h2 className="editor-drawer-title">{title}</h2>
        <p className="editor-drawer-type">{typeName}</p>
      </div>
      <AriaButton className="icon-button" aria-label={t("drawer.close")} onPress={onClose} data-testid="editor-drawer-close">
        <Icon name="close" />
      </AriaButton>
      <TabBar label={t("editor.inspector")} prefix={DRAWER_TABS} tabs={tabs} selected={tab} onSelect={onTab} className="panel-tabs editor-drawer-tabs" />
    </header>
  );
}
