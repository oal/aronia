// The visitor's messages of a form (docs/spec/14-forms.md#answers): the same texts as Aronia.Forms.FormMessages.
// English and Norwegian are built in; a site adds other languages by passing messages for their locales.

/** The visitor's messages of one form, in their language. */
export interface FormMessages {
  required: string;
  oneValue: string;
  tooManyValues: string;
  tooShort: string;
  tooLong: string;
  email: string;
  phone: string;
  number: string;
  numberRange: string;
  numberMin: string;
  numberMax: string;
  date: string;
  dateRange: string;
  dateMin: string;
  dateMax: string;
  choice: string;
  choices: string;
  tooFewChoices: string;
  tooManyChoices: string;
  checkbox: string;
  sent: string;
  invalidCharacters: string;
  errorSummary: string;
  tryAgain: string;
  preview: string;
  requiredIndicator: string;
  cannotSend: string;
  emailSubject: string;
  emailIntro: string;
  emailSent: string;
  emailLink: string;
  emailCheckboxYes: string;
}

/** The built-in English messages. */
export const ENGLISH_MESSAGES: FormMessages = {
  required: "This field is required.",
  oneValue: "Only one answer is allowed.",
  tooManyValues: "You can send at most {0} values.",
  tooShort: "Use at least {0} characters.",
  tooLong: "Use at most {0} characters.",
  email: "Enter a valid email address.",
  phone: "Enter a valid phone number.",
  number: "Enter a number, such as 3.5.",
  numberRange: "Enter a number from {0} to {1}.",
  numberMin: "Enter a number of at least {0}.",
  numberMax: "Enter a number of at most {0}.",
  date: "Enter a date as YYYY-MM-DD.",
  dateRange: "Enter a date from {0} to {1}.",
  dateMin: "Enter a date on or after {0}.",
  dateMax: "Enter a date on or before {0}.",
  choice: "Choose one of the options.",
  choices: "Choose only from the options.",
  tooFewChoices: "Choose at least {0}.",
  tooManyChoices: "Choose at most {0}.",
  checkbox: "You must tick this box.",
  sent: "Thank you. Your answers have been sent.",
  invalidCharacters: "This text has characters that can't be used.",
  errorSummary: "There are problems with your answers.",
  tryAgain: "Something went wrong. Your answers are still here. Please try again.",
  preview: "Preview: nothing is sent or stored.",
  requiredIndicator: "Required",
  cannotSend: "The form could not be sent. Please check the page and try again.",
  emailSubject: "New submission: {0}",
  emailIntro: 'Someone has sent the form "{0}".',
  emailSent: "Sent: {0}",
  emailLink: "Open it in the admin: {0}",
  emailCheckboxYes: "Yes",
};

/** The built-in Norwegian Bokmal messages. */
export const NORWEGIAN_MESSAGES: FormMessages = {
  required: "Dette feltet er obligatorisk.",
  oneValue: "Bare ett svar er tillatt.",
  tooManyValues: "Du kan sende høyst {0} verdier.",
  tooShort: "Bruk minst {0} tegn.",
  tooLong: "Bruk høyst {0} tegn.",
  email: "Skriv inn en gyldig e-postadresse.",
  phone: "Skriv inn et gyldig telefonnummer.",
  number: "Skriv inn et tall, for eksempel 3.5.",
  numberRange: "Skriv inn et tall fra {0} til {1}.",
  numberMin: "Skriv inn et tall som er minst {0}.",
  numberMax: "Skriv inn et tall som er høyst {0}.",
  date: "Skriv inn en dato som ÅÅÅÅ-MM-DD.",
  dateRange: "Skriv inn en dato fra {0} til {1}.",
  dateMin: "Skriv inn en dato fra og med {0}.",
  dateMax: "Skriv inn en dato til og med {0}.",
  choice: "Velg ett av alternativene.",
  choices: "Velg bare blant alternativene.",
  tooFewChoices: "Velg minst {0}.",
  tooManyChoices: "Velg høyst {0}.",
  checkbox: "Du må krysse av dette feltet.",
  sent: "Takk. Svarene dine er sendt.",
  invalidCharacters: "Denne teksten har tegn som ikke kan brukes.",
  errorSummary: "Det er feil i svarene dine.",
  tryAgain: "Noe gikk galt. Svarene dine er fortsatt her. Prøv igjen.",
  preview: "Forhåndsvisning: ingenting sendes eller lagres.",
  requiredIndicator: "Må fylles ut",
  cannotSend: "Skjemaet kunne ikke sendes. Sjekk siden og prøv igjen.",
  emailSubject: "Ny innsending: {0}",
  emailIntro: "Noen har sendt inn skjemaet «{0}».",
  emailSent: "Sendt: {0}",
  emailLink: "Åpne den i administrasjonen: {0}",
  emailCheckboxYes: "Ja",
};

/** Extra messages by locale, each replacing only the keys it gives. */
export type FormMessagesInput = Readonly<Record<string, Partial<FormMessages>>>;

/**
 * Replaces only the literal `{0}` and `{1}` placeholders, leaving other braces and extra placeholders alone,
 * as `FormMessages.Format` does.
 */
export function formatMessage(template: string, ...args: (string | number)[]): string {
  if (args.length === 0 || template.length === 0) return template;
  return template.replace(/\{([0-9])\}/g, (whole, index: string) => {
    const i = Number(index);
    return i < args.length ? String(args[i]) : whole;
  });
}

/** Finds the messages for a locale: the tag itself, then each shorter tag, then Norwegian for `no` and `nn`. */
function findMessages(locale: string | null | undefined, messages: Map<string, FormMessages>): FormMessages | null {
  if (locale === null || locale === undefined || locale.trim().length === 0) return null;
  const tag = locale.trim();
  let candidate = tag;
  for (;;) {
    const found = messages.get(candidate.toLowerCase());
    if (found !== undefined) return found;
    const cut = Math.max(candidate.lastIndexOf("-"), candidate.lastIndexOf("_"));
    if (cut <= 0) break;
    candidate = candidate.slice(0, cut);
  }
  if (tag.toLowerCase().split(/[-_]/)[0] === "no" || tag.toLowerCase().split(/[-_]/)[0] === "nn") return messages.get("nb") ?? null;
  return ENGLISH_MESSAGES;
}

/**
 * The messages for a locale, in English when the locale has none. `extra` adds languages or changes texts per locale,
 * each merged over the English messages (so a partial language is accepted, an unaccepted one is a type error).
 */
export function messagesFor(locale: string | null | undefined, extra?: FormMessagesInput): FormMessages {
  const all = new Map<string, FormMessages>([
    ["en", ENGLISH_MESSAGES],
    ["nb", NORWEGIAN_MESSAGES],
  ]);
  if (extra) {
    for (const [key, value] of Object.entries(extra)) {
      const base = all.get(key.toLowerCase()) ?? ENGLISH_MESSAGES;
      all.set(key.toLowerCase(), { ...base, ...value });
    }
  }
  return findMessages(locale, all) ?? ENGLISH_MESSAGES;
}
