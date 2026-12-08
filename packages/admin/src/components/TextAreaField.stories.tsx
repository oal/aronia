import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { TextAreaField } from "./ui.js";

const meta = {
  title: "Building blocks/Fields/TextAreaField",
  component: TextAreaField,
  args: { label: "Description", value: "Copy for the autumn issue: bulbs, pruning and the first frost.", onChange: () => {} },
  render: function Render(args) {
    const [value, setValue] = useState(args.value);
    return <TextAreaField {...args} value={value} onChange={setValue} />;
  },
} satisfies Meta<typeof TextAreaField>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Default: Story = {};
export const WithDescription: Story = { args: { description: "Shown to reviewers beside the changes.", rows: 4 } };
export const Required: Story = { args: { value: "", isRequired: true } };
export const Invalid: Story = { args: { value: "", errorMessage: "Say what changed, for whoever reviews it." } };
export const Disabled: Story = { args: { isDisabled: true } };
