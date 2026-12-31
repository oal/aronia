// The locale switcher and Add locale (docs/spec/13-admin.md#locales-and-translation-mode): the site's locales with the
// status of each variant the entry has in the form's layer; a missing one offers Add locale (entries.addLocale, empty
// or copied from another locale's values), after which the form opens in it. Which locales a site has, and whether a
// variant may be added, are the host's answers; this only shows them.
import { useQueries } from "@tanstack/react-query";
import { useNavigate } from "@tanstack/react-router";
import { useMemo, useState } from "react";
import { Button as AriaButton, Dialog, Heading, Label, Menu, MenuItem, MenuSection, MenuTrigger, Modal, ModalOverlay, Popover, Radio, RadioGroup, Separator, Text, Header } from "react-aria-components";
import { useApp, useSite } from "../app.js";
import { useLayerFor } from "../components/WorkingIn.js";
import { Icon } from "../components/icons.js";
import { ProblemNotice } from "../components/Problem.js";
import { Badge, Button, EntryStatusBadge } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import { isObject, type JsonObject } from "../model/diff.js";
import { EMPTY_OTHER_VALUES } from "../model/matched.js";
import type { EditorSession, EditorTarget, Sys } from "./session.js";

export interface LocaleStatus {
  locale: string;
  /** The variant's status in the form's layer; null when the entry has no variant there, `unknown` when it can't be read. */
  status: string | null;
  /** When it alone is taken off the site, where that is known. */
  ends?: string | null;
  /** Why it is still on the site after its end time, where that is known. */
  failed?: Sys["publishUntilFailed"];
}

/** The languages the entry has besides the one open, what they hold, and each locale's status for the switcher. */
export interface LocaleState {
  statuses: LocaleStatus[];
  values: ReadonlyMap<string, JsonObject>;
  /** The existing languages other than the open one, in the site's order. */
  others: readonly string[];
}

/** The locales the entry's site has (the entry's own first when it has no site), in the site's order. */
export function useSiteLocales(sys: Sys): { locales: string[]; defaultLocale: string | null } {
  const { sites } = useSite();
  const site = sites.find((s) => s.id === sys.site);
  const own = sys.locales ?? [];
  if (site) return { locales: [...site.locales, ...own.filter((l) => !site.locales.includes(l))], defaultLocale: site.defaultLocale };
  const all = [...own];
  for (const s of sites) for (const l of s.locales) if (!all.includes(l)) all.push(l);
  return { locales: all, defaultLocale: sites[0]?.defaultLocale ?? null };
}

/**
 * Each variant's status in the form's layer, and the full entries of the other languages in the site's order: one
 * read per other language, shared by the statuses, the matched-list hints and the question before a removal. The
 * session's write tells the page to read them again once, after it has the new revision.
 */
export function useLocaleStatuses(target: EditorTarget, sys: Sys, locales: readonly string[]): LocaleState {
  const { api } = useApp();
  const existing = sys.locales ?? [];
  const localesKey = locales.join(",");
  const existingKey = existing.join(",");
  const others = useMemo(
    () => locales.filter((locale) => locale !== target.locale && existing.includes(locale)),
    [localesKey, existingKey, target.locale],
  );
  const reads = useQueries({
    queries:
      existing.length > 1
        ? others.map((locale) => ({
            queryKey: ["editor-locale", target.entry, locale, target.changeset],
            queryFn: () => api.call("entries.get", { entry: target.entry, locale, changeset: target.changeset }),
          }))
        : [],
  });
  const updated = reads.map((read) => read.dataUpdatedAt).join(",");
  const values = useMemo((): ReadonlyMap<string, JsonObject> => {
    if (others.length === 0) return EMPTY_OTHER_VALUES;
    const out = new Map<string, JsonObject>();
    others.forEach((locale, i) => {
      const fields = reads[i]?.data?.fields;
      if (isObject(fields)) out.set(locale, fields);
    });
    return out;
    // The reads' values change with these languages and their update times.
  }, [others.join(","), updated]); // eslint-disable-line react-hooks/exhaustive-deps
  const statuses = locales.map((locale): LocaleStatus => {
    if (!existing.includes(locale)) return { locale, status: null };
    if (locale === target.locale) return { locale, status: sys.status };
    const at = others.indexOf(locale);
    const read = at < 0 ? undefined : reads[at]?.data;
    return {
      locale,
      status: read?.sys.status ?? "unknown",
      ends: read?.sys.publishUntilLocale ?? null,
      failed: read?.sys.publishUntilFailed ?? null,
    };
  });
  return { statuses, values, others };
}

export interface LocaleSwitcherProps {
  target: EditorTarget;
  statuses: readonly LocaleStatus[];
  /** Languages whose texts the core's validation says are missing, and how many in each. */
  missing?: ReadonlyMap<string, number>;
  canAdd: boolean;
  onAdd: (locale: string) => void;
}

