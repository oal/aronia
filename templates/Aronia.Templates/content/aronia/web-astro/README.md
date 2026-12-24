# The front end

An Astro site over the Aronia Query API: one catch-all page, preview and revalidation. `aspire run` or `dotnet aronia
dev` in the project folder starts it with the host, on `aronia.json`'s `dev.webPort`.

| Command             | Does                                                       |
| ------------------- | ---------------------------------------------------------- |
| `npm run dev`       | The dev server, reading from the host at `ARONIA_URL` (default: `aronia.json`'s local environment) |
| `npm run build`     | The production build into `dist/`; it doesn't need the CMS  |
| `npm start`         | Serves the production build; needs `ARONIA_URL`, the CMS's address |
| `npm run typecheck` | `astro check`                                              |
| `npm run codegen`   | The TypeScript types from the model (`src/aronia.gen.ts`)  |

## Scripts from elsewhere

The built site sends a `Content-Security-Policy`: the browser blocks what `contentSecurity` in `astro.config.mjs` doesn't allow. Add
a script's address there.

## Telemetry

Astro collects anonymous usage data unless told not to. `astro.config.mjs` sets `ASTRO_TELEMETRY_DISABLED`, so it's off
for every `astro` command in this folder; remove that line to leave it on. Astro may still print its notice about
telemetry once on a new machine, since it does so before it reads the configuration.
