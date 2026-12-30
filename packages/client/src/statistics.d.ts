/** Counts a view of an entry. Waits until the page is visible and no longer prerendering. */
export declare function countView(page: {
    entry: string;
    locale: string;
}): void;
/** Counts the address the browser shows as missing. */
export declare function countMissing(): void;
/** Counts one search box's searches. */
export interface SearchCounter {
    /** Each time results are shown. `settled` for a search that was submitted (a page of results), rather than typed. */
    results(search: {
        term: string;
        locale: string;
        results: number;
        settled?: boolean;
    }): void;
    /** When a result is opened. */
    clicked(entry: string): void;
}
/**
 * One per search box. A search counts when it settles: after `settleMs` (2 000) without another term, when it was
 * submitted, when a result is opened or when the page is left; so what somebody types on the way to a term never does.
 * It counts once until the term changes, with at most one click. A page of results (`settled`) that is reloaded or gone
 * back to was counted when it was navigated to, and isn't again.
 */
export declare function countSearches(options?: {
    settleMs?: number;
}): SearchCounter;
