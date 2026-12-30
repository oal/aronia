/** Whether `process.env.NODE_ENV` is `production`, as a bundler replaced it or Node reads it; false where neither can tell. */
export declare function isProduction(): boolean;
/**
 * Whether the app runs in development (a dev server). Vite's `import.meta.env.DEV` where Vite transformed the module
 * (and a build replaced it); otherwise `process.env.NODE_ENV === "development"`, which Vite's dev server sets when
 * nothing else did. False where neither can tell, so a production server is never taken for a dev one. Under Vitest
 * `import.meta.env.DEV` is true, so it is true there.
 */
export declare function isDevelopment(): boolean;
/** `isDevelopment` over a given `import.meta.env` and NODE_ENV reader (which may throw where there is no `process`). */
export declare function developmentOf(env: {
    DEV?: unknown;
} | undefined, nodeEnv: () => string | undefined): boolean;
