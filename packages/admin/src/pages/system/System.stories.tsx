import type { Meta, StoryObj } from "@storybook/react-vite";
import { systemHost } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { HandlersPage } from "./Handlers.js";
import { JsonText, NoTabAccess, SystemLayout } from "./System.js";
import { WebhooksPage } from "./Webhooks.js";

function Page({ tab = "webhooks" }: { tab?: "webhooks" | "handlers" }) {
  return (
    <StoryRouter path={`/system/${tab}`} outlet={tab === "webhooks" ? <WebhooksPage /> : <HandlersPage />}>
      <SystemLayout />
    </StoryRouter>
  );
}

/**
 * System (for whoever holds webhooks.manage, jobs.run or handlers.manage): a tab for each one held, the tab's page
 * below. Every rule is the core's; the pages show what it answers.
 */
const meta = {
  title: "System/System",
  component: Page,
  parameters: { fakeHost: systemHost() },
} satisfies Meta<typeof Page>;

export default meta;
type Story = StoryObj<typeof meta>;

/** An administrator: Webhooks, Jobs and Event handlers. */
export const Default: Story = {};

/** Someone who may only manage event handlers: that tab alone. */
export const HandlersOnly: Story = { args: { tab: "handlers" }, parameters: { fakeHost: systemHost({ permissions: ["handlers.manage"] }) } };

/** Someone with none of the three (an address typed by hand). */
export const NoAccess: Story = { parameters: { fakeHost: systemHost({ permissions: [] }) } };

/** On a phone. */
export const Phone: Story = { globals: { viewport: { value: "mobile2", isRotated: false } } };

/** A tab opened without its permission. */
export const TabWithoutAccess: StoryObj<typeof NoTabAccess> = {
  render: () => (
    <StoryRouter path="/system/jobs">
      <NoTabAccess />
    </StoryRouter>
  ),
};

/** A JSON value as code (a run's input or result). */
export const Json: StoryObj<typeof JsonText> = {
  render: () => <JsonText value={{ title: "Weekly", count: 3 }} />,
};
