import { Button, CheckboxField, FieldProblems, TimeField, useAdminLanguage, useMessages, type EditorProps } from "@aronia-cms/admin-extensions";
import { useEffect, useId, useMemo, useRef, useState } from "react";
import { messages } from "./messages";
import { CLOSED, DAYS, hoursOf, isOpen, suggestedHours, usualTargets, usualWeek, withHours, type DayKey, type Hours, type Week } from "./week";
import styles from "./WeekEditor.module.css";

/** Days and times as the admin's language writes them. */
function useWords() {
  const language = useAdminLanguage();
  return useMemo(() => {
    const day = new Intl.DateTimeFormat(language, { weekday: "long", timeZone: "UTC" });
    const time = new Intl.DateTimeFormat(language, { hour: language === "en" ? "numeric" : "2-digit", minute: "2-digit", timeZone: "UTC" });
    const list = new Intl.ListFormat(language);
    // 1 January 2024 was a Monday.
    const names = DAYS.map((_, i) => day.format(Date.UTC(2024, 0, 1 + i)));
    return {
      /** As written in a sentence ("mandag"). */
      day: (key: DayKey) => names[DAYS.indexOf(key)]!,
      /** As written alone ("Mandag"). */
      Day: (key: DayKey) => names[DAYS.indexOf(key)]!.replace(/^./u, (first) => first.toLocaleUpperCase(language)),
      time: (value: string) => time.format(new Date(`2024-01-01T${value}Z`)),
      list: (items: readonly string[]) => list.format(items),
    };
  }, [language]);
}

