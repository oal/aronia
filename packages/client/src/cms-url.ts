import { isDevelopment } from "./env.js";

/** What a front end says when it isn't told where its CMS is. */
export const ARONIA_URL_MISSING = "ARONIA_URL isn't set: give the front end its CMS's address, such as ARONIA_URL=https://cms.example.com. Only a development server has a default.";

/**
 * The CMS's address: `ARONIA_URL`. A development server has a default, `development`, and so has
 * a test under Vitest (which sets `VITEST`; `NODE_ENV=test` alone may be a deployed server's). Anywhere else it throws
 * when the variable is missing, so a deployed front end that wasn't told where its CMS is doesn't start, rather than
 * asking whatever listens on this machine.
 */
export function aroniaUrl(development = "http://localhost:5180"): string {
  const env = (globalThis as { process?: { env: Record<string, string | undefined> } }).process?.env ?? {};
  return cmsUrlOf(env, isDevelopment(), development);
}

/** `aroniaUrl` over given environment variables. Where nothing says which kind of server it is, it isn't taken for a development one. */
export function cmsUrlOf(env: Record<string, string | undefined>, isDevelopment: boolean, development: string): string {
  if (env["ARONIA_URL"]) return env["ARONIA_URL"];
  if (isDevelopment || env["VITEST"]) return development;
  throw new Error(ARONIA_URL_MISSING);
}
