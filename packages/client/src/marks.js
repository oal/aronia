// Stega marks (docs/spec/07-frontend.md#stega), as far as the client needs them: removing them from a path or URL it
// resolves. The codec itself is `@aronia-cms/preview`'s `stega.ts` (which depends on this package, so this one can't
// import it); this is the third copy of its clean rule, and runs the same fixtures (tests/fixtures/stega/cases.json,
// `marks.test.ts`). Linear: a character class and an optional delimiter, nothing that backtracks.
/**
 * A string without stega marks: each U+2064 with the run of mark characters (U+200B–U+200D, U+2060) after it and a
 * closing U+2064, as `stegaClean` removes them (junk and cut-short marks too).
 */
export function withoutMarks(value) {
    return value.includes("⁤") ? value.replace(/⁤[​‌‍⁠]*⁤?/g, "") : value;
}
//# sourceMappingURL=marks.js.map