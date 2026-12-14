# The front end

An Astro site over the Aronia Query API: one catch-all page, preview and revalidation. `aspire run` or `dotnet aronia
dev` in the project folder starts it with the host, on `aronia.json`'s `dev.webPort`.

| Command             | Does                                                       |
| ------------------- | ---------------------------------------------------------- |
| `npm run dev`       | The dev server, reading from the host at `ARONIA_URL` (default: `aronia.json`'s local environment) |
| `npm run build`     | The production build into `dist/`                          |
| `npm start`         | Serves the production build                                |
| `npm run typecheck` | `astro check`                                              |
| `npm run codegen`   | The TypeScript types from the model (`src/aronia.gen.ts`)  |

## Telemetry

Astro collects anonymous usage data unless told not to. `aspire run` and `dotnet aronia dev` start the front end with
`ASTRO_TELEMETRY_DISABLED=1`, so it's off there. For `astro` commands you run yourself, turn it off on this machine
with `npx astro telemetry disable`, or set `ASTRO_TELEMETRY_DISABLED=1` in your shell or CI.
