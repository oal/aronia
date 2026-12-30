// An entry's end times (docs/spec/03-content-model.md#publish-until) as the entry reads name them: when the whole entry comes off
// the site, and when the language read does if that is sooner. Holds no rule: the times are the core's.

/** What `sys` and the summaries of `entries.find` say of them, for the language they were read in. */
export interface EndTimed {
  publishUntilEntry?: string | null;
  publishUntilLocale?: string | null;
}

export interface EndTime {
  /** Null: the whole entry's. */
  locale: string | null;
  at: string;
}

/** The end times that count, the soonest first: a language's own that is no sooner than the entry's says nothing. */
export function endTimes(entry: EndTimed | null | undefined, locale: string | null | undefined): EndTime[] {
  const whole = entry?.publishUntilEntry ?? null;
  const own = locale ? (entry?.publishUntilLocale ?? null) : null;
  return [
    ...(own !== null && (whole === null || Date.parse(own) < Date.parse(whole)) ? [{ locale: locale!, at: own }] : []),
    ...(whole !== null ? [{ locale: null, at: whole }] : []),
  ];
}
