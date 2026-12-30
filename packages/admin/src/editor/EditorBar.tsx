// What an entry puts in the bar (docs/spec/13-admin.md#the-bar): its modes as one joined control, who else is editing it and
// its save state, the button for the drawer, the main action, and the rest in the "…" menu. Presentational: the editor
// gives each what to show and what it does.
import { Link } from "@tanstack/react-router";
import type { Ref } from "react";
import { MenuItem, MenuSection, ToggleButton, ToggleButtonGroup } from "react-aria-components";
import { BarMenu, type BarMenuItem, type BarMenuPage } from "../components/BarMenu.js";
import { Icon, type IconName } from "../components/icons.js";
import { initials } from "../components/PersonMenu.js";
import { Button } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import type { PlainKey } from "../i18n/types.js";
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

/**
 * The modes where a phone's bar has room for one button: Edit, lit while the person edits (Translate while they translate);
 * pressed again it goes back to browsing. The "…" menu has all of them (`ModeItems`).
 */
export function ModeToggle({ modes, mode, onChange }: { modes: readonly EditorMode[]; mode: EditorMode; onChange: (mode: EditorMode) => void }) {
  const { t } = useI18n();
  // What the entry shows when nothing is lit: its page, or, without one, its form.
  const rest = modes.includes("browse") ? "browse" : "edit";
  const shown = mode !== rest ? mode : (modes.find((m) => m !== rest) ?? mode);
  return (
    <ToggleButton className="bar-mode" isSelected={mode !== rest} onChange={(on) => onChange(on ? shown : rest)} data-testid={`editor-mode-${shown}`}>
      {t(MODES[shown].label)}
    </ToggleButton>
  );
}

/** The modes at the top of a phone's "…" menu, each with what it does. */
export function ModeItems({ modes, mode, onChange }: { modes: readonly EditorMode[]; mode: EditorMode; onChange: (mode: EditorMode) => void }) {
  const { t } = useI18n();
  return (
    <MenuSection className="menu-section" aria-label={t("mode.label")} selectionMode="single" disallowEmptySelection selectedKeys={[`mode:${mode}`]}>
      {modes.map((id) => (
        <MenuItem key={id} id={`mode:${id}`} className="menu-item" textValue={t(MODES[id].label)} onAction={() => (id === mode ? undefined : onChange(id))} data-testid={`editor-menu-mode-${id}`}>
          <Icon name={id === mode ? "check" : MODES[id].icon} />
          <span className="menu-item-text">
            <span>{t(MODES[id].label)}</span>
            <span className="menu-item-detail">{t(MODES[id].hint)}</span>
          </span>
        </MenuItem>
      ))}
    </MenuSection>
  );
}

