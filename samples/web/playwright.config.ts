import { defineConfig } from "@playwright/test";

/**
 * The sample site's browser tests on @aronia-cms/testing (scripts/e2e-testing.sh runs them against a running host and
 * front end): E2E_WEB is the front end, ARONIA_URL the host, ARONIA_TOKEN an Authoring API token. Two workers, each with
 * its own changeset, run the tests in parallel.
 */
export default defineConfig({
  testDir: "e2e",
  globalSetup: "./e2e/global-setup.ts",
  fullyParallel: true,
  workers: 2,
  retries: 0,
  reporter: [["list"]],
  use: { baseURL: process.env["E2E_WEB"] ?? "http://127.0.0.1:3000", browserName: "chromium", headless: true },
});
