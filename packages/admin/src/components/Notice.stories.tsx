import type { Meta, StoryObj } from "@storybook/react-vite";
import { Button, Notice } from "./ui.js";

const meta = {
  title: "Building blocks/Notice",
  component: Notice,
  args: { tone: "info", title: "Edits go to the shared draft", children: <p>Everyone's edits meet here until they publish.</p> },
  argTypes: { tone: { control: "inline-radio", options: ["info", "success", "warning", "danger"] }, role: { control: "inline-radio", options: [undefined, "status", "alert"] } },
} satisfies Meta<typeof Notice>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Info: Story = {};
export const Success: Story = { args: { tone: "success", role: "status", title: "Published", children: <p>Planning a spring garden is live in English and Norwegian.</p> } };
/** Attention: something to decide before going on. */
export const Warning: Story = {
  args: {
    tone: "warning",
    title: "1 field needs a decision",
    children: (
      <>
        <p>Kari changed the heading in the shared draft after you started.</p>
        <div className="buttons">
          <Button size="sm">Show the conflict</Button>
        </div>
      </>
    ),
  },
};
export const Danger: Story = { args: { tone: "danger", role: "alert", title: "Couldn't publish", children: <p>The host refused: approval is required first.</p> } };
export const WithoutTitle: Story = { args: { tone: "info", title: undefined, children: <p>Changes in this changeset publish together.</p> } };

/** Every tone at once. */
export const AllTones: Story = {
  render: () => (
    <div className="story-stack">
      <Notice tone="info" title="Edits go to Spring campaign">
        <p>Only this changeset sees them until it publishes.</p>
      </Notice>
      <Notice tone="success" title="Approved">
        <p>Ola approved this content as it is now.</p>
      </Notice>
      <Notice tone="warning" title="2 problems before review">
        <p>The summary is empty in Norwegian, and an image has no alt text.</p>
      </Notice>
      <Notice tone="danger" title="Something went wrong">
        <p>The host can't be reached. Your edits are kept here and sent when it answers.</p>
      </Notice>
    </div>
  ),
};
