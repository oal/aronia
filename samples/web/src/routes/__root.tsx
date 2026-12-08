import { createRootRoute, HeadContent, Scripts } from "@tanstack/react-router";
import type { ReactNode } from "react";

const styles = `
  :root { color-scheme: light dark; --fg: #1d1d1f; --muted: #5f6368; --bg: #fdfdfc; --accent: #1f5fbf; }
  @media (prefers-color-scheme: dark) { :root { --fg: #e8e8e6; --muted: #a0a4a8; --bg: #161617; --accent: #8ab4f8; } }
  body { margin: 0; background: var(--bg); color: var(--fg); font: 18px/1.6 system-ui, sans-serif; }
  main { max-width: 42rem; margin: 0 auto; padding: 2rem 1rem 4rem; }
  a { color: var(--accent); }
  nav.breadcrumbs ol { display: flex; gap: .5rem; list-style: none; padding: 0; margin: 0 0 1.5rem; font-size: .9rem; }
  nav.breadcrumbs li + li::before { content: "/"; margin-right: .5rem; color: var(--muted); }
  .summary { font-size: 1.15rem; color: var(--muted); }
  .byline, time { color: var(--muted); font-size: .95rem; }
  .hero { padding: 1.5rem; margin: 2rem 0; border-radius: .5rem; background: color-mix(in srgb, var(--accent) 10%, transparent); }
  .hero h2 { margin-top: 0; }
  .quote { margin: 2rem 0; padding-left: 1rem; border-left: 3px solid var(--accent); font-style: italic; }
  .quote footer { font-style: normal; color: var(--muted); }
  .tags { display: flex; gap: .5rem; list-style: none; padding: 0; font-size: .9rem; }
  .tags li { padding: .1rem .6rem; border-radius: 1rem; background: color-mix(in srgb, var(--fg) 8%, transparent); }
  pre { overflow-x: auto; padding: 1rem; background: color-mix(in srgb, var(--fg) 6%, transparent); }
`;

export const Route = createRootRoute({
  head: () => ({
    meta: [{ charSet: "utf-8" }, { name: "viewport", content: "width=device-width, initial-scale=1" }],
    styles: [{ children: styles }],
  }),
  // The shell wraps every page, the not-found and error pages included; the matched route renders inside it.
  shellComponent: RootDocument,
});

function RootDocument({ children }: Readonly<{ children: ReactNode }>) {
  return (
    <html lang="en">
      <head>
        <HeadContent />
      </head>
      <body>
        <main>{children}</main>
        <Scripts />
      </body>
    </html>
  );
}
