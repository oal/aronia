import type { Meta, StoryObj } from "@storybook/react-vite";
import { useSite } from "../../app.js";
import { ids, libraryHost } from "../../../testing/fixtures.js";
import { useContentModel } from "./ContentLayout.js";
import { MoveDialog } from "./MoveDialog.js";

function Move({ title }: { title: string }) {
  const { model } = useContentModel();
  const { site } = useSite();
  if (!model || site === null) return null;
  return <MoveDialog moving={{ id: ids.gardenTalk, type: "eventPage", title }} model={model} scope={{ site, changeset: null, locale: "en" }} onClose={() => {}} onMoved={() => {}} />;
}

/** Move to…: a new parent (searched among the pages the tree rules allow above it), then a place among its children. */
const meta = {
  title: "Content/Move dialog",
  component: Move,
  args: { title: "Garden talk in April" },
  parameters: { fakeHost: libraryHost() },
} satisfies Meta<typeof Move>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Open: Story = {};
