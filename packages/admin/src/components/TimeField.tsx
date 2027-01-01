// A time of day in the admin's language: "9:00 AM" in English, "09:00" in Norwegian, whatever the browser's own language is
// (a native time input follows the browser). React Aria's TimeField: each part takes digits and the arrow keys.
import { parseTime, type Time } from "@internationalized/date";
import { useContext, useEffect, useId, useMemo, useRef, useState, type RefObject } from "react";
import { DateInput, DateSegment, Label, TimeField as AriaTimeField, TimeFieldStateContext } from "react-aria-components";
import { useUnfinished } from "../editor/unfinished.js";
import { useI18n } from "../i18n/i18n.js";
import { InputError } from "./ui.js";

export interface TimeFieldProps {
  label: string;
  /** The time as the core stores it (`09:00:00`), or null for none. */
  value: string | null;
  onChange: (value: string | null) => void;
  /** The id of the group, for a row's label to point at. */
  id?: string | undefined;
  /** Keeps the label for screen readers only. */
  hideLabel?: boolean | undefined;
  isDisabled?: boolean | undefined;
  isReadOnly?: boolean | undefined;
  isInvalid?: boolean | undefined;
  /** The ids of what describes it, such as its problems. */
  describedBy?: string | undefined;
}

function timeOf(value: string | null): Time | null {
  if (value === null) return null;
  try {
    return parseTime(value);
  } catch {
    return null;
  }
}

/** Keeps `half` in step with the field: some of the time is there and some is missing, so nothing of it is in the value. */
function HalfTyped({ half }: { half: RefObject<boolean> }) {
  const state = useContext(TimeFieldStateContext);
  const parts = state?.segments.filter((s) => s.isEditable) ?? [];
  const now = parts.some((s) => s.isPlaceholder) && parts.some((s) => !s.isPlaceholder);
  useUnfinished(now);
  useEffect(() => {
    half.current = now;
  }, [half, now]);
  return null;
}

/** A time of day. Left half filled in, it goes back to the time it had, or says what is missing where it had none. */
export function TimeField({ label, value, onChange, id, hideLabel = false, isDisabled = false, isReadOnly = false, isInvalid = false, describedBy }: TimeFieldProps) {
  const { t, lang } = useI18n();
  const time = useMemo(() => timeOf(value), [value]);
  const half = useRef(false);
  const [starts, setStarts] = useState(0);
  const [missing, setMissing] = useState(false);
  const errorId = useId();
  useEffect(() => setMissing(false), [value]);
  const description = [describedBy, missing ? errorId : null].filter(Boolean).join(" ");
  return (
    <div className="field">
      <AriaTimeField
        key={starts}
        className="field"
        {...(id !== undefined ? { id } : {})}
        value={time}
        onChange={(next) => onChange(next === null ? null : next.toString())}
        validationBehavior="aria"
        isDisabled={isDisabled}
        isReadOnly={isReadOnly}
        isInvalid={isInvalid || missing}
        {...(description ? { "aria-describedby": description } : {})}
        // "9:00 AM" in English, "09:00" in the languages that count to 24.
        shouldForceLeadingZeros={lang !== "en"}
        onFocus={() => setMissing(false)}
        onBlur={() => {
          if (!half.current) return;
          if (value === null) setMissing(true);
          else setStarts((n) => n + 1);
        }}
      >
        <HalfTyped half={half} />
        <Label className={hideLabel ? "visually-hidden" : "field-label"}>{label}</Label>
        <DateInput className="input time-input">{(segment) => <DateSegment segment={segment} className="time-segment" />}</DateInput>
      </AriaTimeField>
      {missing ? <InputError id={errorId}>{t("time.unreadable")}</InputError> : null}
    </div>
  );
}
