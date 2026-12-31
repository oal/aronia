import { useMutation, useQueryClient } from "@tanstack/react-query";
import { Outlet } from "@tanstack/react-router";
import { useState } from "react";
import { Label, Radio, RadioGroup, Text } from "react-aria-components";
import { describeProblem, type ProblemView } from "../api.js";
import { useAccess, useApp, useSessionInfo, type Access } from "../app.js";
import { DocumentPage, DocumentPart, DocumentSection } from "../components/DocumentPage.js";
import type { PagePath } from "../components/frame.js";
import { Icon } from "../components/icons.js";
import { ProblemNotice } from "../components/Problem.js";
import { Button, Notice } from "../components/ui.js";
import { useI18n, type UiLanguage } from "../i18n/i18n.js";
import { pickLanguage } from "../i18n/language.js";
import type { PlainKey } from "../i18n/types.js";
import { methodLabel } from "../model/review.js";

const TABS: readonly { to: PagePath; label: PlainKey }[] = [
  { to: "/settings", label: "settings.tab.general" },
  { to: "/settings/passkeys", label: "settings.tab.passkeys" },
  { to: "/settings/connections", label: "settings.tab.connections" },
];

/** The person's own settings, reached from their picture at the panel's foot: a page each for the language and who is signed in, passkeys and connections. */
export function SettingsSection() {
  const { t } = useI18n();
  return (
    <DocumentSection label={t("settings.sections")} tabs={TABS.map((tab) => ({ ...tab, label: t(tab.label) }))}>
      <Outlet />
    </DocumentSection>
  );
}

/** Each language's own name, so a person finds theirs whatever language the page is in. */
const AUTONYMS: { readonly [L in UiLanguage]: string } = {
  en: "English",
  nb: "Norsk bokmål",
  da: "Dansk",
  sv: "Svenska",
  de: "Deutsch",
  fr: "Français",
};

const BROWSER = "browser";

/** General settings: the language (saved on the person's user, switching the page at once) and who is signed in. */
export function GeneralSettings() {
  const i18n = useI18n();
  const { t } = i18n;
  const { api, config, browserLanguages } = useApp();
  const client = useQueryClient();
  const access = useAccess();
  const [problem, setProblem] = useState<ProblemView | null>(null);
  const [saved, setSaved] = useState(false);
  const preference = access.data?.preferences?.language ?? null;
  const hasUser = access.data !== undefined && access.data.preferences !== null;
  const browserDefault = pickLanguage(null, browserLanguages, config.languages) as UiLanguage;

  const save = useMutation({
    mutationFn: (language: string | null) => api.call("users.setPreferences", { language }),
    onMutate: () => {
      setSaved(false);
      setProblem(null);
    },
    onSuccess: (result) => {
      // The page switches at once: access.mine's preferences are what the UI language is picked from.
      client.setQueryData<Access>(["access"], (old) => (old ? { ...old, preferences: { language: result.language } } : old));
      setSaved(true);
    },
    onError: (error) => setProblem(describeProblem(error, i18n)),
  });

  return (
    <DocumentPage title={t("settings.tab.general")} trail={[{ label: t("nav.settings") }]} lede={t("settings.general.lede")}>
      <DocumentPart id="language-heading" title={t("settings.language.title")} text={t("settings.language.text")}>
        {access.data !== undefined && !hasUser ? (
          <Notice tone="info">
            <p>{t("settings.language.noUser")}</p>
          </Notice>
        ) : null}
        <RadioGroup
          className="radio-group"
          value={preference ?? BROWSER}
          isDisabled={!hasUser || save.isPending}
          onChange={(value) => save.mutate(value === BROWSER ? null : value)}
        >
          <Label className="visually-hidden">{t("settings.language.title")}</Label>
          <Radio value={BROWSER} className="radio-card">
            <span className="radio-dot" aria-hidden="true" />
            <span className="radio-text">
              <span className="radio-label">{t("settings.language.browser")}</span>
              <Text slot="description" className="radio-description">
                {t("settings.language.browserNow", { language: i18n.languageName(browserDefault, true) })}
              </Text>
            </span>
          </Radio>
          {config.languages.map((language) => (
            <Radio key={language} value={language} className="radio-card">
              <span className="radio-dot" aria-hidden="true" />
              <span className="radio-text">
                <span className="radio-label" lang={language}>
                  {AUTONYMS[language]}
                </span>
                {i18n.languageName(language).toLocaleLowerCase(i18n.lang) !== AUTONYMS[language].toLocaleLowerCase(i18n.lang) ? (
                  <span className="radio-description">{i18n.languageName(language)}</span>
                ) : null}
              </span>
            </Radio>
          ))}
        </RadioGroup>
        <div className="section-status" aria-live="polite">
          {saved ? (
            <span className="saved">
              <Icon name="check" /> {t("settings.language.saved")}
            </span>
          ) : null}
        </div>
        {problem ? <ProblemNotice problem={problem} /> : null}
      </DocumentPart>
      <SignedIn />
    </DocumentPage>
  );
}

/** Who is signed in, how, and signing out. */
function SignedIn() {
  const i18n = useI18n();
  const { t } = i18n;
  const { session } = useApp();
  const info = useSessionInfo();
  const [problem, setProblem] = useState<ProblemView | null>(null);
  if (info === null) return null;
  const method = methodLabel(info.session.method, i18n);
  return (
    <DocumentPart id="account-heading" title={t("settings.account.title")}>
      <dl className="facts">
        <div>
          <dt>{t("settings.account.name")}</dt>
          <dd>{info.user.name ?? "—"}</dd>
        </div>
        <div>
          <dt>{t("settings.account.email")}</dt>
          <dd>{info.user.email ?? info.user.id}</dd>
        </div>
        {info.session.authenticatedAt ? (
          <div>
            <dt>{t("settings.account.signedIn")}</dt>
            <dd>
              {i18n.dateTime(info.session.authenticatedAt)}
              {method ? ` · ${method}` : ""}
            </dd>
          </div>
        ) : null}
      </dl>
      <div className="buttons">
        <Button
          icon="signOut"
          onPress={() =>
            void session.signOut().catch((error: unknown) => {
              setProblem(describeProblem(error, i18n));
            })
          }
        >
          {t("shell.signOut")}
        </Button>
      </div>
      {problem ? <ProblemNotice problem={problem} /> : null}
    </DocumentPart>
  );
}
