// Storybook for the admin's components (local, never published): `pnpm --filter @aronia-cms/admin storybook` on :6006, and
// `build-storybook` into storybook-static/ (CI builds it). Stories sit beside their components (`*.stories.tsx`); the
// foundations (tokens, the introduction) are MDX pages under src/docs. test/stories.test.tsx renders every story with
// axe in Vitest.
import type { StorybookConfig } from "@storybook/react-vite";

const config: StorybookConfig = {
  framework: "@storybook/react-vite",
  stories: ["../src/**/*.mdx", "../src/**/*.stories.tsx"],
  addons: ["@storybook/addon-docs", "@storybook/addon-a11y"],
  core: { disableTelemetry: true },
  // The sample site the editor stories preview (public/preview-site), served beside the stories.
  staticDirs: ["./public"],
  // The admin's own Vite config builds the /admin/ bundle; Storybook sets its own output, and serves from its root.
  viteFinal: (vite) => ({ ...vite, base: "./" }),
};

export default config;
