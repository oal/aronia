// Covers: PageTree.tsx (the panel's rows; ContentTree.stories.tsx has the stage's), AlsoOnSite.tsx, ContentLayout.tsx
import type { Meta, StoryObj } from "@storybook/react-vite";
import { bigSite, bigSiteHost } from "../../../testing/bigSite.js";
import type { Answer, Handler } from "../../../testing/fakeHost.js";
import { changesets, ids, libraryHost } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { StagedContext, StagedTitleContext, type Staged } from "../../components/frame.js";
import { SiteTab } from "./SiteTab.js";

function Tab({ path, staged }: { path: string; staged: Staged | null }) {
  return (
    <StoryRouter path={path}>
      <StagedContext.Provider value={staged}>
        <StagedTitleContext.Provider value={staged?.title ?? null}>
          <div className="story-site-tab">
            <SiteTab shown onPick={() => undefined} />
          </div>
        </StagedTitleContext.Provider>
      </StagedContext.Provider>
    </StoryRouter>
  );
}

const over = (tree: (root: string | null) => Answer): Handler => {
  const library = libraryHost();
  return (call) => {
    const url = new URL(call.path, "https://cms.example.com");
    return url.pathname.endsWith("/sites/main/tree") ? tree(url.searchParams.get("root")) : library(call);
  };
};

/**
 * The panel's Site tab: the site and New page, the page tree in rows of one line, and what else the site has. The page
 * on the stage is filled; a pencil marks an edit in the shared draft, layers one in the changeset.
 */
const meta = {
  title: "Content/Site tab",
  component: Tab,
  args: { path: "/", staged: null },
  parameters: { fakeHost: libraryHost({ twoSites: true }), site: "main" },
} satisfies Meta<typeof Tab>;

export default meta;
type Story = StoryObj<typeof meta>;

export const SharedDraft: Story = {};

export const InAChangeset: Story = { parameters: { workingIn: changesets.april } };

/** A page on the stage, three levels down: the pages above it are open. */
export const APageOpen: Story = { args: { path: `/entries/${bigSite.ids["Harbour branch"]}` }, parameters: { fakeHost: bigSiteHost() } };

/** Its section has more pages than the panel shows: the first ones, those with edits, the open one, and the way to the rest. */
export const ALongSection: Story = { args: { path: `/entries/${bigSite.ids["Reading list 1200"]}` }, parameters: { fakeHost: bigSiteHost() } };

/** An entry that isn't in the tree: its type is marked. */
export const AnEntryOutsideTheTree: Story = {
  args: { path: "/entries/0195f3b0-0000-7000-8000-0000000000a2", staged: { id: "0195f3b0-0000-7000-8000-0000000000a2", type: "author", site: null, locale: null, status: "published", title: "Ingrid Berg" } },
};

/** A menu on the stage: the menus are unfolded. */
export const AMenuOpen: Story = {
  args: { path: `/entries/${ids.mainMenu}`, staged: { id: ids.mainMenu, type: "menu", site: "main", locale: "en", status: "published", title: "main" } },
};

/** What belongs to no site. */
export const AllSites: Story = { parameters: { site: "*" } };

/** Limited to News: the rest can be read. */
export const LimitedToASubtree: Story = { parameters: { fakeHost: libraryHost({ limitedTo: ids.news }) } };

export const NoPagesYet: Story = { parameters: { fakeHost: over(() => ({ status: 200, body: { site: "main", changeset: null, items: [], next: null } })) } };

export const CouldNotBeRead: Story = { parameters: { fakeHost: over(() => ({ status: 503, body: { type: "about:blank", title: "The database can't be reached", status: 503, code: "unavailable" } })) } };
