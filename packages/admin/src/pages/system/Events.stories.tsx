import type { Meta, StoryObj } from "@storybook/react-vite";
import { systemHost } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { EventsPage, type EventFilters } from "./Events.js";
import { SystemSection } from "./System.js";

function Page({ filters = {} }: { filters?: EventFilters }) {
  return (
    <StoryRouter path="/system/events" outlet={<EventsPage filters={filters} />}>
      <SystemSection />
    </StoryRouter>
  );
}

/**
 * The event log (events.list): newest first, with filters in the panel and the address, a type picker from events.types, actors
 * with their client, links to entries and changesets by short id, payloads on demand and more pages.
 */
const meta = {
  title: "System/Events",
  component: Page,
  parameters: { fakeHost: systemHost() },
} satisfies Meta<typeof Page>;

export default meta;
type Story = StoryObj<typeof meta>;

/** A person, an agent, a service, a refusal, a draft event and an unknown type, with more pages after the first. */
export const Default: Story = {};

/** No events. */
export const Empty: Story = { parameters: { fakeHost: systemHost({ empty: true }) } };

/** One type filtered in the address. */
export const Filtered: Story = { args: { filters: { type: "entry.published" } } };

/** Without audit.read: no access to the tab. */
export const NoAccess: Story = { parameters: { fakeHost: systemHost({ permissions: ["webhooks.manage"] }) } };

/** On a phone. */
export const Phone: Story = { globals: { viewport: { value: "mobile2", isRotated: false } } };
