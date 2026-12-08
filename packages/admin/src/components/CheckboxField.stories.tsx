import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { CheckboxField } from "./ui.js";

const meta = {
  title: "Building blocks/Fields/CheckboxField",
  component: CheckboxField,
  args: { isSelected: false, children: "Show deleted pages", onChange: () => {} },
  render: function Render(args) {
    const [selected, setSelected] = useState(args.isSelected);
    return <CheckboxField {...args} isSelected={selected} onChange={setSelected} />;
  },
} satisfies Meta<typeof CheckboxField>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Unchecked: Story = {};
export const Checked: Story = { args: { isSelected: true } };
export const Disabled: Story = { args: { isDisabled: true } };
/** Held some other way (a role from configuration): checked, plainly not a choice, and said why. */
export const HeldElsewhere: Story = {
  args: { isSelected: true, isDisabled: true, children: "Editor", describedBy: "held-note" },
  render: (args) => (
    <div className="field">
      <CheckboxField {...args} />
      <p id="held-note" className="field-description">
        Given in the host's configuration.
      </p>
    </div>
  ),
};
