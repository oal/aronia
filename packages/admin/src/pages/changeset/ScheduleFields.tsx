// When something goes live (docs/spec/13-admin.md#changesets): a date with its weekday, a time and a named time zone, and
// the instant they name in that zone and in the browser's. A changeset's Schedule… and the entry's publish dialog share it.
import { useCallback, useId, useMemo, useRef, useState } from "react";
import type { Lapse } from "../../editor/publish/sharedMove.js";
import { InputError, Notice } from "../../components/ui.js";
import { useUnreadable } from "../../components/unreadable.js";
import { useI18n } from "../../i18n/i18n.js";
import { browserZone, formatInZone, timeZones, wallClockInputs, weekdayOf, zonedInstant, zoneLabel } from "./zones.js";

export interface ScheduleTime {
  /** The browser's time zone. */
  own: string;
  zone: string;
  date: string;
  time: string;
  setZone: (zone: string) => void;
  setDate: (date: string) => void;
  setTime: (time: string) => void;
  /** Starts over: at the time it is scheduled for, else the next whole hour after an hour from now, or `days` later. */
  start: (publishAt?: string | null, days?: number) => void;
  /** The instant they name (null while they name none). */
  instant: Date | null;
  iso: string | null;
  /** Whether it has passed by now. */
  passed: () => boolean;
}

function defaultInstant(now: number): number {
  const hour = 3_600_000;
  return Math.ceil((now + hour) / hour) * hour;
}

/** `beside`: another time in the same dialog, whose time zone this one is in too. */
export function useScheduleTime(beside?: ScheduleTime): ScheduleTime {
  const own = useMemo(() => browserZone(), []);
  const [ownZone, setOwnZone] = useState(own);
  const zone = beside?.zone ?? ownZone;
  const setZone = beside?.setZone ?? setOwnZone;
  const [date, setDate] = useState("");
  const [time, setTime] = useState("");
  // The other time's zone may have been chosen already.
  const zoneNow = useRef(own);
  zoneNow.current = beside === undefined ? own : zone;
  const start = useCallback(
    (publishAt?: string | null, days = 0) => {
      const inputs = wallClockInputs(publishAt ? Date.parse(publishAt) : defaultInstant(Date.now() + days * 86_400_000), zoneNow.current);
      setOwnZone(own);
      setDate(inputs.date);
      setTime(inputs.time);
    },
    [own],
  );
  const instant = zonedInstant(date, time, zone);
  return { own, zone, date, time, setZone, setDate, setTime, start, instant, iso: instant ? instant.toISOString() : null, passed: () => instant !== null && instant.getTime() <= Date.now() };
}

/** `id`: what its parts' test ids begin with. `hasZone`: with the time zone to choose, which one of two times in a dialog has. */
export function ScheduleFields({ when, id = "schedule", hasZone = true }: { when: ScheduleTime; id?: string; hasZone?: boolean }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { own, zone, date, time, instant } = when;
  const zones = useMemo(() => timeZones(own), [own]);
  const ids = { date: useId(), day: useId(), dateError: useId(), time: useId(), timeError: useId(), zone: useId() };
  const dateUnreadable = useUnreadable(date);
  const timeUnreadable = useUnreadable(time);
  // Each zone by its place and its offset on the chosen day (the IANA name stays the value), sorted by place.
  const at = instant ? instant.getTime() : Date.now();
  const day = Math.floor(at / 86_400_000);
  const zoneOptions = useMemo(
    () => zones.map((z) => ({ id: z, label: zoneLabel(z, i18n.lang, day * 86_400_000 + 43_200_000) })).sort((a, b) => a.label.localeCompare(b.label, i18n.lang)),
    [zones, i18n.lang, day],
  );
  const weekday = weekdayOf(date, i18n.lang);
  return (
    <>
      <div className="schedule-fields">
        <div className="field">
          <label className="field-label" htmlFor={ids.date}>
            {t("schedule.date")}
          </label>
          <div className="schedule-date">
            <input
              id={ids.date}
              className="input"
              type="date"
              value={date}
              onChange={(e) => when.setDate(e.target.value)}
              required
              aria-invalid={dateUnreadable.bad || undefined}
              aria-describedby={dateUnreadable.bad ? `${ids.day} ${ids.dateError}` : ids.day}
              data-testid={`${id}-date`}
              {...dateUnreadable.on}
            />
            <span id={ids.day} className="schedule-weekday" data-testid={`${id}-weekday`}>
              {weekday}
            </span>
          </div>
          {dateUnreadable.bad ? (
            <InputError id={ids.dateError} testId={`${id}-date-unreadable`}>
              {t("date.unreadable")}
            </InputError>
          ) : dateUnreadable.held ? (
            <InputError held>{t("date.unreadable")}</InputError>
          ) : null}
        </div>
        <div className="field">
          <label className="field-label" htmlFor={ids.time}>
            {t("schedule.time")}
          </label>
          <input
            id={ids.time}
            className="input"
            type="time"
            value={time}
            onChange={(e) => when.setTime(e.target.value)}
            required
            aria-invalid={timeUnreadable.bad || undefined}
            aria-describedby={timeUnreadable.bad ? ids.timeError : undefined}
            data-testid={`${id}-time`}
            {...timeUnreadable.on}
          />
          {timeUnreadable.bad ? (
            <InputError id={ids.timeError} testId={`${id}-time-unreadable`}>
              {t("time.unreadable")}
            </InputError>
          ) : timeUnreadable.held ? (
            <InputError held>{t("time.unreadable")}</InputError>
          ) : null}
        </div>
        {!hasZone ? null : <div className="field schedule-zone">
          <label className="field-label" htmlFor={ids.zone}>
            {t("schedule.zone")}
          </label>
          <select id={ids.zone} className="input native-select" value={zone} onChange={(e) => when.setZone(e.target.value)} data-testid={`${id}-zone`}>
            {zoneOptions.map((z) => (
              <option key={z.id} value={z.id}>
                {z.id === own ? t("schedule.zoneOwn", { zone: z.label }) : z.label}
              </option>
            ))}
          </select>
        </div>}
      </div>
      {instant ? (
        <dl className="schedule-when" data-testid={`${id}-when`}>
          <dt>{t("schedule.inZone", { zone: zoneLabel(zone, i18n.lang, at) })}</dt>
          <dd>{formatInZone(instant, zone, i18n.lang)}</dd>
          {zone !== own ? (
            <>
              <dt>{t("schedule.inYours", { zone: zoneLabel(own, i18n.lang, at) })}</dt>
              <dd data-testid={`${id}-when-own`}>{formatInZone(instant, own, i18n.lang)}</dd>
            </>
          ) : null}
        </dl>
      ) : (
        <p className="muted">{t("schedule.pick")}</p>
      )}
    </>
  );
}

/** The person's right to publish comes from an identity provider and won't count by then. */
export function LapseNotice({ lapse }: { lapse: Lapse }) {
  const { t } = useI18n();
  return (
    <Notice tone="warning" role="status" testId="schedule-roles-lapse">
      <p>{t(lapse === "removed" ? "schedule.rolesRemoved" : "schedule.rolesLapse")}</p>
    </Notice>
  );
}
