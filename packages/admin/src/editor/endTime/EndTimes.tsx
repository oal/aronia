// When the open entry is taken off the site, as its details say it, with the ways to change that, and the note over the bar when it
// couldn't be (docs/spec/13-admin.md#publishing). `onEnd` opens the dialog; without it the person may not change it.
import { Icon } from "../../components/icons.js";
import { Button } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { failedTakedown } from "../../model/endTime.js";
import { endTimes, type EndTime } from "../../model/publishUntil.js";
import type { Sys } from "../session.js";
import type { LocaleStatus } from "../locales.js";
import { EndReason } from "./EndRefusal.js";
import type { EndAsk } from "./EndTimeDialog.js";

/** Every end time that counts, for each language as it was read, the soonest first. */
export function allEndTimes(sys: Sys, locale: string | null, statuses: readonly LocaleStatus[]): EndTime[] {
  const own = endTimes(sys, locale);
  const others = statuses.filter((s) => s.locale !== locale).flatMap((s) => endTimes({ publishUntilEntry: sys.publishUntilEntry ?? null, publishUntilLocale: s.ends ?? null }, s.locale).filter((e) => e.locale !== null));
  return [...own, ...others].sort((a, b) => Date.parse(a.at) - Date.parse(b.at));
}

const changeOf = (kind: "change" | "cancel", end: EndTime): EndAsk => ({ kind, locale: end.locale, at: end.at });

/** `isLive`: it is on the site, or in a changeset that puts it there, so an end time can be set by itself. */
export function EndTimes({ sys, ends, isLive, onEnd }: { sys: Sys; ends: readonly EndTime[]; isLive: boolean; onEnd: ((ask: EndAsk) => void) | null }) {
  const i18n = useI18n();
  const { t } = i18n;
  if (ends.length === 0)
    return !isLive || onEnd === null ? null : (
      <div data-testid="end-times">
        <dt>{t("publishUntil.label")}</dt>
        <dd>
          <p>{t("end.stays")}</p>
          <div className="end-actions">
            <Button size="sm" onPress={() => onEnd({ kind: "set" })} data-testid="end-set">
              {t("end.set")}
            </Button>
          </div>
        </dd>
      </div>
    );
  return (
    <div data-testid="publish-until">
      <dt>{t("publishUntil.label")}</dt>
      <dd>
        {ends.map((end) => {
          const when = i18n.dateTimeLong(end.at);
          const words = end.locale === null ? when : t("publishUntil.locale", { language: i18n.languageName(end.locale), when });
          return (
            <div key={end.locale ?? ""} className="end-time">
              <p>{words}</p>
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
        {sys.publishUntilFailed ? <p className="publish-until-failed">{t("end.failed.short")}</p> : null}
      </dd>
    </div>
  );
}

/** Over the bar: the entry should be off the site by now and isn't, why, and what to do. */
export function EndFailedNote({ sys, title, locale, onEnd }: { sys: Sys; title: string; locale: string | null; onEnd: ((ask: EndAsk) => void) | null }) {
  const i18n = useI18n();
  const { t } = i18n;
  const failed = sys.publishUntilFailed;
  if (!failed) return null;
  const end = endTimes(sys, locale)[0];
  const refused = failedTakedown(failed);
  const words = failed["detail"] ?? failed["title"];
  return (
    <div className="editor-note end-failed" data-testid="end-failed">
      <Icon name="alert" />
      <div className="editor-note-text">
        <p className="editor-note-title">{end ? t("end.failed.at", { title, when: i18n.dateTime(end.at) }) : t("end.failed", { title })}</p>
        {refused !== null ? <EndReason refused={refused} title={title} /> : typeof words === "string" ? <p>{words}</p> : null}
        <p>{t("end.failed.again")}</p>
      </div>
      {end && onEnd !== null ? (
        <div className="end-actions">
          <Button size="sm" onPress={() => onEnd(changeOf("change", end))} data-testid="end-failed-change">
            {t("end.change")}
          </Button>
          <Button size="sm" variant="quiet" onPress={() => onEnd(changeOf("cancel", end))} data-testid="end-failed-cancel">
            {t("end.cancel")}
          </Button>
        </div>
      ) : null}
    </div>
  );
}
