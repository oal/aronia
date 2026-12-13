import { defineConfig } from "vite";

export default defineConfig({
  build: {
    // One file under a fixed name: the host serves it with the hash of its content in the URL.
    lib: { entry: "src/overlay.ts", formats: ["es"], fileName: () => "overlay.js" },
    target: "es2022",
    minify: true,
  },
});
