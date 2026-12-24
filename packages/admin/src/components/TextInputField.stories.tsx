import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { TextInputField } from "./ui.js";

const meta = {
  title: "Building blocks/Fields/TextInputField",
  component: TextInputField,
  args: { label: "Title", value: "Planning a spring garden", onChange: () => {} },
  render: function Render(args) {
    const [value, setValue] = useState(args.value);
    return <TextInputField {...args} value={value} onChange={setValue} />;
  },
} satisfies Meta<typeof TextInputField>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Default: Story = {};
export const WithDescription: Story = { args: { label: "Slug", value: "spring-garden", description: "The last part of the page's address." } };
export const Placeholder: Story = { args: { label: "Search", value: "", placeholder: "Title or address" } };
/** Refused: the core's reason under the field. */
export const Invalid: Story = { args: { label: "Slug", value: "Spring garden!", errorMessage: "Use lowercase letters, digits, hyphens (-) and underscores (_), starting and ending with a letter or digit." } };
export const Disabled: Story = { args: { isDisabled: true } };
