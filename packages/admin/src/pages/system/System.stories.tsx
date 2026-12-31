import type { Meta, StoryObj } from "@storybook/react-vite";
import { systemHost } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { EventsPage } from "./Events.js";
import { HandlersPage } from "./Handlers.js";
import { JsonText, NoTabAccess, SystemSection } from "./System.js";
import { WebhooksPage } from "./Webhooks.js";

function Page({ tab = "webhooks" }: { tab?: "webhooks" | "handlers" | "events" }) {
  return (
    <StoryRouter
      path={`/system/${tab}`}
      outlet={tab === "webhooks" ? <WebhooksPage /> : tab === "handlers" ? <HandlersPage /> : <EventsPage filters={{}} />}
    >
      <SystemSection />
    </StoryRouter>
  );
}

/**
 * System (for whoever holds webhooks.manage, jobs.run, handlers.manage or audit.read): a tab for each one held, and Sites. Every rule is the core's; the pages show what it answers.
 */
const meta = {
  title: "System/System",
  component: Page,
  parameters: { fakeHost: systemHost() },
} satisfies Meta<typeof Page>;

export default meta;
type Story = StoryObj<typeof meta>;

/** An administrator: Webhooks, Jobs, Event handlers and Events. */
export const Default: Story = {};

/** Someone who may only manage event handlers: that tab alone. */
export const HandlersOnly: Story = { args: { tab: "handlers" }, parameters: { fakeHost: systemHost({ permissions: ["handlers.manage"] }) } };

/** Someone who may only read the event log: that tab alone. */
export const EventsOnly: Story = { args: { tab: "events" }, parameters: { fakeHost: systemHost({ permissions: ["audit.read"] }) } };

/** Someone with none of them (an address typed by hand). */
export const NoAccess: Story = { parameters: { fakeHost: systemHost({ permissions: [] }) } };

/** On a phone. */
export const Phone: Story = { globals: { viewport: { value: "mobile2", isRotated: false } } };

/** A tab opened without its permission. */
export const TabWithoutAccess: StoryObj<typeof NoTabAccess> = {
  render: () => (
    <StoryRouter path="/system/jobs">
      <NoTabAccess page="jobs" />
    </StoryRouter>
  ),
};

/** A JSON value as code (a run's input or result). */
export const Json: StoryObj<typeof JsonText> = {
  render: () => <JsonText value={{ title: "Weekly", count: 3 }} />,
};
