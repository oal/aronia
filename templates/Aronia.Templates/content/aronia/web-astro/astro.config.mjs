import node from "@astrojs/node";
import { defineConfig } from "astro/config";

// Astro's anonymous telemetry is off for every astro command here (README.md, "Telemetry"); set the variable yourself to decide.
process.env["ASTRO_TELEMETRY_DISABLED"] ??= "1";

// Every page renders on demand (the catch-all resolves the path through the Query API), on Node in production
// (`npm run build && npm start`). PORT comes from Aspire or aronia dev.
export default defineConfig({
  output: "server",
  adapter: node({ mode: "standalone" }),
  server: { port: Number(process.env["PORT"] ?? 4321) },
});
