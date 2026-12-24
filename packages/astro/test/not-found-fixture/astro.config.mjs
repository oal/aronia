import node from "@astrojs/node";
import { defineConfig } from "astro/config";

const no500 = process.env["NO_500"] === "1";
export default defineConfig({
  output: "server",
  outDir: process.env["STREAM"] === "1" ? "./dist/stream" : no500 ? "./dist/no500" : "./dist/plain",
  srcDir: no500 ? "./src-no-500" : "./src",
  adapter: node({ mode: "standalone" }),
  i18n: { locales: ["en", "nb"], defaultLocale: "en" },
  logLevel: "error",
});
