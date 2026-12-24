import node from "@astrojs/node";
import { defineConfig } from "astro/config";

export default defineConfig({
  output: "server",
  outDir: process.env["STREAM"] === "1" ? "./dist/stream" : "./dist/plain",
  adapter: node({ mode: "standalone" }),
  logLevel: "error",
});
