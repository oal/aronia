import type { Meta, StoryObj } from "@storybook/react-vite";
import { MenuItem } from "react-aria-components";
import { expect, userEvent, within } from "storybook/test";
import { ModeItems } from "../editor/EditorBar.js";
import { BarMenu } from "./BarMenu.js";

/** The bar's "…" menu. On a phone it holds the modes and, as lists of their own, the language and how the page is shown. */
const meta = {
  title: "Frame/Bar menu",
  component: BarMenu,
  args: {
    testId: "more",
    onAction: () => undefined,
    items: [
      { id: "check", label: "Check for problems", icon: "alert" },
      { id: "delete", label: "Delete", icon: "trash", danger: true, apart: true },
    ],
  },
  render: (args) => (
    <div className="bar">
      <BarMenu {...args} />
    </div>
  ),
} satisfies Meta<typeof BarMenu>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Open: Story = {
  play: async ({ canvasElement }) => {
    await userEvent.click(within(canvasElement).getByTestId("more"));
    await expect(within(document.body).getByRole("menuitem", { name: "Delete" })).toBeInTheDocument();
  },
};

export const OnAPhone: Story = {
  args: {
    top: <ModeItems modes={["browse", "edit", "translate"]} mode="edit" onChange={() => undefined} />,
    pages: [
      { id: "locale", label: "Language", icon: "globe", testId: "locale", items: () => <MenuItem className="menu-item">Norsk bokmål</MenuItem> },
    ],
  },
  play: async ({ canvasElement }) => {
    await userEvent.click(within(canvasElement).getByTestId("more"));
    await userEvent.click(await within(document.body).findByTestId("locale"));
    await expect(await within(document.body).findByTestId("bar-menu-back")).toBeInTheDocument();
  },
};
