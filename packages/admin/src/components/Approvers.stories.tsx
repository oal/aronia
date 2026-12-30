import type { Meta, StoryObj } from "@storybook/react-vite";
import { ApproversLine } from "./Approvers.js";

/** Who can approve what the person is about to ask about, in the dialogs that ask. */
const meta = { title: "Components/Approvers", component: ApproversLine, args: { approvers: { names: ["Kari Nord", "Ola Berg"], count: 2, you: false } } } satisfies Meta<typeof ApproversLine>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Two: Story = {};
export const One: Story = { args: { approvers: { names: ["Kari Nord"], count: 1, you: false } } };
/** A few are named, and the rest are counted. */
export const Many: Story = { args: { approvers: { names: ["Anna Aas", "Kari Nord", "Ola Berg"], count: 12, you: true } } };
/** People without a name are only counted. */
export const Unnamed: Story = { args: { approvers: { names: [], count: 2, you: false } } };
export const UnnamedOrYou: Story = { args: { approvers: { names: [], count: 2, you: true } } };
export const OnlyYou: Story = { args: { approvers: { names: [], count: 0, you: true } } };
export const Nobody: Story = { args: { approvers: { names: [], count: 0, you: false } } };
