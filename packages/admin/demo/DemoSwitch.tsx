// The demonstration's own control, outside the admin's frame: a small bar at the bottom that says this is a
// demonstration and moves between its two steps (the admin's own navigation goes there too). Not an admin component:
// it uses no admin pieces, only the admin's tokens for colour. Never imported by the app.
import { useRouterState } from "@tanstack/react-router";
import type { createAdminRouter } from "../src/router.js";
import { ids } from "./content.js";

type AdminRouter = ReturnType<typeof createAdminRouter>;

/** The entry editor on the article, in Spring issue (the demonstration's first step). */
export const editorPath = `/entries/${ids.article}?locale=en&changeset=${ids.springIssue}`;

/** The compare route on the changeset the editor works in (M24): its article's changed text beside its page. */
export const comparePath = `/changesets/${ids.springIssue}/compare`;
const reviewPath = `/changesets/${ids.claude}`;

export function DemoSwitch({ router }: { router: AdminRouter }) {
  const pathname = useRouterState({ router, select: (s) => s.location.pathname });
  const step = pathname.startsWith(`/admin/changesets/${ids.claude}`) ? 2 : pathname.startsWith(`/admin/entries/${ids.article}`) ? 1 : 0;
  const go = (to: string) => void router.history.push(`/admin${to}`);
  return (
    <nav className="demo-switch" aria-label="Demonstration steps">
      <span className="demo-switch-label">
        Demo<span className="demo-switch-long">nstration</span>
      </span>
      <button type="button" className="demo-switch-step" aria-current={step === 1 ? "step" : undefined} onClick={() => go(editorPath)}>
        <span className="demo-switch-number" aria-hidden="true">1</span> Edit<span className="demo-switch-long"> an article</span>
      </button>
      <button type="button" className="demo-switch-step" aria-current={step === 2 ? "step" : undefined} onClick={() => go(reviewPath)}>
        <span className="demo-switch-number" aria-hidden="true">2</span> Review<span className="demo-switch-long"> Claude’s changes</span>
      </button>
    </nav>
  );
}
