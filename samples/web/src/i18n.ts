import { schema, type Schema } from "./aronia.gen";

/** The site's locales, from the generated schema (en, the default, and nb). */
export type Locale = Schema["sites"]["main"]["locales"];

const site = schema.sites.main;

/** Whether a string is one of the site's locales. */
export function isLocale(value: string | null | undefined): value is Locale {
  return value !== null && value !== undefined && (site.locales as readonly string[]).includes(value);
}

/**
 * The locale a path is in: the site puts every locale but the default under its own prefix (`/nb/journalen`), so the
 * first segment says it. The page's own locale (`page.entry.locale`) is the better answer once the page is loaded; this
 * is for what renders around it, the 404 page included.
 */
export function localeOfPath(path: string): Locale {
  const first = path.split("/")[1] ?? "";
  return isLocale(first) ? first : site.defaultLocale;
}

/** The front page's path in a locale. */
export function homeOf(locale: Locale): string {
  return locale === site.defaultLocale ? "/" : `/${locale}`;
}

/**
 * The words the front end itself writes (the content's words come from the CMS). Each locale has every key: a missing
 * one is a type error.
 */
const en = {
  languageName: "English",
  skipToContent: "Skip to content",
  mainMenu: "Main menu",
  language: "Language",
  breadcrumbs: "Breadcrumbs",
  by: "by",
  fromTheJournal: "From the journal",
  allArticles: "All articles",
  readArticle: "Read the article",
  noArticles: "Nothing has been published here yet.",
  aboutAuthor: "About",
  tags: "Tags",
  source: "Source",
  kinds: { story: "Story", guide: "Guide", opinion: "Opinion" },
  footerAbout: "Clothing and equipment for hiking, trail running and camping, designed by the fjord.",
  helpName: "Help",
  helpAbout: "Guides to washing, mending and using Halvard gear, from the people who make it.",
  footerDemo: "Halvard Outdoor is a made-up company. This site shows what Aronia, an open-source CMS, can do.",
  footerNav: "Footer",
  notFoundTitle: "Page not found",
  notFoundText: "Nothing is published at this address. The trail may have moved.",
  goHome: "The front page",
  usefulLinks: "Try one of these instead",
  inThisSection: "In this section",
  writeToUs: "Write to us",
  openingHours: "Opening hours",
  closed: "Closed",
  until: "to",
  errorTitle: "Something went wrong",
  errorText: "The page couldn't be loaded. Please try again in a moment.",
};

export type Words = typeof en;

const nb: Words = {
  languageName: "Norsk",
  skipToContent: "Gå til innholdet",
  mainMenu: "Hovedmeny",
  language: "Språk",
  breadcrumbs: "Brødsmuler",
  by: "av",
  fromTheJournal: "Fra journalen",
  allArticles: "Alle artikler",
  readArticle: "Les artikkelen",
  noArticles: "Ingenting er publisert her ennå.",
  aboutAuthor: "Om",
  tags: "Emneord",
  source: "Kilde",
  kinds: { story: "Fortelling", guide: "Veiledning", opinion: "Mening" },
  footerAbout: "Klær og utstyr for fotturer, terrengløp og telting, tegnet ved fjorden.",
  helpName: "Hjelp",
  helpAbout: "Veiledninger til vask, reparasjon og bruk av utstyret fra Halvard, fra dem som lager det.",
  footerDemo: "Halvard Outdoor er et oppdiktet firma. Nettstedet viser hva Aronia, et CMS med åpen kildekode, kan gjøre.",
  footerNav: "Bunntekst",
  notFoundTitle: "Fant ikke siden",
  notFoundText: "Ingenting er publisert på denne adressen. Kanskje stien er flyttet.",
  goHome: "Forsiden",
  usefulLinks: "Prøv en av disse i stedet",
  inThisSection: "I denne delen",
  writeToUs: "Skriv til oss",
  openingHours: "Åpningstider",
  closed: "Stengt",
  until: "til",
  errorTitle: "Noe gikk galt",
  errorText: "Siden kunne ikke lastes. Prøv igjen om litt.",
};

const words: Record<Locale, Words> = { en, nb };

/** The front end's words in a locale (the default locale's for one the site doesn't have). */
export function wordsOf(locale: string): Words {
  return isLocale(locale) ? words[locale] : words.en;
}

const dateFormats = new Map<string, Intl.DateTimeFormat>();

/** Formats a `YYYY-MM-DD` date for display in a locale ("14 October 2026", "14. oktober 2026"). */
export function formatDate(date: string, locale: string = site.defaultLocale): string {
  const tag = locale === "nb" ? "nb-NO" : "en-GB";
  let format = dateFormats.get(tag);
  if (format === undefined) {
    format = new Intl.DateTimeFormat(tag, { dateStyle: "long", timeZone: "UTC" });
    dateFormats.set(tag, format);
  }
  return format.format(new Date(`${date}T00:00:00Z`));
}

/** A weekday's name as a label ("Monday", "Mandag"), counted from Monday (0). */
export function weekday(day: number, locale: string): string {
  // 1 January 2024 was a Monday.
  const name = new Intl.DateTimeFormat(locale === "nb" ? "nb-NO" : "en-GB", { weekday: "long", timeZone: "UTC" }).format(Date.UTC(2024, 0, 1 + day));
  return name.charAt(0).toUpperCase() + name.slice(1);
}
