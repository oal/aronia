import type { Meta, StoryObj } from "@storybook/react-vite";
import { useSite } from "../../app.js";
import { ids, libraryHost } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { useContentModel } from "./ContentLayout.js";
import { NewEntryDialog } from "./NewEntry.js";
import { childTypesFor } from "./rules.js";

function NewEntry({ under }: { under: "top" | "news" }) {
  return (
    <StoryRouter path="/content">
      <NewEntryOf under={under} />
    </StoryRouter>
  );
}

function NewEntryOf({ under }: { under: "top" | "news" }) {
  const { model } = useContentModel();
  const { site } = useSite();
  if (!model || site === null) return null;
  const types = childTypesFor(model, under === "news" ? "newsList" : "landingPage");
  const parent = under === "news" ? { id: ids.news, label: "News" } : { id: ids.home, label: "Home" };
  return <NewEntryDialog isOpen onClose={() => {}} types={types} scope={{ model, site, changeset: null, locale: "en" }} parent={parent} heading={under === "news" ? "New child page" : "New page"} />;
}

/** New child page: the types the tree rules allow there (each with its description), then the title and address. */
const meta = {
  title: "Content/New entry dialog",
  component: NewEntry,
  args: { under: "top" },
  parameters: { fakeHost: libraryHost() },
} satisfies Meta<typeof NewEntry>;

export default meta;
type Story = StoryObj<typeof meta>;

/** Several types allowed: the type first. */
export const ChooseAType: Story = {};

/** One type allowed (a news list takes stories only): straight to its title and address. */
export const OneType: Story = { args: { under: "news" } };
