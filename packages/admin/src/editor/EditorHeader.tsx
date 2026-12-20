// The entry editor's header (docs/spec/13-admin.md#layout), two rows above the preview and the form. The first: the
// entry's title, the save state and the actions (Preview in the narrow arrangement, History, the primary action:
// Publish…, Request review or the changeset's Publish…), with the rest in its "…" menu. The second, quieter: where edits
// go (the changeset's token in its colour, or the shared draft's, neutral), the type, the locale switcher, Translate,
// who else has the entry open (an agent by its spark and name), and at its end how many problems the last check found,
// a link to them. Presentational: the editor gives it what to show and what each action does.
import { Link } from "@tanstack/react-router";
import type { ReactNode, Ref } from "react";
import { Menu, MenuItem, MenuTrigger, Popover, Separator, ToggleButton, ToggleButtonGroup } from "react-aria-components";
import { Icon, type IconName } from "../components/icons.js";
import { initials } from "../components/PersonMenu.js";
import { Badge, Button } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";

/** An entry of the header's "…" menu. */
export interface HeaderAction {
  id: string;
  label: string;
  icon: IconName;
  danger?: boolean;
  disabled?: boolean;
  /** Drawn after a separator (the actions that remove something go last, apart). */
  apart?: boolean;
}

/** Someone else with the entry open: a person by their initials, an agent by its spark. */
export interface HeaderHolder {
  key: string;
  name: string;
  agent: boolean;
}

export interface EditorHeaderProps {
  title: string;
  typeName: string;
  /** Where edits go: a changeset (its name; an agent's has the spark), or the shared draft. */
  layer: { changeset: string | null; name: string; agent: boolean };
  /** The save state (the editor's indicator). */
  save: ReactNode;
  /** The locale switcher, for a localized entry. */
  locales?: ReactNode;
  /** Translation mode's toggle, for a localized entry. */
  translate?: { on: boolean; onChange: (on: boolean) => void } | null;
  others?: readonly HeaderHolder[];
  /** How many problems the last check found (nothing shows for none, or before a check). */
  problems?: number | null;
  onProblems?: () => void;
  onHistory?: (() => void) | null;
  primary?: { label: string; icon: IconName; onPress: () => void; disabled?: boolean } | null;
  menu?: readonly HeaderAction[];
  onMenu?: (id: string) => void;
  /**
   * Preview: in the narrow arrangement it opens the preview sheet; in the write arrangement (`toggle`) it shows or hides
   * the side column's preview.
   */
  preview?: { open: boolean; onOpen: () => void; ref?: Ref<HTMLButtonElement>; toggle?: boolean } | null;
  /** A `[WriteMode]` type's switch between Write and Canvas (not while translating). */
  arrangement?: { value: "write" | "canvas"; onChange: (value: "write" | "canvas") => void } | null;
}

