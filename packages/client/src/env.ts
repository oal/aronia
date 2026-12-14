// Whether the client runs in a production build. Bundlers (Vite, webpack, esbuild, Rollup's replace) replace the literal
// `process.env.NODE_ENV` in browser and edge bundles, where `process` usually doesn't exist; Node reads it at run time.
// So it is written out literally (not `process.env["NODE_ENV"]`, nor behind `typeof process`, which a bundle without
// `process` would answer first), and where nothing replaced it and there is no `process`, the read throws and is caught.

// Module-scoped, so it neither needs Node's types nor clashes with them.
declare const process: { env: { NODE_ENV?: string } };

/** Whether `process.env.NODE_ENV` is `production`, as a bundler replaced it or Node reads it; false where neither can tell. */
export function isProduction(): boolean {
  try {
    return process.env.NODE_ENV === "production";
  } catch {
    return false;
  }
}

/**
 * Whether the app runs in development (a dev server). Vite's `import.meta.env.DEV` where Vite transformed the module
 * (and a build replaced it); otherwise `process.env.NODE_ENV === "development"`, which Vite's dev server sets when
 * nothing else did. False where neither can tell, so a production server is never taken for a dev one. Under Vitest
 * `import.meta.env.DEV` is true, so it is true there.
 */
export function isDevelopment(): boolean {
  return developmentOf((import.meta as { env?: { DEV?: unknown } }).env, () => process.env.NODE_ENV);
}

/** `isDevelopment` over a given `import.meta.env` and NODE_ENV reader (which may throw where there is no `process`). */
export function developmentOf(env: { DEV?: unknown } | undefined, nodeEnv: () => string | undefined): boolean {
  if (typeof env?.DEV === "boolean") return env.DEV;
  try {
    return nodeEnv() === "development";
  } catch {
    return false;
  }
}
