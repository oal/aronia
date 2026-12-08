// A slug from a title, as the form suggests it while typing (docs/spec/13-admin.md#the-entry-editor). The rule is the
// core's (`Routing.Slugify`, which also makes path segments from text): this is a copy so the slug can follow the title
// on every keystroke without a round trip, and tests/fixtures/slugs/cases.json, which both test suites run, keeps the
// two the same. A change to one is a change to both and to the fixtures.

const COMBINING = /\p{Mn}/u;

/**
 * Text as a slug: decomposed (NFKD), lowercased, letters a–z and digits kept, combining marks dropped, every other run
 * of characters a single hyphen, no hyphen at either end; empty for text that has none of those. Characters are taken
 * one UTF-16 unit at a time, as .NET's are.
 */
export function slugify(text: string): string {
  let out = "";
  for (const unit of text.normalize("NFKD").split("")) {
    const lower = unit.toLowerCase();
    const c = lower.length === 1 ? lower : unit;
    if ((c >= "a" && c <= "z") || (c >= "0" && c <= "9")) out += c;
    else if (!COMBINING.test(c) && out.length > 0 && !out.endsWith("-")) out += "-";
  }
  return out.replace(/^-+|-+$/g, "");
}