/** A week's opening hours: a row per day, checked when it is open, with a day's hours copied to others in two presses. */
export function WeekEditor({ value, onChange, readOnly, problems }: EditorProps<Week | null>) {
  const t = useMessages(messages);
  const words = useWords();
  const ids = useId();
  const root = useRef<HTMLDivElement>(null);
  // What a closed day or removed hours had, for when the person changes their mind.
  const earlier = useRef<{ week?: Week; days: { [day in DayKey]?: Hours } }>({ days: {} });
  // A day whose times were both just cleared: closed in the value, but its row stays open while the person is in it.
  const [held, setHeld] = useState<DayKey | null>(null);
  const [copying, setCopying] = useState<{ from: DayKey; to: readonly DayKey[] } | null>(null);
  const [said, setSaid] = useState("");
  // Where focus goes after a press that took its button away.
  const focusNext = useRef<string | null>(null);
  useEffect(() => {
    if (focusNext.current === null) return;
    root.current?.querySelector<HTMLElement>(focusNext.current)?.focus();
    focusNext.current = null;
  });
  const copyId = (day: DayKey) => `${ids}-copy-${day}`;
  const closeCopy = (from: DayKey) => {
    focusNext.current = `[id="${copyId(from)}"]`;
    setCopying(null);
  };

  if (value === null || value === undefined) {
    return (
      <div className={styles.empty} ref={root}>
        <span className={styles.quiet}>{t("empty")}</span>
        {readOnly ? null : (
          <Button
            onPress={() => {
              focusNext.current = "input";
              onChange(earlier.current.week ?? usualWeek());
            }}
          >
            {t("add")}
          </Button>
        )}
      </div>
    );
  }

  const row = (day: DayKey) => {
    const hours = hoursOf(value, day);
    const open = isOpen(hours) || held === day;
    const here = problems.filter((p) => p.path.split(".")[0] === day);
    const wrong = (key: keyof Hours) => here.some((p) => p.path === day || p.path === `${day}.${key}`);
    const problemsId = `${ids}-problems-${day}`;
    const panelId = `${ids}-panel-${day}`;
    const panel = copying?.from === day ? copying : null;
    const set = (next: Hours) => {
      setHeld(isOpen(next) ? null : day);
      onChange(withHours(value, [day], next));
    };
    const time = (key: keyof Hours) => (
      <TimeField
        label={t(key, { day: words.Day(day) })}
        hideLabel
        value={hours[key]}
        isInvalid={wrong(key)}
        {...(here.length > 0 ? { describedBy: problemsId } : {})}
        onChange={(next) => set({ ...hours, [key]: next })}
      />
    );
    return (
      <li
        key={day}
        className={styles.day}
        data-day={day}
        onBlur={(event) => {
          if (held === day && !event.currentTarget.contains(event.relatedTarget)) setHeld(null);
        }}
        onKeyDown={(event) => {
          if (event.key !== "Escape" || panel === null) return;
          event.stopPropagation();
          closeCopy(day);
        }}
      >
        <div className={styles.row}>
          <div className={styles.name}>
            {readOnly ? (
              words.Day(day)
            ) : (
              <CheckboxField
                isSelected={open}
                onChange={(next) => {
                  setHeld(null);
                  if (panel !== null) setCopying(null);
                  if (!next && isOpen(hours)) earlier.current.days[day] = hours;
                  onChange(withHours(value, [day], next ? (earlier.current.days[day] ?? suggestedHours(value, day)) : CLOSED));
                }}
              >
                {words.Day(day)}
                <span className={styles.hidden}>, {t("open")}</span>
              </CheckboxField>
            )}
          </div>
          {!open ? (
            <span className={`${styles.times} ${styles.quiet}`}>{t("closed")}</span>
          ) : readOnly ? (
            <span className={styles.times}>
              {hours.opens === null ? "?" : words.time(hours.opens)} {t("to")} {hours.closes === null ? "?" : words.time(hours.closes)}
            </span>
          ) : (
            <div className={styles.times}>
              {time("opens")}
              <span className={styles.quiet} aria-hidden="true">
                {t("to")}
              </span>
              {time("closes")}
            </div>
          )}
          {open && !readOnly ? (
            <div className={styles.copy}>
              <Button
                id={copyId(day)}
                variant="quiet"
                size="sm"
                aria-label={t("copyFrom", { day: words.day(day) })}
                aria-expanded={panel !== null}
                {...(panel !== null ? { "aria-controls": panelId } : {})}
                isDisabled={hours.opens === null || hours.closes === null}
                onPress={() => setCopying(panel !== null ? null : { from: day, to: usualTargets(day) })}
              >
                {t("copy")}
              </Button>
            </div>
          ) : null}
        </div>
        <div className={styles.problems}>
          <FieldProblems id={problemsId} problems={here} />
        </div>
        {panel !== null ? (
          <div className={styles.panel} id={panelId} role="group" aria-labelledby={`${panelId}-label`}>
            <span id={`${panelId}-label`}>{t("copyTo", { day: words.day(day) })}</span>
            <div className={styles.targets}>
              {DAYS.filter((other) => other !== day).map((other) => (
                <CheckboxField
                  key={other}
                  isSelected={panel.to.includes(other)}
                  onChange={(next) => setCopying({ from: day, to: DAYS.filter((d) => (d === other ? next : panel.to.includes(d))) })}
                >
                  {words.Day(other)}
                </CheckboxField>
              ))}
            </div>
            <div className={styles.actions}>
              <Button
                size="sm"
                isDisabled={panel.to.length === 0}
                onPress={() => {
                  onChange(withHours(value, panel.to, hours));
                  const text = t("copied", { day: words.day(day), days: words.list(panel.to.map(words.day)) });
                  setSaid(text.replace(/^./u, (first) => first.toLocaleUpperCase()));
                  closeCopy(day);
                }}
              >
                {t("copyNow")}
              </Button>
              <Button size="sm" variant="quiet" onPress={() => closeCopy(day)}>
                {t("cancel")}
              </Button>
            </div>
          </div>
        ) : null}
      </li>
    );
  };

  return (
    <div className={styles.week} ref={root}>
      <ul className={styles.days}>{DAYS.map(row)}</ul>
      {readOnly ? null : (
        <div className={styles.remove}>
          <Button
            variant="quiet"
            size="sm"
            onPress={() => {
              earlier.current.week = value;
              setCopying(null);
              focusNext.current = "button";
              onChange(null);
            }}
          >
            {t("remove")}
          </Button>
        </div>
      )}
      <span role="status" className={styles.hidden}>
        {said}
      </span>
    </div>
  );
}
