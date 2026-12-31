import { defineConfig } from "vite";

// Each script is one file under a fixed name (the host serves it with the hash of its content in the URL) and shares
// nothing with the other, so each is a build of its own: `vite build` the preview's, `--mode statistics` the statistics',
// `--mode forms` the forms'.
export default defineConfig(({ mode }) => {
  const name = mode === "statistics" ? "statistics" : mode === "forms" ? "forms" : "overlay";
  return {
    build: {
      lib: { entry: `src/${name}.ts`, formats: ["es"], fileName: () => `${name}.js` },
      target: "es2022",
      minify: true,
      emptyOutDir: name === "overlay",
    },
  };
});