/** The switcher's items, also in a phone's "…" menu: go to another variant, or add a missing one. */
export function LocaleItems({ target, statuses, missing: missingTexts, canAdd, onAdd }: LocaleSwitcherProps) {
  const i18n = useI18n();
  const { t } = i18n;
  const navigate = useNavigate();
  const current = target.locale ?? "";
  const present = statuses.filter((s) => s.status !== null);
  const missing = statuses.filter((s) => s.status === null);
  const go = (locale: string) => {
    if (locale !== current) void navigate({ to: "/entries/$id", params: { id: target.entry }, search: { locale, ...(target.changeset ? { changeset: target.changeset } : {}) } });
  };
  return (
    <>
      <MenuSection className="menu-section">
        <Header className="menu-header">
          <span className="menu-header-name">{t("locales.languages")}</span>
        </Header>
        {present.map((s) => {
          const lacks = missingTexts?.get(s.locale) ?? 0;
          return (
            <MenuItem key={s.locale} id={`go:${s.locale}`} onAction={() => go(s.locale)} className="menu-item" textValue={i18n.languageName(s.locale)}>
              <Icon name={s.locale === current ? "check" : "globe"} />
              <span className="menu-item-text">{i18n.languageName(s.locale)}</span>
              <span className="locale-marks">
                {s.status && s.status !== "unknown" ? <EntryStatusBadge status={s.status} /> : null}
                {lacks > 0 ? (
                  <Badge tone="warning" className="locale-missing" testId={`locale-missing-${s.locale}`}>
                    {t("locales.missingTexts", { count: lacks })}
                  </Badge>
                ) : null}
              </span>
            </MenuItem>
          );
        })}
      </MenuSection>
      {missing.length > 0 ? (
        <>
          <Separator className="menu-separator" />
          <MenuSection className="menu-section">
            <Header className="menu-header">
              <span className="menu-header-name">{t("locales.missing")}</span>
            </Header>
            {missing.map((s) => (
              <MenuItem
                key={s.locale}
                id={`add:${s.locale}`}
                onAction={() => onAdd(s.locale)}
                className="menu-item"
                textValue={t("locales.add", { language: i18n.languageName(s.locale) })}
                isDisabled={!canAdd}
              >
                <Icon name="plus" />
                <span className="menu-item-text">{t("locales.add", { language: i18n.languageName(s.locale) })}</span>
              </MenuItem>
            ))}
          </MenuSection>
        </>
      ) : null}
    </>
  );
}

/** The bar's locale switcher. */
export function LocaleSwitcher(props: LocaleSwitcherProps) {
  const i18n = useI18n();
  const { t } = i18n;
  const current = props.target.locale ?? "";
  const lacks = props.missing?.get(current) ?? 0;
  return (
    <MenuTrigger>
      <AriaButton className="locale-button" data-testid="locale-switcher" aria-label={lacks > 0 ? t("locales.switcherMissing", { language: i18n.languageName(current), count: lacks }) : t("locales.switcher", { language: i18n.languageName(current) })}>
        <Icon name="globe" />
        <span>{i18n.languageName(current)}</span>
        {lacks > 0 ? (
          <span className="locale-missing-mark" data-testid="locale-switcher-missing" aria-hidden="true">
            <Icon name="alert" />
          </span>
        ) : null}
        <Icon name="chevronDown" className="locale-chevron" />
      </AriaButton>
      <Popover className="popover menu-popover" placement="bottom start" offset={6}>
        <Menu className="menu locale-menu" aria-label={t("locales.menu")}>
          <LocaleItems {...props} />
        </Menu>
      </Popover>
    </MenuTrigger>
  );
}

const EMPTY = "-";

/** Adds a variant (entries.addLocale), empty or copied from another locale, in the form's layer; then opens it. */
export function AddLocaleDialog({
  locale,
  onClose,
  target,
  session,
  existing,
}: {
  locale: string | null;
  onClose: () => void;
  target: EditorTarget;
  session: EditorSession;
  existing: readonly string[];
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const layerFor = useLayerFor();
  const navigate = useNavigate();
  const [from, setFrom] = useState<string>(target.locale ?? EMPTY);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const language = locale ? i18n.languageName(locale) : "";
  return (
    <ModalOverlay className="modal-overlay" isOpen={locale !== null} onOpenChange={(open) => (open ? undefined : onClose())} isDismissable>
      <Modal className="modal">
        <Dialog className="dialog" data-testid="add-locale">
          {({ close }) => (
            <form
              onSubmit={(e) => {
                e.preventDefault();
                if (!locale) return;
                setBusy(true);
                setError(null);
                void session
                  .flush()
                  .then(async () => {
                    const changeset = await layerFor(target.changeset, target.entry);
                    await api.call("entries.addLocale", { entry: target.entry, locale, ...(from !== EMPTY ? { from } : {}), ...(changeset ? { changeset } : { target: "shared" }) });
                    close();
                    void navigate({ to: "/entries/$id", params: { id: target.entry }, search: { locale, ...(changeset ? { changeset } : {}) } });
                  })
                  .catch((err: unknown) => setError(err))
                  .finally(() => setBusy(false));
              }}
            >
              <Heading slot="title" className="dialog-title">
                {t("locales.addTitle", { language })}
              </Heading>
              <div className="dialog-body">
                <p>{target.changeset ? t("locales.addTextChangeset") : t("locales.addText")}</p>
                <RadioGroup className="radio-group" value={from} onChange={setFrom}>
                  <Label className="field-label">{t("locales.startWith")}</Label>
                  {existing.map((l) => (
                    <Radio key={l} value={l} className="radio-card">
                      <span className="radio-dot" aria-hidden="true" />
                      <span className="radio-text">
                        <span className="radio-label">{t("locales.copyFrom", { language: i18n.languageName(l) })}</span>
                        <Text slot="description" className="radio-description">
                          {t("locales.copyFromText")}
                        </Text>
                      </span>
                    </Radio>
                  ))}
                  <Radio value={EMPTY} className="radio-card">
                    <span className="radio-dot" aria-hidden="true" />
                    <span className="radio-text">
                      <span className="radio-label">{t("locales.empty")}</span>
                      <Text slot="description" className="radio-description">
                        {t("locales.emptyText")}
                      </Text>
                    </span>
                  </Radio>
                </RadioGroup>
                {error ? <ProblemNotice error={error} /> : null}
              </div>
              <div className="dialog-actions">
                <Button onPress={close}>{t("common.cancel")}</Button>
                <Button variant="primary" type="submit" isDisabled={busy}>
                  {t("locales.addConfirm", { language })}
                </Button>
              </div>
            </form>
          )}
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}
