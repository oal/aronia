// What an entry puts in the bar (docs/spec/13-admin.md#the-bar): its modes as one joined control, who else is editing it and
// its save state, the button for the drawer, the main action, and the rest in the "…" menu. Presentational: the editor
// gives each what to show and what it does.
import { Link } from "@tanstack/react-router";
import type { Ref } from "react";
import { Button as AriaButton, Menu, MenuItem, MenuTrigger, Popover, Separator, ToggleButton, ToggleButtonGroup } from "react-aria-components";
import { Icon, type IconName } from "../components/icons.js";
import { initials } from "../components/PersonMenu.js";
import { Button } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import type { EditorMode } from "./search.js";
import type { SaveState } from "./session.js";

const MODES = {
  browse: { icon: "point", label: "mode.browse", hint: "mode.browse.hint" },
  edit: { icon: "pencil", label: "mode.edit", hint: "mode.edit.hint" },
  translate: { icon: "globe", label: "mode.translate", hint: "mode.translate.hint" },
} as const;

/** Browse, Edit and Translate, as one control. */
export function ModeControl({ modes, mode, onChange }: { modes: readonly EditorMode[]; mode: EditorMode; onChange: (mode: EditorMode) => void }) {
  const { t } = useI18n();
  return (
    <ToggleButtonGroup
      className="bar-segments"
      aria-label={t("mode.label")}
      selectionMode="single"
      disallowEmptySelection
      selectedKeys={[mode]}
      onSelectionChange={(keys) => {
        const next = modes.find((m) => keys.has(m));
        if (next && next !== mode) onChange(next);
      }}
      data-testid="editor-mode"
    >
      {modes.map((id) => (
        <ToggleButton key={id} id={id} className="bar-segment" data-testid={`editor-mode-${id}`}>
          {/* The tooltip is the content's own: the button takes no title. */}
          <span className="bar-segment-body" title={t(MODES[id].hint)}>
            <Icon name={MODES[id].icon} />
            <span className="bar-segment-label">{t(MODES[id].label)}</span>
          </span>
        </ToggleButton>
      ))}
    </ToggleButtonGroup>
  );
}

/** Whether what is typed is saved: an icon and a word, with Try again when it couldn't be. */
export function SaveIndicator({ state, savedAt, onRetry }: { state: SaveState; savedAt: string | null; onRetry: () => void }) {
  const { t } = useI18n();
  const time = savedAt ? new Date(savedAt).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" }) : null;
  return (
    <>
      <span className="bar-state" data-testid="save-state" data-state={state} title={state === "saved" && time ? t("editor.save.savedAt", { time }) : undefined}>
        <Icon name={state === "saved" ? "check" : state === "saving" ? "reload" : "alert"} />
        <span>{state === "saved" ? t("editor.save.saved") : state === "saving" ? t("editor.save.saving") : state === "unsaved" ? t("editor.save.unsaved") : t("editor.save.attention")}</span>
      </span>
      {state === "unsaved" ? (
        <Button size="sm" onPress={onRetry} data-testid="save-retry">
          {t("editor.save.retry")}
        </Button>
      ) : null}
    </>
  );
}

/** Someone else with the entry open: a person by their initials, an agent by its spark. */
export interface Holder {
  key: string;
  name: string;
  agent: boolean;
}

/** Who else is editing: their marks, the names for assistive technology and as a tooltip. */
export function Holders({ others }: { others: readonly Holder[] }) {
  const i18n = useI18n();
  const { t } = i18n;
  if (others.length === 0) return null;
  const words = t("editor.openBy", { names: i18n.list(others.map((h) => h.name)) });
  return (
    <span className="bar-others" data-testid="editor-others" title={words}>
      <span className="bar-avatars" aria-hidden="true">
        {others.slice(0, 3).map((h) => (
          <span key={h.key} className={`avatar avatar-sm${h.agent ? " avatar-agent" : ""}`}>
            {h.agent ? <Icon name="spark" /> : initials(h.name)}
          </span>
        ))}
      </span>
      <span className="visually-hidden">{words}</span>
    </span>
  );
}

