import type { Meta, StoryObj } from "@storybook/react-vite";
import { useSite } from "../app.js";
import { ContentLayout, useContentModel, useSiteLocale } from "../pages/content/ContentLayout.js";
import { ContentTree } from "../pages/content/ContentTree.js";
import { SitesOverview } from "../pages/content/SitesOverview.js";
import { ChangesetList } from "../pages/ChangesetList.js";
import { Home } from "../pages/Home.js";
import { changesets, ids, libraryFavicon, libraryHost, libraryOrigin, settingsHost } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { BarSlot } from "./frame.js";
import { Frame } from "./Shell.js";
import { Button } from "./ui.js";

/** The page tree as the Content section shows it, Home and News open; under All sites, the sites to choose from. */
function TreePage() {
  const { model } = useContentModel();
  const { site, allSites } = useSite();
  const locale = useSiteLocale();
  if (!model || site === null) return null;
  return (
    <ContentLayout>
      {allSites ? <SitesOverview /> : <ContentTree model={model} site={site} locale={locale} search={{}} initialExpanded={[ids.home, ids.news]} />}
    </ContentLayout>
  );
}

function ShellAt({ path, page }: { path: string; page: "home" | "tree" | "changesets" }) {
  return (
    <StoryRouter path={path}>
      <Frame>{page === "home" ? <Home /> : page === "changesets" ? <ChangesetList filters={{}} /> : <TreePage />}</Frame>
    </StoryRouter>
  );
}

/**
 * The frame of every page: the panel (the site and its sections, today, the assistant, the person at its foot), the stage
 * with the page, and the bar (the address, where edits go). Working in a changeset colours the bar.
 */
const meta = {
  title: "Frame/Shell",
  component: ShellAt,
  args: { path: "/", page: "home" },
  parameters: { layout: "fullscreen", fakeHost: libraryHost() },
} satisfies Meta<typeof ShellAt>;

export default meta;
type Story = StoryObj<typeof meta>;

/** Home in the shared draft: a plain bar. */
export const SharedDraft: Story = {};

/** The page tree while the tab works in a changeset: the bar's edge, the switch filled. */
export const InAChangeset: Story = {
  args: { path: "/content", page: "tree" },
  parameters: { workingIn: changesets.april },
};

/** Working in an agent's changeset: named, with its spark; no colour of its own. */
export const AgentsChangeset: Story = {
  parameters: { workingIn: changesets.claude },
};

/** Two sites: the site switcher in the Site tab, on All sites (Ola reads both); Home's lists cover every site. */
export const TwoSites: Story = {
  parameters: { fakeHost: libraryHost({ twoSites: true }) },
};

/** Two sites, the library's chosen: Home follows it. */
export const TwoSitesOneChosen: Story = {
  parameters: { fakeHost: libraryHost({ twoSites: true }), site: "main" },
};

/** Content under All sites: no site's tree but the sites to open, and an index of what belongs to no site. */
export const TwoSitesContent: Story = {
  args: { path: "/content", page: "tree" },
  parameters: { fakeHost: libraryHost({ twoSites: true }) },
};

/** Content under All sites at phone width: the cards one above the other, the index folded above them. */
export const TwoSitesContentPhone: Story = {
  args: { path: "/content", page: "tree" },
  globals: { viewport: { value: "mobile2", isRotated: false } },
  parameters: { fakeHost: libraryHost({ twoSites: true }) },
};

/** Content with the events site chosen: its tree as before. */
export const TwoSitesContentOneChosen: Story = {
  args: { path: "/content", page: "tree" },
  parameters: { fakeHost: libraryHost({ twoSites: true }), site: "events" },
};

/** Three sites' marks: the library's favicon, the events site's letter and City Museum's two, on the cards and in the switcher. */
export const SiteMarks: Story = {
  args: { path: "/content", page: "tree" },
  parameters: { fakeHost: libraryHost({ twoSites: true, museum: true }), favicons: { [libraryOrigin]: libraryFavicon } },
};

/** The marks with City Museum chosen: its two letters in the switcher. */
export const SiteMarksOneChosen: Story = {
  args: { path: "/content", page: "tree" },
  parameters: { fakeHost: libraryHost({ twoSites: true, museum: true }), favicons: { [libraryOrigin]: libraryFavicon }, site: "museum" },
};

/** The Changesets list under All sites: each changeset's site chips with the sites' marks. */
export const SiteMarksChangesets: Story = {
  args: { path: "/changesets", page: "changesets" },
  parameters: { fakeHost: libraryHost({ twoSites: true, museum: true }), favicons: { [libraryOrigin]: libraryFavicon } },
};

/** What a page puts in the bar: its modes after the address, its main action at the end. */
export const ModesAndAction: Story = {
  render: (args) => (
    <StoryRouter path={args.path}>
      <Frame>
        <Home />
        <BarSlot place="modes">
          <span>Browse</span>
        </BarSlot>
        <BarSlot place="action">
          <Button variant="primary">Publish this page</Button>
        </BarSlot>
      </Frame>
    </StoryRouter>
  ),
  parameters: { workingIn: changesets.april },
};

/** At phone width: the page first, the panel closed, the bar small. */
export const Phone: Story = {
  args: { path: "/content", page: "tree" },
  globals: { viewport: { value: "mobile2", isRotated: false } },
  parameters: { workingIn: changesets.april },
};

/** Signed in with a passkey long after the last sign-in through the identity provider: its roles don't count, and the frame says how to have them again. */
export const RolesNotCounting: Story = { parameters: { fakeHost: settingsHost({ providerRoles: "lapsed", signInAgain: true }) } };

/** The provider doesn't give those roles here any more. */
export const RolesOfARemovedProvider: Story = { parameters: { fakeHost: settingsHost({ providerRoles: "removed", signInAgain: true }) } };

/** On a phone. */
export const RolesNotCountingPhone: Story = { ...RolesNotCounting, globals: { viewport: { value: "mobile2", isRotated: false } } };
