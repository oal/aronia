import type { Meta, StoryObj } from "@storybook/react-vite";
import { Toast } from "./Toast.js";

/** What was just done, with a way back. It stays until it is closed or another takes its place. */
const meta = {
  title: "Components/Toast",
  component: Toast,
  args: { message: { id: 1, text: "Dismissed for everyone. It comes back if it doubles, or after 90 days.", action: { label: "Undo", run: () => {} } }, onClose: () => {} },
} satisfies Meta<typeof Toast>;

export default meta;
type Story = StoryObj<typeof meta>;

export const WithUndo: Story = {};
export const Plain: Story = { args: { message: { id: 2, text: "It is back on the list." } } };

/** After publishing: the page on the site, in a tab of its own. */
export const WithLink: Story = { args: { message: { id: 4, text: "1 page is live.", link: { label: "See it on the site", href: "https://library.example.com/garden-talk-in-april" } } } };

/** After the publish dialog: where the work went. On a phone the action goes under the words. */
export const WentElsewhere: Story = { args: { message: { id: 3, text: "“Publish Garden talk in April and 2 more” goes live Monday 2 December 2030 at 09:00 CET. What you write next goes to the shared draft.", action: { label: "Open the changeset", run: () => undefined } } } };
