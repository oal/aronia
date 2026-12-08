import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { SelectField, type Option } from "./ui.js";

type Sort = "updated" | "title" | "created";

const OPTIONS: readonly Option<Sort>[] = [
  { id: "updated", label: "Last edited" },
  { id: "title", label: "Title" },
  { id: "created", label: "Created" },
];

const meta = {
  title: "Building blocks/Fields/SelectField",
  component: SelectField<Sort>,
  args: { label: "Sort by", value: "updated", options: OPTIONS, onChange: () => {} },
  render: function Render(args) {
    const [value, setValue] = useState<Sort>(args.value);
    return <SelectField {...args} value={value} onChange={setValue} />;
  },
} satisfies Meta<typeof SelectField<Sort>>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Default: Story = {};
/** The label kept for assistive technology only, where the context names the choice. */
export const HiddenLabel: Story = { args: { hideLabel: true } };
export const Disabled: Story = { args: { isDisabled: true } };
