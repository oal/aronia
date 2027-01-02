// Storybook for the admin's components (local, never published): `pnpm --filter @aronia-cms/admin storybook` on :6006, and
// `build-storybook` into storybook-static/ (CI builds it). Stories sit beside their components (`*.stories.tsx`); the
// foundations (tokens, the introduction) are MDX pages under src/docs. test/stories*.test.tsx render every story with
// axe in Vitest.
import { fileURLToPath } from "node:url";
import type { StorybookConfig } from "@storybook/react-vite";

const config: StorybookConfig = {
  framework: "@storybook/react-vite",
  stories: ["../src/**/*.mdx", "../src/**/*.stories.tsx"],
  addons: ["@storybook/addon-docs", "@storybook/addon-a11y"],
  core: { disableTelemetry: true },
  // The sample site the editor stories preview (public/preview-site), served beside the stories.
  staticDirs: ["./public"],
  // The admin's own Vite config builds the /admin/ bundle; Storybook sets its own output, and serves from its root.
  // Forms imports the public API by name, which Storybook resolves to the runtime in src/extensions/runtime.tsx.
  viteFinal: (vite) => {
    const alias = vite.resolve?.alias ?? {};
    const entries = Array.isArray(alias)
      ? alias
      : Object.entries(alias).map(([find, replacement]) => ({ find, replacement }));
    return {
      ...vite,
      base: "./",
      resolve: {
        ...vite.resolve,
        alias: [...entries, { find: "@aronia-cms/admin-extensions", replacement: fileURLToPath(new URL("../src/extensions/runtime.tsx", import.meta.url)) }],
      },
    };
  },
};

export default config;
