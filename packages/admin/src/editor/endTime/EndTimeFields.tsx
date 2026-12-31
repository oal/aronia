// When an entry is taken off the site, as it is chosen beside Publish (docs/spec/13-admin.md#publishing): off until it is ticked, then a
// date, a time and their time zone, and which languages where the entry has several. All of them is the whole entry. The core judges
// the time; what is said here is only that it names none, or that it has passed.
import { useCallback, useState, type ReactNode } from "react";
import { CheckboxField, Notice } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import type { PlainKey } from "../../i18n/types.js";
import { ScheduleFields, useScheduleTime, type ScheduleTime } from "../../pages/changeset/ScheduleFields.js";

/** What a person may end: the languages the entry has (none where they say nothing), and whether all of it, which later languages are part of. */
export interface EndScope {
  locales: readonly string[];
  whole: boolean;
  /** The language that is open, the one ticked for somebody who may not end all of it. */
  current: string | null;
}

export interface EndValue {
  at: string;
  /** Null: the whole entry. */
  locales: readonly string[] | null;
}

type EndProblem = "pick" | "passed" | "beforeStart" | "noLanguage";

export interface EndTimeChoice {
  on: boolean;
  setOn: (on: boolean) => void;
  when: ScheduleTime;
  ticked: ReadonlySet<string>;
  tick: (locale: string, on: boolean) => void;
  /** What is chosen, null while it is off or names nothing. */
  value: EndValue | null;
  /** Why it can't be used yet; `start`: when the entry goes live, now where that is null. */
  problem: (start: string | null) => EndProblem | null;
  /** Starts over: off, a week from now. */
  start: () => void;
}

const DAYS = 7;

/** `beside`: when it goes live, chosen in the same dialog. `on`: ticked from the start, for a dialog about nothing else. */
export function useEndTime(scope: EndScope | null, beside?: ScheduleTime): EndTimeChoice {
  const when = useScheduleTime(beside);
  const [on, setOn] = useState(false);
  /** Null: as it is offered at first. */
  const [picked, setPicked] = useState<ReadonlySet<string> | null>(null);
  const locales = scope?.locales ?? [];
  const ticked = picked ?? new Set(scope === null || scope.whole ? locales : locales.filter((l) => l === scope.current));
  const all = scope?.whole === true && locales.every((l) => ticked.has(l));
  const chosen = all ? null : locales.filter((l) => ticked.has(l));
  const { start: startTime } = when;
  const start = useCallback(() => {
    setOn(false);
    setPicked(null);
    startTime(null, DAYS);
  }, [startTime]);
  return {
    on,
    setOn,
    when,
    ticked,
    tick: (locale, add) => setPicked(new Set(add ? [...ticked, locale] : [...ticked].filter((l) => l !== locale))),
    value: !on || scope === null || when.iso === null || chosen?.length === 0 ? null : { at: when.iso, locales: chosen },
    problem: (from) => (!on ? null : when.iso === null ? "pick" : when.passed() ? "passed" : from !== null && Date.parse(when.iso) <= Date.parse(from) ? "beforeStart" : chosen?.length === 0 ? "noLanguage" : null),
    start,
  };
}

const PROBLEMS: { readonly [P in Exclude<EndProblem, "pick">]: PlainKey } = { passed: "publish.schedule.passed", beforeStart: "end.beforeStart", noLanguage: "end.noLanguage" };

/** The languages to tick, for an entry that has several. */
export function EndLanguages({ end, scope, isDisabled = false }: { end: EndTimeChoice; scope: EndScope; isDisabled?: boolean }) {
  const { t, languageName } = useI18n();
  if (scope.locales.length < 2) return null;
  return (
    <fieldset className="end-languages" data-testid="end-languages">
      <legend className="field-label">{t("end.languages")}</legend>
      <div>
        {scope.locales.map((locale) => (
          <CheckboxField key={locale} isSelected={end.ticked.has(locale)} onChange={(on) => end.tick(locale, on)} isDisabled={isDisabled}>
            {languageName(locale)}
          </CheckboxField>
        ))}
      </div>
    </fieldset>
  );
}

/** Why the choice can't be used yet, said as it happens. */
export function EndProblemNotice({ end, start = null }: { end: EndTimeChoice; start?: string | null }) {
  const { t } = useI18n();
  const problem = end.problem(start);
  return (
    <div role="status" className="end-problem">
      {problem === null || problem === "pick" ? null : (
        <Notice tone="warning" testId="end-problem">
          <p>{t(PROBLEMS[problem])}</p>
        </Notice>
      )}
    </div>
  );
}

/**
 * The part of the publish dialog that says when it is taken off the site. `beside`: when it goes live, whose time zone counts for both;
 * `title`: which entry it is about, where the dialog is about several.
 */
export function EndTimeFields({
  end,
  scope,
  beside = null,
  title,
  hasOne = false,
  isDisabled = false,
  isSettled = false,
  children,
}: {
  end: EndTimeChoice;
  scope: EndScope;
  beside?: ScheduleTime | null;
  title: string | null;
  /** The entry has an end time already, which this one replaces. */
  hasOne?: boolean;
  isDisabled?: boolean;
  /** It is in a changeset by now: the time can still be another one, but not what it is for. */
  isSettled?: boolean;
  /** What the core refuses it for. */
  children?: ReactNode;
}) {
  const { t } = useI18n();
  return (
    <div className="end-fields" data-testid="end-fields">
      <CheckboxField isSelected={end.on} onChange={end.setOn} isDisabled={isDisabled || isSettled}>
        {title !== null ? t(hasOne ? "end.tick.otherOf" : "end.tick.of", { title }) : t(hasOne ? "end.tick.other" : "end.tick")}
      </CheckboxField>
      {end.on ? (
        <fieldset className="end-when">
          <legend className="visually-hidden">{t("end.when")}</legend>
          <ScheduleFields when={end.when} id="end" hasZone={beside === null} />
          <EndLanguages end={end} scope={scope} isDisabled={isDisabled || isSettled} />
          <p className="muted">{t("end.notDeleted")}</p>
          <EndProblemNotice end={end} start={beside?.iso ?? null} />
        </fieldset>
      ) : null}
      {children}
    </div>
  );
}
