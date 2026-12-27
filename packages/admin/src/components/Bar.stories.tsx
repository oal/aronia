import type { Meta, StoryObj } from "@storybook/react-vite";
import { changesets, libraryHost } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { useWorkingIn } from "../app.js";
import { Bar } from "./Bar.js";
import type { Crumb } from "./frame.js";

function BarAt({ crumbs, panelOpen }: { crumbs: readonly Crumb[]; panelOpen: boolean }) {
  const { changeset } = useWorkingIn();
  return (
    <StoryRouter>
      <div className="app story-bar" data-layer={changeset ? "changeset" : "shared"}>
        <Bar crumbs={crumbs} panelOpen={panelOpen} onTogglePanel={() => undefined} slotRef={() => null} />
      </div>
    </StoryRouter>
  );
}

/** The bar: the panel's button, the address as steps, and where edits go. A page's modes and main action join them (Frame/Shell). */
const meta = {
  title: "Frame/Bar",
  component: BarAt,
  args: { crumbs: [{ label: "Content", to: "/content" }, { label: "Spring opening hours at the main library" }], panelOpen: false },
  parameters: { layout: "fullscreen", fakeHost: libraryHost() },
} satisfies Meta<typeof BarAt>;

export default meta;
type Story = StoryObj<typeof meta>;

export const SharedDraft: Story = {};

/** The bar's edge and the switch in the changeset's colour. */
export const InAChangeset: Story = { parameters: { workingIn: changesets.april } };

/** At phone width: the way back as its arrow, the names cut to what fits. */
export const Phone: Story = { globals: { viewport: { value: "mobile2", isRotated: false } }, parameters: { workingIn: changesets.april } };
