import type { Meta, StoryObj } from "@storybook/react-vite";
import { LeaveQuestion } from "./LeaveQuestion.js";

const nothing = () => undefined;

/** The question before something unsaved is left: recipients, uploads, a value that isn't finished, an extension's section. */
const meta = {
  title: "Building blocks/Leave question",
  component: LeaveQuestion,
  args: {
    isOpen: true,
    title: "Leave without saving recipients?",
    text: "Your changes to recipients haven't been saved.",
    stay: "Keep editing",
    leave: "Leave without saving",
    onStay: nothing,
    onLeave: nothing,
    testId: "story-leave",
  },
  parameters: { layout: "fullscreen" },
} satisfies Meta<typeof LeaveQuestion>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Default: Story = {};
