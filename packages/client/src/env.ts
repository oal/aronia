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