/** An entry of the bar's "…" menu. */
export interface BarMenuItem {
  id: string;
  label: string;
  icon: IconName;
  danger?: boolean;
  disabled?: boolean;
  /** Drawn after a separator (the actions that remove something go last, apart). */
  apart?: boolean;
}

/** The main action: what a press does now, or that there is nothing to do. */
export type MainAction =
  | { kind: "publish"; label: string; /** What a phone has room for. */ short: string; icon: IconName; disabled?: boolean }
  /** Something stops it: how much, and the press goes to it. */
  | { kind: "fix"; count: number }
  | { kind: "nothing" }
  /** Someone else has it now, for approval: the way to what was asked. */
  | { kind: "request"; changeset: string };

export function EntryActions({
  drawer,
  main,
  onMain,
  menu,
  onMenu,
  busy = false,
}: {
  drawer: { open: boolean; label: string; onToggle: () => void; ref?: Ref<HTMLButtonElement> };
  main: MainAction | null;
  onMain: () => void;
  menu: readonly BarMenuItem[];
  onMenu: (id: string) => void;
  /** The next entry is being read: nothing here acts on the one before it. */
  busy?: boolean;
}) {
  const { t } = useI18n();
  const first = menu.filter((a) => !a.apart);
  const apart = menu.filter((a) => a.apart);
  const item = (a: BarMenuItem) => (
    <MenuItem key={a.id} id={a.id} className={`menu-item${a.danger ? " menu-item-danger" : ""}`} textValue={a.label} isDisabled={a.disabled ?? false} data-testid={`editor-menu-${a.id}`}>
      <Icon name={a.icon} />
      {a.label}
    </MenuItem>
  );
  return (
    <>
      <span className="bar-tools">
        <button ref={drawer.ref} type="button" className="bar-button bar-drawer" aria-expanded={drawer.open} aria-controls="editor-drawer" title={drawer.label} onClick={drawer.onToggle} data-testid="editor-drawer-toggle">
          <Icon name="list" />
          <span className="bar-button-label">{drawer.label}</span>
        </button>
        {menu.length > 0 ? (
          <MenuTrigger>
            <AriaButton className="bar-button bar-icon-button" aria-label={t("discard.more")} isDisabled={busy} data-testid="editor-more">
              <Icon name="more" />
            </AriaButton>
            <Popover className="popover menu-popover" placement="top end" offset={8}>
              <Menu className="menu" aria-label={t("discard.more")} onAction={(key) => onMenu(String(key))}>
                {first.map(item)}
                {first.length > 0 && apart.length > 0 ? <Separator className="menu-separator" /> : null}
                {apart.map(item)}
              </Menu>
            </Popover>
          </MenuTrigger>
        ) : null}
      </span>
      {main === null ? null : main.kind === "nothing" ? (
        <span className="bar-nothing" data-testid="editor-nothing">
          <Icon name="check" />
          <span className="bar-long">{t("bar.nothing")}</span>
          <span className="bar-short" aria-hidden="true">
            {t("bar.nothing.short")}
          </span>
        </span>
      ) : main.kind === "request" ? (
        <Link to="/changesets/$id" params={{ id: main.changeset }} className="button button-secondary" data-testid="editor-request">
          <span className="bar-long">{t("approval.seeRequest")}</span>
          <span className="bar-short" aria-hidden="true">
            {t("approval.seeRequest.short")}
          </span>
        </Link>
      ) : main.kind === "fix" ? (
        <Button className="bar-fix" icon="alert" onPress={onMain} isDisabled={busy} data-testid="editor-problems-link">
          {t("bar.fix", { count: main.count })}
        </Button>
      ) : (
        <Button variant="primary" icon={main.icon} onPress={onMain} isDisabled={busy || (main.disabled ?? false)} data-testid="editor-publish">
          <span className="bar-long">{main.label}</span>
          <span className="bar-short" aria-hidden="true">
            {main.short}
          </span>
        </Button>
      )}
    </>
  );
}
