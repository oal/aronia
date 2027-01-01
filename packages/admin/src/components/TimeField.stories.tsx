import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { TimeField } from "./TimeField.js";

const meta = {
  title: "Building blocks/Fields/TimeField",
  component: TimeField,
  args: { label: "Opens", value: "09:00:00", onChange: () => {} },
  render: function Render(args) {
    const [value, setValue] = useState(args.value);
    return <TimeField {...args} value={value} onChange={setValue} />;
  },
} satisfies Meta<typeof TimeField>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Default: Story = {};
export const Empty: Story = { args: { value: null } };
export const Invalid: Story = { args: { isInvalid: true } };
export const ReadOnly: Story = { args: { isReadOnly: true } };
export const Disabled: Story = { args: { isDisabled: true } };
