// Who is signed in, at the panel's foot (docs/spec/13-admin.md#structure): the person's initials, which open a menu with
// their name, Settings, Help and Sign out. The name is the button's name too.
import { useNavigate, useRouterState } from "@tanstack/react-router";
import { useState } from "react";
import { Button as AriaButton, Header, Menu, MenuItem, MenuSection, MenuTrigger, Popover, Separator } from "react-aria-components";
import { describeProblem } from "../api.js";
import { useApp, useSessionInfo } from "../app.js";
import { useI18n } from "../i18n/i18n.js";
import { chapterFor, GUIDE } from "../model/guide.js";
import { wellKnownName } from "../model/review.js";
import { Icon } from "./icons.js";
import { Notice } from "./ui.js";

/** The person's initials for the menu button (from a name, else an email or id). */
export function initials(name: string): string {
  const words = name
    .replace(/@.*$/, "")
    .split(/[\s._-]+/)
    .filter(Boolean);
  const letters = words.length > 1 ? [words[0]![0], words[words.length - 1]![0]] : [words[0]?.[0], words[0]?.[1]];
  return letters.filter(Boolean).join("").toUpperCase() || "?";
}

/** The signed-in person's name as the admin shows it. */
export function usePersonName(): { name: string; email: string | null } {
  const { t } = useI18n();
  const info = useSessionInfo();
  if (!info) return { name: "", email: null };
  const name = wellKnownName(info.user, { t }) ?? info.user.name ?? info.user.email ?? info.user.id;
  return { name, email: info.user.email && info.user.email !== name ? info.user.email : null };
}

/** Signs out; a refusal is shown beside the menu. */
export function useSignOut(): { signOut: () => Promise<void>; problem: string | null } {
  const i18n = useI18n();
  const { session } = useApp();
  const [problem, setProblem] = useState<string | null>(null);
  const signOut = async () => {
    try {
      await session.signOut();
    } catch (error) {
      setProblem(describeProblem(error, i18n).message);
    }
  };
  return { signOut, problem };
}

export function SignOutProblem({ problem }: { problem: string | null }) {
  if (!problem) return null;
  return (
    <div className="header-problem">
      <Notice tone="danger" role="alert">
        <p>{problem}</p>
      </Notice>
    </div>
  );
}

export function PersonMenu({ defaultOpen = false }: { defaultOpen?: boolean }) {
  const { t, lang } = useI18n();
  const chapter = chapterFor(useRouterState({ select: (s) => s.location.pathname }));
  const english = lang === "en" ? null : <span className="menu-item-detail">{t("help.language")}</span>;
  const navigate = useNavigate();
  const { name, email } = usePersonName();
  const { signOut, problem } = useSignOut();
  return (
    <>
      <MenuTrigger defaultOpen={defaultOpen}>
        <AriaButton className="person-button">
          <span className="avatar" aria-hidden="true">
            {initials(name)}
          </span>
          <span className="visually-hidden">
            {name} {t("shell.accountMenu")}
          </span>
        </AriaButton>
        <Popover className="popover menu-popover person-popover" placement="top start" offset={8}>
          <Menu
            className="menu"
            aria-label={t("shell.accountMenu")}
            onAction={(key) => {
              if (key === "settings") void navigate({ to: "/settings" });
              else if (key === "signout") void signOut();
            }}
          >
            <MenuSection className="menu-section">
              <Header className="menu-header">
                <span className="menu-header-name">{name}</span>
                {email ? <span className="menu-header-detail">{email}</span> : null}
              </Header>
              <MenuItem id="settings" className="menu-item" textValue={t("nav.settings")}>
                <Icon name="settings" />
                {t("nav.settings")}
              </MenuItem>
            </MenuSection>
            <Separator className="menu-separator" />
            <MenuSection className="menu-section">
              <Header className="menu-heading">{t("help.title")}</Header>
              {chapter ? (
                <MenuItem id="chapter" className="menu-item" textValue={t(chapter.label)} href={chapter.href} target="_blank" rel="noreferrer">
                  <Icon name="info" />
                  <span className="menu-item-text">
                    <span>{t(chapter.label)}</span>
                    <span className="menu-item-detail">{t("help.here")}</span>
                  </span>
                  <NewTab />
                </MenuItem>
              ) : null}
              <MenuItem id="guide" className="menu-item" textValue={t("help.guide")} href={GUIDE} target="_blank" rel="noreferrer">
                <Icon name="file" />
                <span className="menu-item-text">
                  <span>{t("help.guide")}</span>
                  {english}
                </span>
                <NewTab />
              </MenuItem>
            </MenuSection>
            <Separator className="menu-separator" />
            <MenuSection className="menu-section">
              <MenuItem id="signout" className="menu-item" textValue={t("shell.signOut")}>
                <Icon name="signOut" />
                {t("shell.signOut")}
              </MenuItem>
            </MenuSection>
          </Menu>
        </Popover>
      </MenuTrigger>
      <SignOutProblem problem={problem} />
    </>
  );
}

function NewTab() {
  const { t } = useI18n();
  return (
    <>
      <Icon name="external" className="menu-item-end" />
      <span className="visually-hidden"> ({t("diff.newTab")})</span>
    </>
  );
}
