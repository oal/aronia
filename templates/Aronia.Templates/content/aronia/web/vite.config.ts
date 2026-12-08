import { tanstackStart } from "@tanstack/react-start/plugin/vite";
import viteReact from "@vitejs/plugin-react";
import { defineConfig } from "vite";

export default defineConfig({
  server: { port: Number(process.env["PORT"] ?? 3000) },
  // The React plugin must come after the Start plugin.
  plugins: [tanstackStart(), viteReact()],
});