export function EditorHeader({ title, typeName, layer, save, locales, translate, others = [], problems = null, onProblems, onHistory, primary, menu = [], onMenu, preview, arrangement }: EditorHeaderProps) {
  const i18n = useI18n();
  const { t } = i18n;
  const first = menu.filter((a) => !a.apart);
  const apart = menu.filter((a) => a.apart);
  const item = (a: HeaderAction) => (
    <MenuItem key={a.id} id={a.id} className={`menu-item${a.danger ? " menu-item-danger" : ""}`} textValue={a.label} isDisabled={a.disabled ?? false}>
      <Icon name={a.icon} />
      {a.label}
    </MenuItem>
  );
  return (
    <header className="editor-header" data-testid="editor-header">
      <div className="editor-row">
        <h1 className="editor-title">{title}</h1>
        <div className="editor-actions">
          {save}
          {arrangement ? (
            <ToggleButtonGroup
              className="preview-devices editor-arrangement"
              aria-label={t("write.arrangement")}
              selectionMode="single"
              disallowEmptySelection
              selectedKeys={[arrangement.value]}
              onSelectionChange={(keys) => {
                const next = [...keys][0];
                if ((next === "write" || next === "canvas") && next !== arrangement.value) arrangement.onChange(next);
              }}
              data-testid="editor-arrangement"
            >
              {(["write", "canvas"] as const).map((value) => (
                <ToggleButton key={value} id={value} className="preview-device" data-testid={`editor-arrangement-${value}`}>
                  <Icon name={value === "write" ? "pencil" : "desktop"} />
                  <span>{value === "write" ? t("write.choice.write") : t("write.choice.canvas")}</span>
                </ToggleButton>
              ))}
            </ToggleButtonGroup>
          ) : null}
          {preview?.toggle ? (
            <ToggleButton ref={preview.ref} className="button button-quiet button-sm" isSelected={preview.open} onChange={preview.onOpen} data-testid="editor-preview-open">
              <Icon name="preview" />
              {t("preview.title")}
            </ToggleButton>
          ) : preview ? (
            <Button ref={preview.ref} size="sm" variant="quiet" icon="preview" aria-haspopup="dialog" aria-expanded={preview.open} onPress={preview.onOpen} data-testid="editor-preview-open">
              {t("preview.title")}
            </Button>
          ) : null}
          {onHistory ? (
            <Button size="sm" variant="quiet" icon="history" onPress={onHistory}>
              {t("history.open")}
            </Button>
          ) : null}
          {primary ? (
            <Button variant="primary" icon={primary.icon} onPress={primary.onPress} isDisabled={primary.disabled ?? false} data-testid="editor-publish">
              {primary.label}
            </Button>
          ) : null}
          {menu.length > 0 ? (
            <MenuTrigger>
              <Button icon="more" className="editor-more" aria-label={t("discard.more")} data-testid="editor-more" />
              <Popover className="popover menu-popover" placement="bottom end" offset={6}>
                <Menu className="menu" aria-label={t("discard.more")} onAction={(key) => onMenu?.(String(key))}>
                  {first.map(item)}
                  {first.length > 0 && apart.length > 0 ? <Separator className="menu-separator" /> : null}
                  {apart.map(item)}
                </Menu>
              </Popover>
            </MenuTrigger>
          ) : null}
        </div>
      </div>
      <div className="editor-sub">
        {layer.changeset ? (
          <Link to="/changesets/$id" params={{ id: layer.changeset }} className="badge badge-tone-changeset editor-layer" data-testid="editor-layer">
            {layer.agent ? <Icon name="spark" className="agent-spark" /> : null}
            {layer.name}
          </Link>
        ) : (
          <Badge className="editor-layer" testId="editor-layer">
            {layer.name}
          </Badge>
        )}
        <span className="editor-type">{typeName}</span>
        {locales ? (
          <>
            <span className="editor-dot" aria-hidden="true" />
            {locales}
          </>
        ) : null}
        {translate ? (
          <ToggleButton className="editor-link toggle-link" isSelected={translate.on} onChange={translate.onChange} data-testid="translation-toggle">
            <Icon name="globe" />
            <span className="editor-link-label">{t("translation.toggle")}</span>
          </ToggleButton>
        ) : null}
        {others.length > 0 ? (
          <span className="editor-others" data-testid="editor-others">
            <span className="editor-avatars" aria-hidden="true">
              {others.slice(0, 3).map((h) =>
                h.agent ? (
                  <span key={h.key} className="avatar avatar-sm avatar-agent">
                    <Icon name="spark" />
                  </span>
                ) : (
                  <span key={h.key} className="avatar avatar-sm">
                    {initials(h.name)}
                  </span>
                ),
              )}
            </span>
            {t("editor.openBy", { names: i18n.list(others.map((h) => h.name)) })}
          </span>
        ) : null}
        {problems !== null && problems > 0 ? (
          <button type="button" className="editor-todo" onClick={onProblems} data-testid="editor-problems-link">
            <Icon name="alert" />
            {t("editor.problemsLink", { count: problems })}
          </button>
        ) : null}
      </div>
    </header>
  );
}
