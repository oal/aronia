import { useMutation, useQueryClient } from "@tanstack/react-query";
import { Link, Outlet } from "@tanstack/react-router";
import { useState } from "react";
import { Label, Radio, RadioGroup, Text } from "react-aria-components";
import { describeProblem, type ProblemView } from "../api.js";
import { useAccess, useApp, useSessionInfo, type Access } from "../app.js";
import { Icon, type IconName } from "../components/icons.js";
import { ProblemNotice } from "../components/Problem.js";
import { Button, Notice, PageHeader } from "../components/ui.js";
import { useDocumentTitle, useI18n, type UiLanguage } from "../i18n/i18n.js";
import { pickLanguage } from "../i18n/language.js";
import type { PlainKey } from "../i18n/types.js";
import { methodLabel } from "../model/review.js";

const TABS: readonly { to: "/settings" | "/settings/passkeys" | "/settings/connections" | "/settings/sites"; label: PlainKey; icon: IconName; exact: boolean }[] = [
  { to: "/settings", label: "settings.tab.general", icon: "globe", exact: true },
  { to: "/settings/passkeys", label: "settings.tab.passkeys", icon: "key", exact: false },
  { to: "/settings/connections", label: "settings.tab.connections", icon: "link", exact: false },
  { to: "/settings/sites", label: "settings.tab.sites", icon: "site", exact: false },
];

/** Settings: the person's own language, passkeys and connections, and the sites as configured, each its own page under one heading. */
export function SettingsLayout() {
  const { t } = useI18n();
  return (
    <div className="settings">
      <PageHeader title={t("nav.settings")} lede={t("settings.lede")} />
      <nav className="tabs" aria-label={t("settings.sections")}>
        {TABS.map((tab) => (
          <Link key={tab.to} to={tab.to} className="tab" activeOptions={{ exact: tab.exact }} activeProps={{ "aria-current": "page" }}>
            <Icon name={tab.icon} />
            {t(tab.label)}
          </Link>
        ))}
      </nav>
      <div className="settings-page">
        <Outlet />
      </div>
    </div>
  );
}

/** Each language's own name, so a person finds theirs whatever language the page is in. */
const AUTONYMS: { readonly [L in UiLanguage]: string } = { en: "English", nb: "Norsk bokmål" };

const BROWSER = "browser";

/** General settings: the language (saved on the person's user, switching the page at once) and who is signed in. */
export function GeneralSettings() {
  const i18n = useI18n();
  const { t } = i18n;
  const { api, config, browserLanguages } = useApp();
  const client = useQueryClient();
  const access = useAccess();
  useDocumentTitle(t("settings.tab.general"));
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
    <>
      <section className="card settings-section" aria-labelledby="language-heading">
        <h2 id="language-heading" className="section-title">
          {t("settings.language.title")}
        </h2>
        <p className="section-text">{t("settings.language.text")}</p>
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
      </section>
      <SignedIn />
    </>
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
    <section className="card settings-section" aria-labelledby="account-heading">
      <h2 id="account-heading" className="section-title">
        {t("settings.account.title")}
      </h2>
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
    </section>
  );
}
