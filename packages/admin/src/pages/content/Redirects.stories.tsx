import type { Meta, StoryObj } from "@storybook/react-vite";
import { changesets } from "../../../testing/fixtures.js";
import { redirectsHost } from "../../../testing/redirectFixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import type { AddressCheck } from "../../model/redirects.js";
import { Frame } from "../../components/Shell.js";
import { AddressTrace } from "./AddressTrace.js";
import { useContentModel } from "./ContentLayout.js";
import type { ListSearch } from "./EntryList.js";
import { RedirectForm } from "./RedirectForm.js";
import { Redirects } from "./Redirects.js";

function View({ search }: { search: ListSearch }) {
  return (
    <StoryRouter path="/content/types/redirect">
      <Frame>
        <ViewOf search={search} />
      </Frame>
    </StoryRouter>
  );
}

function ViewOf({ search }: { search: ListSearch }) {
  const { model } = useContentModel();
  const type = model?.types.get("redirect");
  return model && type ? <Redirects model={model} type={type} site="main" search={search} /> : null;
}

function FormOf({ locales, from }: { locales: string[]; from: string }) {
  const { model } = useContentModel();
  const type = model?.types.get("redirect");
  return model && type ? (
    <div className="table-card">
      <RedirectForm model={model} type={type} site="main" locales={locales} from={from} locale={null} onCreated={() => undefined} onCancel={() => undefined} />
    </div>
  ) : null;
}

/** A site's redirects: those people made and those moved pages left, with a search that also looks an address up. */
const meta = {
  title: "Content/Redirects",
  component: View,
  args: { search: {} },
  parameters: { layout: "fullscreen", fakeHost: redirectsHost() },
} satisfies Meta<typeof View>;

export default meta;
type Story = StoryObj<typeof meta>;

export const All: Story = {};

export const InAChangeset: Story = { parameters: { workingIn: changesets.april } };

export const Searched: Story = { args: { search: { q: "garden" } } };

export const FromMovedPages: Story = { args: { search: { origin: "moved" } } };

export const Deleted: Story = { args: { search: { deleted: true } } };

/** On a phone the list comes first, with Filters for the search. */
export const OnPhone: Story = { globals: { viewport: { value: "mobile2", isRotated: false } } };

export const None: Story = { parameters: { fakeHost: redirectsHost({ noRedirects: true }) } };

export const ReadOnly: Story = { parameters: { fakeHost: redirectsHost({ readsOnly: true }) } };

/** Two redirects on the way to a page: the first could lead straight there. */
export const AChain: Story = { args: { search: { q: "/when-open" } } };

export const APage: Story = { args: { search: { q: "/contact" } } };

export const AnotherSite: Story = { args: { search: { q: "/catalogue" } } };

export const ALoop: Story = { args: { search: { q: "/fair" } } };

export const Nothing: Story = { args: { search: { q: "/hours" } } };

/** The page an address led to isn't published any more. */
export const Gone: Story = { args: { search: { q: "/board" } } };

/** Nothing answers yet, and a redirect from there waits to be published. */
export const Waiting: Story = { args: { search: { q: "/summer-reading-2025" } } };

const fallback: AddressCheck = {
  site: "main",
  outcome: "page",
  steps: [
    { address: "https://library.example.org/nb/staff-room", locale: "nb", redirect: { origin: "alias", from: "https://library.example.org", status: 301, location: "https://library.example.com/nb/staff-room" } },
    { address: "/nb/staff-room", locale: "nb", redirect: { origin: "fallback", from: "/nb/staff-room", status: 302, location: "/staff-room" } },
    { address: "/staff-room", locale: "en", page: { id: "0195f3b0-0000-7000-8000-00000000000e", type: "landingPage", title: "Staff room", url: "/staff-room", locale: "en", visibility: [["staff"]] } },
  ],
};

/** The site's other host name, a language the page isn't in, and a page only some visitors may read. */
export const Trace: Story = {
  render: () => (
    <StoryRouter>
      <AddressTrace check={fallback} changeset={null} />
    </StoryRouter>
  ),
};

const letterCase: AddressCheck = {
  site: "main",
  outcome: "page",
  steps: [
    { address: "/ABOUT-US", locale: "en", redirect: { origin: "letterCase", from: "/about-us", status: 301, location: "/about-us" } },
    { address: "/about-us", locale: "en", page: { id: "0195f3b0-0000-7000-8000-000000000009", type: "landingPage", title: "About us", url: "/about-us", locale: "en", visibility: [] } },
  ],
};

/** Another letter case of an address answers a permanent redirect to the canonical one. */
export const LetterCase: Story = {
  render: () => (
    <StoryRouter>
      <AddressTrace check={letterCase} changeset={null} />
    </StoryRouter>
  ),
};

/** With a host per locale the address doesn't say its language, so the form asks. */
export const Form: Story = {
  render: () => (
    <StoryRouter>
      <FormOf locales={["en", "nb"]} from="/hours" />
    </StoryRouter>
  ),
};
