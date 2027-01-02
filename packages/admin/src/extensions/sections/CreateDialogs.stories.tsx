// Stories for a section's create dialogs: a new page with its title filled in, a new redirect, and a redirect that
// begins with the closest page preselected.
import type { Meta, StoryObj } from "@storybook/react-vite";
import { useEffect, useRef, type ReactNode } from "react";
import { ids } from "../../../testing/fixtures.js";
import { statisticsHost } from "../../../testing/statisticsFixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { useI18n } from "../../i18n/i18n.js";
import { SectionNameContext } from "./context.js";
import { CreateDialogs } from "./CreateDialogs.js";
import { useNewEntry, useNewRedirect } from "./create.js";

interface Args {
  kind: "page" | "redirect";
  suggestion?: boolean | undefined;
}

function Section({ kind, suggestion }: Args): ReactNode {
  const { t } = useI18n();
  const newPage = useNewEntry(["landingPage"]);
  const newRedirect = useNewRedirect();
  const started = useRef(false);
  useEffect(() => {
    if (started.current) return;
    if (kind === "page" && newPage !== null) {
      started.current = true;
      void newPage({ heading: "New page for “interlibrary loan”", title: "Interlibrary loan" });
    }
    if (kind === "redirect" && newRedirect !== null) {
      started.current = true;
      void newRedirect({
        path: "/hours",
        locale: "en",
        suggestion: suggestion
          ? { id: ids.hours, type: "landingPage", title: "Opening hours", note: t("stats.redirect.suggested") }
          : null,
      });
    }
  }, [kind, suggestion, newPage, newRedirect, t]);
  return (
    <div className="story-pad">
      <h1>Missing pages</h1>
      <p className="muted">Addresses people asked for that lead nowhere.</p>
    </div>
  );
}

function Scene({ kind, suggestion }: Args): ReactNode {
  return (
    <StoryRouter path="/made">
      <SectionNameContext.Provider value="made">
        <CreateDialogs>
          <Section kind={kind} suggestion={suggestion} />
        </CreateDialogs>
      </SectionNameContext.Provider>
    </StoryRouter>
  );
}

const meta = {
  title: "Extensions/Create dialogs",
  component: Scene,
  args: { kind: "page" },
  parameters: { layout: "fullscreen", fakeHost: statisticsHost() },
} satisfies Meta<typeof Scene>;

export default meta;
type Story = StoryObj<typeof meta>;

/** The New entry dialog, with the title filled in. */
export const Page: Story = { args: { kind: "page" } };

/** The New redirect dialog, with no page picked yet. */
export const Redirect: Story = { args: { kind: "redirect" } };

/** The New redirect dialog with the closest page preselected and the note that says why. */
export const Suggestion: Story = { args: { kind: "redirect", suggestion: true } };
