// Every story, rendered as Storybook renders it (the preview's decorators: the fake host, the language, the theme) in
// both languages, with axe on the result once what it reads from the fake host has rendered. Rendered colour contrast
// isn't checked here (happy-dom computes no colours): test/tokens.test.ts checks the token pairs, and e2e-admin.sh runs
// axe in Chromium on every page in both themes. The page-level rules (landmarks, a main heading) are left to the pages:
// a story is a fragment.
// The stories are shared between the stories*.test.tsx files, which run beside each other: all in one they took most of
// the package's test time.
import { composeStories, composeStory, setProjectAnnotations } from "@storybook/react-vite";
import { act, cleanup, render, waitFor } from "@testing-library/react";
import axe from "axe-core";
import { afterEach, describe, expect, it } from "vitest";
import * as preview from "../.storybook/preview.js";

const project = setProjectAnnotations([preview]);

type StoryModule = Parameters<typeof composeStories>[0];
type ComposedStory = ReturnType<typeof composeStory>;
const loaders = import.meta.glob<StoryModule>("../src/**/*.stories.tsx");
// Each of these files takes the story files whose place in the sorted list, counted round, is its own.
const SHARDS = 8;

afterEach(() => {
  cleanup();
  delete document.documentElement.dataset["theme"];
});

async function violations(): Promise<string[]> {
  const results = await axe.run(document.body, {
    iframes: false,
    rules: { "color-contrast": { enabled: false }, region: { enabled: false }, "page-has-heading-one": { enabled: false }, "landmark-one-main": { enabled: false } },
    resultTypes: ["violations"],
  });
  return results.violations.map((v) => `${v.id} (${v.impact ?? "?"}): ${v.help} — ${v.nodes.map((n) => n.target.join(" ")).join(", ")}`);
}

export async function testStories(shard: number): Promise<void> {
  const files = Object.keys(loaders).sort();
  const modules = await Promise.all(files.filter((_, n) => n % SHARDS === shard - 1).map(async (file) => [file, await loaders[file]!()] as const));

  if (shard === 1) {
    it("finds the stories, and a test file for every share of them", () => {
      expect(files.length).toBeGreaterThanOrEqual(15);
      expect(Object.keys(import.meta.glob("./stories*.test.tsx"))).toHaveLength(SHARDS);
      expect(project).toBeDefined();
    });
  }

  for (const [file, module] of modules) {
    const name = file.replace(/^\.\.\/src\//, "");
    describe(name, () => {
      for (const language of ["en", "nb"] as const) {
        const stories = composeStories(module, { initialGlobals: { locale: language, theme: language === "nb" ? "dark" : "light" } });
        for (const [story, Story] of Object.entries(stories) as [string, ComposedStory][]) {
          it(`${story} (${language})`, async () => {
            let container: HTMLElement | undefined;
            await act(async () => {
              container = render(<Story />).container;
              await new Promise((resolve) => setTimeout(resolve, 0));
            });
            expect(document.documentElement.lang).toBe(language);
            expect(document.documentElement.dataset["theme"]).toBe(language === "nb" ? "dark" : "light");
            // A page-level story renders once the model and its lists are read (a dialog's into a portal); then its later
            // reads settle.
            await waitFor(() => expect(container?.innerHTML !== "" || document.querySelector('[role="dialog"], [role="alertdialog"]') !== null).toBe(true));
            await act(() => new Promise((resolve) => setTimeout(resolve, 60)));
            expect(await violations()).toEqual([]);
            // Only to stop a hang: axe over a large page takes several seconds on a busy machine.
          }, 60_000);
        }
      }
    });
  }
}
