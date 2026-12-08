// A static site over the Aronia content layer loader (test/loader.test.ts builds it against a fake Query API).
import { defineConfig } from "astro/config";

export default defineConfig({ output: "static", logLevel: "error" });
