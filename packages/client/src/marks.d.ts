/**
 * A string without stega marks: each U+2064 with the run of mark characters (U+200B–U+200D, U+2060) after it and a
 * closing U+2064, as `stegaClean` removes them (junk and cut-short marks too).
 */
export declare function withoutMarks(value: string): string;