/** Whether what is typed is saved: an icon and a word, with Try again when it couldn't be. */
export function SaveIndicator({ state, savedAt, onRetry }: { state: SaveState; savedAt: string | null; /** Null where nothing failed, and where trying again is the main action. */ onRetry: (() => void) | null }) {
  const { t } = useI18n();
  const time = savedAt ? new Date(savedAt).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" }) : null;
  return (
    <>
      <span className="bar-state" data-testid="save-state" data-state={state} title={state === "saved" && time ? t("editor.save.savedAt", { time }) : undefined}>
        <Icon name={state === "saved" ? "check" : state === "saving" ? "reload" : "alert"} />
        <span>{state === "saved" ? t("editor.save.saved") : state === "saving" ? t("editor.save.saving") : state === "unsaved" ? t("editor.save.unsaved") : t("editor.save.attention")}</span>
      </span>
      {onRetry !== null ? (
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

/** The main action: what a press does now, or that there is nothing to do. */
export type MainAction =
  | { kind: "publish"; label: string; /** What a phone has room for. */ short: string; icon: IconName; disabled?: boolean }
  /** Two texts to choose between, in this many fields: the press goes to the first. */
  | { kind: "decide"; count: number }
  /** Something stops it: how much, and the press goes to it. */
  | { kind: "fix"; count: number }
  /** What is typed didn't arrive, and the bar has no other room for the button that sends it again. */
  | { kind: "retry" }
  /** `says`: what waits elsewhere, where nothing here is new. */
  | { kind: "nothing"; says?: PlainKey }
  /** Someone else has it now, for approval: the way to what was asked. */
  | { kind: "request"; changeset: string };

/** What a phone's bar has no buttons for, in its "…" menu: the modes, and lists of their own (the language, how the page is shown). */
export interface CompactMenu {
  modes: { modes: readonly EditorMode[]; mode: EditorMode; onChange: (mode: EditorMode) => void } | null;
  pages: readonly BarMenuPage[];
}

export function EntryActions({
  drawer,
  main,
  onMain,
  menu,
  onMenu,
  busy = false,
  compact = null,
}: {
  drawer: { open: boolean; label: string; onToggle: () => void; ref?: Ref<HTMLButtonElement> };
  main: MainAction | null;
  onMain: () => void;
  menu: readonly BarMenuItem[];
  onMenu: (id: string) => void;
  /** The next entry is being read: nothing here acts on the one before it. */
  busy?: boolean;
  /** On a phone: the drawer is in the menu too. Null where there is room for buttons. */
  compact?: CompactMenu | null;
}) {
  const { t } = useI18n();
  const items = menu.map((item) => ({ testId: `editor-menu-${item.id}`, ...item }));
  // Over the page the drawer has its own way to close.
  const opens: BarMenuItem[] = compact === null || drawer.open ? [] : [{ id: DRAWER, label: drawer.label, icon: "list", testId: "editor-drawer-toggle" }];
  return (
    <>
      <span className="bar-tools">
        {compact === null ? (
          <button ref={drawer.ref} type="button" className="bar-button bar-drawer" aria-expanded={drawer.open} aria-controls="editor-drawer" title={drawer.label} onClick={drawer.onToggle} data-testid="editor-drawer-toggle">
            <Icon name="list" />
            <span className="bar-button-label">{drawer.label}</span>
          </button>
        ) : null}
        <BarMenu
          ref={compact === null ? undefined : drawer.ref}
          testId="editor-more"
          top={
            compact === null ? null : (
              <>
                {compact.modes ? <ModeItems {...compact.modes} /> : null}
                {opens.map((o) => (
                  <MenuItem key={o.id} id={o.id} className="menu-item" textValue={o.label} onAction={drawer.onToggle} data-testid={o.testId}>
                    <Icon name={o.icon} />
                    {o.label}
                  </MenuItem>
                ))}
              </>
            )
          }
          pages={compact?.pages ?? []}
          items={items}
          onAction={onMenu}
          isDisabled={busy}
        />
      </span>
      {main === null ? null : main.kind === "nothing" ? (
        <span className="bar-nothing" data-testid="editor-nothing">
          <Icon name={main.says ? "clock" : "check"} />
          <span className="bar-long">{t(main.says ?? "bar.nothing")}</span>
          <span className="bar-short" aria-hidden="true">
            {t(main.says ?? "bar.nothing.short")}
          </span>
        </span>
      ) : main.kind === "request" ? (
        <Link to="/changesets/$id" params={{ id: main.changeset }} className="button button-secondary" data-testid="editor-request">
          <span className="bar-long">{t("approval.seeRequest")}</span>
          <span className="bar-short" aria-hidden="true">
            {t("approval.seeRequest.short")}
          </span>
        </Link>
      ) : main.kind === "retry" ? (
        <Button variant="primary" onPress={onMain} data-testid="save-retry">
          {t("editor.save.retry")}
        </Button>
      ) : main.kind === "decide" ? (
        <Button className="bar-fix" icon="alert" aria-label={t("bar.decide", { count: main.count })} onPress={onMain} isDisabled={busy} data-testid="editor-decide">
          <span className="bar-long">{t("bar.decide", { count: main.count })}</span>
          <span className="bar-short" aria-hidden="true">
            {t("bar.decide.short", { count: main.count })}
          </span>
        </Button>
      ) : main.kind === "fix" ? (
        <Button className="bar-fix" icon="alert" aria-label={t("bar.fix", { count: main.count })} onPress={onMain} isDisabled={busy} data-testid="editor-problems-link">
          <span className="bar-long">{t("bar.fix", { count: main.count })}</span>
          <span className="bar-short" aria-hidden="true">
            {t("bar.fix.short", { count: main.count })}
          </span>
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

const DRAWER = "drawer";
