// A slug from a title, as the form suggests it while typing (docs/spec/13-admin.md#the-entry-editor). The rule is the
// core's (`Routing.Slugify`, which also makes path segments from text): this is a copy so the slug can follow the title
// on every keystroke without a round trip, and tests/fixtures/slugs/cases.json, which both test suites run, keeps the
// two the same. A change to one is a change to both and to the fixtures.

const COMBINING = /\p{Mn}/u;

/** The letters NFKD leaves whole, written out as letters a slug holds. */
const WRITTEN_OUT: { readonly [letter: string]: string } = {
  "æ": "ae",
  "ø": "o",
  "ß": "ss",
  "đ": "d",
  "ł": "l",
  "œ": "oe",
  "þ": "th",
  "ð": "d",
};

/**
 * Text as a slug: decomposed (NFKD), lowercased, æ as ae, ø as o, ß as ss, đ as d, ł as l, œ as oe, þ as th and ð as d,
 * letters a–z and digits kept, combining marks dropped, every other run of characters a single hyphen, no hyphen at
 * either end; empty for text that has none of those. Characters are taken one UTF-16 unit at a time, as .NET's are.
 */
export function slugify(text: string): string {
  let out = "";
  for (const unit of text.normalize("NFKD").split("")) {
    const lower = unit.toLowerCase();
    const c = lower.length === 1 ? lower : unit;
    const written = WRITTEN_OUT[c];
    if (written !== undefined) out += written;
    else if ((c >= "a" && c <= "z") || (c >= "0" && c <= "9")) out += c;
    else if (!COMBINING.test(c) && out.length > 0 && !out.endsWith("-")) out += "-";
  }
  return out.replace(/^-+|-+$/g, "");
}

/**
 * Whether a text is a valid slug: lowercase letters and digits, with hyphens and underscores inside, starting and ending
 * with a lowercase letter or digit. The core's rule, shared through tests/fixtures/slugs/valid.json.
 */
export function isValidSlug(value: string): boolean {
  if (value.length === 0) return false;
  for (let i = 0; i < value.length; i++) {
    const code = value.charCodeAt(i);
    const alphanumeric = (code >= 97 && code <= 122) || (code >= 48 && code <= 57);
    if (!alphanumeric && (i === 0 || i === value.length - 1 || (code !== 45 && code !== 95))) return false;
  }
  return true;
}
