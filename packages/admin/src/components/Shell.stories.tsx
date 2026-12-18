import type { Meta, StoryObj } from "@storybook/react-vite";
import type { ReactNode } from "react";
import { useSite } from "../app.js";
import { ContentLayout, useContentModel, useSiteLocale } from "../pages/content/ContentLayout.js";
import { ContentTree } from "../pages/content/ContentTree.js";
import { Home } from "../pages/Home.js";
import { changesets, ids, libraryHost } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { useFoldedRail } from "./frame.js";
import { Frame } from "./Shell.js";

/** The page tree as the Content section shows it, Home and News open. */
function TreePage() {
  const { model } = useContentModel();
  const { site } = useSite();
  const locale = useSiteLocale();
  if (!model || site === null) return null;
  return (
    <ContentLayout>
      <ContentTree model={model} site={site} locale={locale} search={{}} initialExpanded={[ids.home, ids.news]} />
    </ContentLayout>
  );
}

/** A page that folds the sidebar to its icon rail while it shows (as the entry editor does). */
function Folded({ children }: { children: ReactNode }) {
  useFoldedRail();
  return <>{children}</>;
}

function ShellAt({ path, page }: { path: string; page: "home" | "tree" }) {
  return (
    <StoryRouter path={path}>
      <Frame>{page === "home" ? <Home /> : <TreePage />}</Frame>
    </StoryRouter>
  );
}

/**
 * The frame of every page: the blackberry sidebar (the mark, the site, the sections, the person at its foot) and the top line
 * (breadcrumbs, where edits go, search). Working in a changeset colours the frame.
 */
const meta = {
  title: "Frame/Shell",
  component: ShellAt,
  args: { path: "/", page: "home" },
  parameters: { layout: "fullscreen", fakeHost: libraryHost() },
} satisfies Meta<typeof ShellAt>;

export default meta;
type Story = StoryObj<typeof meta>;

/** Home in the shared draft: a neutral top line. */
export const SharedDraft: Story = {};

/** The page tree while the tab works in a changeset: the top line's edge and tint, the switch filled. */
export const InAChangeset: Story = {
  args: { path: "/content", page: "tree" },
  parameters: { workingIn: changesets.april },
};

/** Working in an agent's changeset: named, with its spark; no colour of its own. */
export const AgentsChangeset: Story = {
  parameters: { workingIn: changesets.claude },
};

/** Two sites: the site switcher under the mark, on All sites (Ola reads both); Home's lists cover every site. */
export const TwoSites: Story = {
  parameters: { fakeHost: libraryHost({ twoSites: true }) },
};

/** Two sites, the library's chosen: Home follows it. */
export const TwoSitesOneChosen: Story = {
  parameters: { fakeHost: libraryHost({ twoSites: true }), site: "main" },
};

/** Content under All sites: it is one site's, and says which. */
export const TwoSitesContent: Story = {
  args: { path: "/content", page: "tree" },
  parameters: { fakeHost: libraryHost({ twoSites: true }) },
};

/** Folded to the icon rail (a page asks for it: the entry editor's Canvas layout). */
export const FoldedRail: Story = {
  render: (args) => (
    <StoryRouter path={args.path}>
      <Frame>
        <Folded>
          <Home />
        </Folded>
      </Frame>
    </StoryRouter>
  ),
  parameters: { workingIn: changesets.april },
};

/** At phone width: the sections as a tab bar at the bottom, More for the rest. */
export const Phone: Story = {
  args: { path: "/content", page: "tree" },
  globals: { viewport: { value: "mobile2", isRotated: false } },
  parameters: { workingIn: changesets.april },
};
