import type { SearchSnippet } from "./types.js";
/**
 * A snippet as runs of text, each marked when it is a match: render them as text (`<mark>` the matches), never as
 * HTML, since the text is the content as written.
 */
export declare function snippetParts(snippet: SearchSnippet): {
    text: string;
    match: boolean;
}[];
