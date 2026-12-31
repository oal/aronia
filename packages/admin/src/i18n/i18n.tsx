// The admin's own text (docs/spec/13-admin.md#the-admins-own-text): `t(key, params)` from the typed catalog, plurals
// through Intl.PluralRules, and dates, times, relative times, numbers and lists through Intl, all in the UI language.
import { createContext, Fragment, useContext, useEffect, useMemo, type ReactNode } from "react";
import { I18nProvider as AriaI18nProvider } from "react-aria-components";
import { da } from "./da.js";
import { de } from "./de.js";
import { en } from "./en.js";
import { fr } from "./fr.js";
import { nb } from "./nb.js";
import { sv } from "./sv.js";
import type { Catalog, Message, MessageKey, ParamsOf, Placeholders, Plural } from "./types.js";

/** The catalogs this bundle ships, by language (the host's `UiLanguages` lists the same ones). */
export const catalogs = { en, nb, da, sv, de, fr } as const satisfies { readonly [language: string]: Catalog };

export type UiLanguage = keyof typeof catalogs;

export const BUNDLED_LANGUAGES = Object.keys(catalogs) as UiLanguage[];

export function isUiLanguage(value: unknown): value is UiLanguage {
  return typeof value === "string" && Object.hasOwn(catalogs, value);
}

/** The locale React Aria's own strings and formatting use for a UI language. */
const ARIA_LOCALES: { readonly [L in UiLanguage]: string } = { en: "en-US", nb: "nb-NO", da: "da-DK", sv: "sv-SE", de: "de-DE", fr: "fr-FR" };

/** A message's values in rich text: any React node in place of each placeholder. */
export type RichParams<K extends MessageKey> = { readonly [P in Placeholders<K>]: ReactNode };

export interface I18n {
  lang: UiLanguage;
  t<K extends MessageKey>(key: K, ...params: ParamsOf<K>): string;
  /** The message with React nodes (a link, a code span) in place of its placeholders. */
  rich<K extends MessageKey>(key: K, params: RichParams<K>): ReactNode;
  /** A date and time, medium length ("5 Dec 2026, 14:30"), or "—" for none. */
  dateTime(value: string | Date | null | undefined): string;
  /** A date and time with the weekday ("Tuesday 8 December 2026 at 09:00"). */
  dateTimeLong(value: string | Date | null | undefined): string;
  /** How long ago or until ("3 minutes ago", "in 2 days"). */
  relative(value: string | Date, now?: number): string;
  /**
   * A day alone, in UTC as counts are kept: short in tables and on charts ("9 Dec"), long in a sentence ("9 December"),
   * with its year when that isn't this one.
   */
  day(value: string | Date, style?: "short" | "long"): string;
  number(value: number): string;
  /** A fraction as whole percent ("12%"). */
  percent(fraction: number): string;
  /** A list joined the language's way ("a, b and c"). */
  list(items: readonly string[]): string;
  /** The same with React nodes (links) as its items. */
  richList(items: readonly ReactNode[]): ReactNode;
  /** A list of alternatives joined the language's way ("a, b or c"). */
  listOr(items: readonly string[]): string;
  /** A content locale's language by name in the UI language ("Norwegian Bokmål" for `nb`), else the code. */
  /** A language's name in the UI language: capitalized to stand alone, or as written inside a sentence (`inSentence`). */
  languageName(code: string, inSentence?: boolean): string;
}

function toDate(value: string | Date): Date | null {
  const date = value instanceof Date ? value : new Date(value);
  return Number.isNaN(date.getTime()) ? null : date;
}

const RELATIVE_STEPS: readonly [Intl.RelativeTimeFormatUnit, number][] = [
  ["second", 60],
  ["minute", 60],
  ["hour", 24],
  ["day", 7],
  ["week", 4.35],
  ["month", 12],
  ["year", Number.POSITIVE_INFINITY],
];

function dayFormats(lang: UiLanguage, month: "short" | "long") {
  const format = { day: "numeric", month, timeZone: "UTC" } as const;
  return { thisYear: new Intl.DateTimeFormat(lang, format), withYear: new Intl.DateTimeFormat(lang, { ...format, year: "numeric" }) };
}

/** Picks a plural form the language's rules name, else `other`. */
function pluralForm(message: Plural, rules: Intl.PluralRules, count: number): string {
  const category = rules.select(count);
  return message[category] ?? message.other;
}

function interpolate(text: string, values: { readonly [name: string]: string | number } | undefined, number: (n: number) => string): string {
  if (values === undefined) return text;
  return text.replace(/\{(\w+)\}/g, (whole, name: string) => {
    const value = values[name];
    if (value === undefined) return whole;
    return typeof value === "number" ? number(value) : value;
  });
}

