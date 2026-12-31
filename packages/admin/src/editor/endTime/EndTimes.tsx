// When the open entry is taken off the site, as its details say it, with the ways to change that, and the note over the bar when it
// couldn't be (docs/spec/13-admin.md#publishing). `onEnd` opens the dialog; without it the person may not change it.
import { Link } from "@tanstack/react-router";
import { Icon } from "../../components/icons.js";
import { Button } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { allFailed, failedTakedown, type Failed } from "../../model/endTime.js";
import { endTimes, type EndTime } from "../../model/publishUntil.js";
import { changesetTitle } from "../../model/review.js";
import { formatHere } from "../../pages/changeset/zones.js";
import type { Sys } from "../session.js";
import type { LocaleStatus } from "../locales.js";
import type { SentWork } from "../WaitingForApproval.js";
import { EndReason } from "./EndRefusal.js";
import type { EndAsk } from "./EndTimeDialog.js";
import { endsText, endText } from "./words.js";

const others = (sys: Sys, locale: string | null, statuses: readonly LocaleStatus[]) =>
  statuses.filter((s) => s.locale !== locale).map((s) => ({ locale: s.locale, publishUntilEntry: sys.publishUntilEntry ?? null, publishUntilLocale: s.ends ?? null, publishUntilFailed: s.failed ?? null }));

/** Every end time that counts, for each language as it was read, the soonest first. */
export function allEndTimes(sys: Sys, locale: string | null, statuses: readonly LocaleStatus[]): EndTime[] {
  const elsewhere = others(sys, locale, statuses).flatMap((s) => endTimes(s, s.locale).filter((e) => e.locale !== null));
  return [...endTimes(sys, locale), ...elsewhere].sort((a, b) => Date.parse(a.at) - Date.parse(b.at));
}

/** Every end time that has passed without the entry, or a language of it, coming off the site. */
export function allEndFailures(sys: Sys, locale: string | null, statuses: readonly LocaleStatus[]): Failed[] {
  return allFailed([{ locale, publishUntilEntry: sys.publishUntilEntry ?? null, publishUntilLocale: sys.publishUntilLocale ?? null, publishUntilFailed: sys.publishUntilFailed ?? null }, ...others(sys, locale, statuses)]);
}

const changeOf = (kind: "change" | "cancel", end: EndTime): EndAsk => ({ kind, locale: end.locale, at: end.at });

/** `isLive`: it is on the site, or in a changeset that puts it there, so an end time can be set by itself. `sent`: what waits in requests. */
export function EndTimes({ sys, ends, failures, sent, isLive, onEnd }: { sys: Sys; ends: readonly EndTime[]; failures: readonly Failed[]; sent: readonly SentWork[]; isLive: boolean; onEnd: ((ask: EndAsk) => void) | null }) {
  const i18n = useI18n();
  const { t } = i18n;
  const waiting = sent.filter((w) => w.ends.length > 0);
  const canSet = isLive && onEnd !== null;
  if (ends.length === 0 && waiting.length === 0 && !canSet) return null;
  const waits = waiting.map(({ id, state, changeset, layer, ends: asked }) => {
    const set = asked.filter((e) => e.at !== null);
    return (
      <p key={id} data-testid="end-waits" data-state={state}>
        {i18n.rich(`end.waits.${state}`, {
          what: set.length === 0 ? t("end.waits.none") : endsText(set, i18n),
          request: (
            <Link to="/changesets/$id" params={{ id }} search={{}} className="text-link">
              {changesetTitle(changeset ?? layer, i18n)}
            </Link>
          ),
        })}
      </p>
    );
  });
  if (ends.length === 0)
    return (
      <div data-testid="end-times" data-end-time="">
        <dt>{t("publishUntil.label")}</dt>
        <dd>
          {isLive ? <p>{t("end.stays")}</p> : null}
          {waits}
          {canSet ? (
            <div className="end-actions">
              <Button size="sm" onPress={() => onEnd({ kind: "set" })} data-testid="end-set">
                {t("end.set")}
              </Button>
            </div>
          ) : null}
        </dd>
      </div>
    );
  return (
    <div data-testid="publish-until" data-end-time="">
      <dt>{t("publishUntil.label")}</dt>
      <dd>
        {ends.map((end) => {
          const words = endText(end, i18n);
          return (
            <div key={end.locale ?? ""} className="end-time">
              <p>{words}</p>
              {failures.some((f) => f.locale === end.locale) ? <p className="publish-until-failed">{t("end.failed.short")}</p> : null}
              {onEnd === null ? null : (
                <div className="end-actions">
                  <Button size="sm" onPress={() => onEnd(changeOf("change", end))} {...(ends.length > 1 ? { "aria-label": `${t("end.change")} ${words}` } : {})} data-testid="end-change">
                    {t("end.change")}
                  </Button>
                  <Button size="sm" variant="quiet" onPress={() => onEnd(changeOf("cancel", end))} {...(ends.length > 1 ? { "aria-label": `${t("end.cancel")} ${words}` } : {})} data-testid="end-cancel">
                    {t("end.cancel")}
                  </Button>
                </div>
              )}
            </div>
          );
        })}
        {sys.publishUntilChanged ? <p className="muted">{t("publishUntil.inChangeset")}</p> : null}
        {waits}
      </dd>
    </div>
  );
}

/** Over the bar: the entry, or a language of it, should be off the site by now and isn't, why, and what to do. */
export function EndFailedNotes({ failures, title, onEnd }: { failures: readonly Failed[]; title: string; onEnd: ((ask: EndAsk) => void) | null }) {
  const i18n = useI18n();
  const { t } = i18n;
  return failures.map(({ locale, at, problem }) => {
    const named = locale === null ? title : t("sent.titleIn", { title, language: i18n.languageName(locale, true) });
    const refused = failedTakedown(problem);
    const says = at === null ? t("end.failed", { title: named }) : t("end.failed.at", { title: named, when: formatHere(at, i18n.lang) });
    const labelled = (words: string) => (failures.length > 1 ? { "aria-label": `${words} ${named}` } : {});
    return (
      <div key={locale ?? ""} className="editor-note end-failed" data-testid="end-failed">
        <Icon name="alert" />
        <div className="editor-note-text">
          <p className="editor-note-title">{says}</p>
          {refused !== null ? <EndReason refused={refused} title={title} /> : <p>{t("end.failed.unknown")}</p>}
          <p>{t("end.failed.again")}</p>
        </div>
        {at !== null && onEnd !== null ? (
          <div className="end-actions">
            <Button size="sm" onPress={() => onEnd(changeOf("change", { locale, at }))} {...labelled(t("end.change"))} data-testid="end-failed-change">
              {t("end.change")}
            </Button>
            <Button size="sm" variant="quiet" onPress={() => onEnd(changeOf("cancel", { locale, at }))} {...labelled(t("end.cancel"))} data-testid="end-failed-cancel">
              {t("end.cancel")}
            </Button>
          </div>
        ) : null}
      </div>
    );
  });
}
