import type { Meta, StoryObj } from "@storybook/react-vite";
import { Button, HashDetails, PageHeader, StateBadge } from "./ui.js";

const meta = {
  title: "Building blocks/PageHeader",
  component: PageHeader,
  args: { title: "Content", lede: "Your site's pages as a tree, and every entry by type." },
} satisfies Meta<typeof PageHeader>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Default: Story = {};
export const WithActions: Story = {
  args: {
    actions: (
      <>
        <Button icon="history">History</Button>
        <Button variant="primary" icon="plus">
          New page
        </Button>
      </>
    ),
  },
};
/** A changeset's page: its state and fingerprint below the title. */
export const WithDetails: Story = {
  args: {
    title: "Spring campaign",
    lede: "New landing page and three articles for the spring issue.",
    actions: <Button variant="primary">Publish…</Button>,
    children: (
      <>
        <div className="buttons">
          <StateBadge state="in_review" />
        </div>
        <HashDetails hash="sha256:3f2a9c4d1b7e8f6a5c3d2e1f0a9b8c7d6e5f4a3b2c1d0e9f8a7b6c5d4e3f2a1b" />
      </>
    ),
  },
};
/** A long Norwegian title wraps; the actions drop below it. */
export const LongTitle: Story = {
  args: {
    title: "Vårkampanje for hageavdelingen med nye landingssider og artikler",
    lede: "Ny landingsside og tre artikler til vårnummeret.",
    actions: <Button variant="primary">Publiser…</Button>,
  },
};