const cache = new Map<UiLanguage, I18n>();

export function createI18n(lang: UiLanguage): I18n {
  const known = cache.get(lang);
  if (known) return known;
  const catalog: Catalog = catalogs[lang];
  const rules = new Intl.PluralRules(lang);
  const numbers = new Intl.NumberFormat(lang);
  const medium = new Intl.DateTimeFormat(lang, { dateStyle: "medium", timeStyle: "short" });
  const long = new Intl.DateTimeFormat(lang, { dateStyle: "full", timeStyle: "short" });
  const days = { short: dayFormats(lang, "short"), long: dayFormats(lang, "long") };
  const percents = new Intl.NumberFormat(lang, { style: "percent", maximumFractionDigits: 0 });
  const relative = new Intl.RelativeTimeFormat(lang, { numeric: "auto", style: "long" });
  const lists = new Intl.ListFormat(lang, { style: "long", type: "conjunction" });
  const alternatives = new Intl.ListFormat(lang, { style: "long", type: "disjunction" });
  const languages = new Intl.DisplayNames(lang, { type: "language" });
  const number = (n: number) => numbers.format(n);

  const text = (key: MessageKey, values: { readonly [name: string]: string | number } | undefined): string => {
    const message: Message = catalog[key];
    if (typeof message === "string") return interpolate(message, values, number);
    const count = typeof values?.["count"] === "number" ? values["count"] : 0;
    return interpolate(pluralForm(message, rules, count), values, number);
  };

  const i18n: I18n = {
    lang,
    t: (key, ...params) => text(key, params[0]),
    rich: (key, params) => {
      const counts = Object.fromEntries(Object.entries(params).filter((e): e is [string, number] => typeof e[1] === "number"));
      const template = text(key, counts);
      const parts = template.split(/\{(\w+)\}/g);
      const values = params as { readonly [name: string]: ReactNode };
      return parts.map((part, i) => (i % 2 === 0 ? part : <Fragment key={i}>{values[part] ?? `{${part}}`}</Fragment>));
    },
    dateTime: (value) => {
      const date = value ? toDate(value) : null;
      return date ? medium.format(date) : "—";
    },
    dateTimeLong: (value) => {
      const date = value ? toDate(value) : null;
      return date ? long.format(date) : "—";
    },
    relative: (value, now = Date.now()) => {
      const date = toDate(value);
      if (date === null) return String(value);
      let amount = (date.getTime() - now) / 1000;
      for (const [unit, size] of RELATIVE_STEPS) {
        if (Math.abs(amount) < size) return relative.format(Math.round(amount), unit);
        amount /= size;
      }
      return relative.format(Math.round(amount), "year");
    },
    day: (value, style = "short") => {
      const date = toDate(value);
      if (date === null) return String(value);
      return (date.getUTCFullYear() === new Date().getUTCFullYear() ? days[style].thisYear : days[style].withYear).format(date);
    },
    number,
    percent: (fraction) => percents.format(fraction),
    list: (items) => lists.format(items),
    richList: (items) =>
      lists.formatToParts(items.map((_, i) => String(i))).map((part, i) => <Fragment key={i}>{part.type === "element" ? items[Number(part.value)] : part.value}</Fragment>),
    listOr: (items) => alternatives.format(items),
    languageName: (code, inSentence = false) => {
      try {
        const name = languages.of(code);
        if (!name || name === code) return code;
        return inSentence ? name : name.charAt(0).toLocaleUpperCase(lang) + name.slice(1);
      } catch {
        return code;
      }
    },
  };
  cache.set(lang, i18n);
  return i18n;
}

const I18nContext = createContext<I18n>(createI18n("en"));

/** The UI language for everything below, with `<html lang>` set to it and React Aria's own strings in it too. */
export function I18nProvider({ lang, children }: { lang: UiLanguage; children: ReactNode }) {
  const value = useMemo(() => createI18n(lang), [lang]);
  useEffect(() => {
    document.documentElement.lang = lang;
  }, [lang]);
  return (
    <I18nContext.Provider value={value}>
      <AriaI18nProvider locale={ARIA_LOCALES[lang]}>{children}</AriaI18nProvider>
    </I18nContext.Provider>
  );
}

export function useI18n(): I18n {
  return useContext(I18nContext);
}

/** Sets the document's title to the page's ("Changesets · Aronia"). */
export function useDocumentTitle(title: string | null | undefined) {
  const { t } = useI18n();
  useEffect(() => {
    const product = t("app.name");
    document.title = title ? `${title} · ${product}` : product;
  }, [title, t]);
}
