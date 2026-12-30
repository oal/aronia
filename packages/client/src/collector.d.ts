export interface StatisticsCollector {
    /** Answers `POST /__aronia/collect`, from the site's own pages only; null for any other path. */
    handle(request: Request, context: {
        publicUrl: URL;
        site: () => Promise<string | null>;
        preview: boolean;
    }): Promise<Response | null>;
    /** After a page's response: counts a bot's fetch. Returns at once for anything but a page asked for by something automated. */
    page(request: Request, response: Response, context: {
        publicUrl: URL;
        site: string | null;
        preview: boolean;
    }): void;
    /** Sends what is waiting (tests; a host shutting down). */
    flush(): Promise<void>;
}
/**
 * Whether a user agent says it is something automated: enough to send a fetch to the CMS, which decides which bot it was.
 * The same rule as `KnownBots.LooksAutomated` (`tests/fixtures/statistics/bots.json`).
 */
export declare function looksAutomated(userAgent: string | null): boolean;
/**
 * What an adapter counts with. `url` is the CMS's, `token` a service token with the scope `statistics:collect`: without
 * one nothing is kept or sent, and the browser is answered as if it were.
 */
export declare function createCollector(options: {
    url: () => string;
    token: () => string | undefined;
    fetch?: typeof fetch;
}): StatisticsCollector;
