// The Forms section's own message catalogs, translated for tests the way the admin's runtime translates them: the
// admin's language first, English for a missing text, plurals through Intl.PluralRules and numbers in the language.
import { formsMessages, type FormsTranslate } from "../src/pages/forms/messages.js";

type Catalog = Readonly<Record<string, string | Readonly<Record<string, string>>>>;

export function formsText(language: string): FormsTranslate {
  const catalog = (formsMessages as unknown as Readonly<Record<string, Catalog>>)[language] ?? (formsMessages.en as unknown as Catalog);
  const english = formsMessages.en as unknown as Catalog;
  const rules = new Intl.PluralRules(language);
  const englishRules = new Intl.PluralRules("en");
  const numbers = new Intl.NumberFormat(language);
  const translate = (key: string, params?: Readonly<Record<string, string | number>>): string => {
    const own = catalog[key];
    const message = own ?? english[key] ?? key;
    const count = typeof params?.["count"] === "number" ? params["count"] : Number(params?.["count"] ?? 0);
    const text = typeof message === "string" ? message : (message[(own !== undefined ? rules : englishRules).select(count)] ?? message["other"] ?? "");
    if (params === undefined) return text;
    return text.replace(/\{(\w+)\}/g, (whole, name: string) => {
      const value = params[name];
      if (value === undefined) return whole;
      return typeof value === "number" ? numbers.format(value) : value;
    });
  };
  return translate as FormsTranslate;
}
