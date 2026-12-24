// Shared by every test file (vite.config.ts's setupFiles). Tests and stories that show the preview pane frame a page;
// happy-dom loads none into a frame and says so on Node's own console (which it was given before Vitest's) each time.
// That is expected here, so it isn't printed; anything else is.
import nodeConsole from "node:console";
import { configure } from "@testing-library/react";
import { afterAll, beforeAll } from "vitest";

// Testing Library waits a second by default, which a busy machine uses up on the first render of a page loaded when opened.
// What a test finds, it finds as soon as before.
configure({ asyncUtilTimeout: 10_000 });

const consoleError = nodeConsole.error;
beforeAll(() => {
  nodeConsole.error = (...args: unknown[]) => {
    if (args.some((a) => String(a instanceof Error ? a.message : a).includes("Iframe page loading is disabled"))) return;
    consoleError.apply(nodeConsole, args);
  };
});
afterAll(() => {
  nodeConsole.error = consoleError;
});
