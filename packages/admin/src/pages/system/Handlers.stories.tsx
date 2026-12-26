import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, userEvent, within } from "storybook/test";
import { handlers, parkedFailures, systemHost } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { HandlerActionDialog, HandlerCard, HandlersPage, type Handler, type HandlerFailure } from "./Handlers.js";

function Page() {
  return (
    <StoryRouter path="/system/handlers">
      <HandlersPage />
    </StoryRouter>
  );
}

/**
 * Event handlers: each one's lag, the event it waits on and its parked events; Replay (one or all), Skip
 * (confirmed against the dry run) and Forget for a handler the host no longer declares.
 */
const meta = {
  title: "System/Event handlers",
  component: Page,
  parameters: { fakeHost: systemHost() },
} satisfies Meta<typeof Page>;

export default meta;
type Story = StoryObj<typeof meta>;

/** A handler with parked events, a blocking one waiting on a failing event, and one no longer declared. */
export const Default: Story = {};

/** A handler that waits for another operation, not one that fails: no attempt counted. */
export const WaitingForAnother: Story = { parameters: { fakeHost: systemHost({ waiting: true }) } };

/** No handlers declared. */
export const Empty: Story = { parameters: { fakeHost: systemHost({ empty: true }) } };

/** A restored database. */
export const Restored: Story = { parameters: { fakeHost: systemHost({ restored: true }) } };

/** On a phone. */
export const Phone: Story = { globals: { viewport: { value: "mobile2", isRotated: false } } };

/** Replay all of a handler's parked events. */
export const ReplayAll: Story = {
  play: async () => {
    const page = within(document.body);
    await userEvent.click((await page.findAllByTestId("handler-replay-all"))[0]!);
    await expect(await page.findByTestId("handlers-done")).toBeTruthy();
  },
};

const parked = (parkedFailures as { items: HandlerFailure[] }).items;

/** One handler's card. */
export const Card: StoryObj<typeof HandlerCard> = {
  render: () => (
    <div className="card handler-card">
      <HandlerCard handler={handlers.mirror as unknown as Handler} parked={parked.filter((f) => f.handler === "search.mirror")} busy={null} onReplay={() => undefined} onSkip={() => undefined} onForget={() => undefined} />
    </div>
  ),
};

/** Skip…: what the handler moves past, from the dry run. */
export const Skip: StoryObj<typeof HandlerActionDialog> = {
  render: () => (
    <StoryRouter path="/system/handlers">
      <HandlerActionDialog action={{ kind: "skip", handler: handlers.ledger as unknown as Handler }} onClose={() => undefined} onDone={() => undefined} />
    </StoryRouter>
  ),
};

/** Skip… an event whose handling waits for another operation. */
export const SkipWaiting: StoryObj<typeof HandlerActionDialog> = {
  parameters: { fakeHost: systemHost({ waiting: true }) },
  render: () => (
    <StoryRouter path="/system/handlers">
      <HandlerActionDialog action={{ kind: "skip", handler: handlers.ledger as unknown as Handler }} onClose={() => undefined} onDone={() => undefined} />
    </StoryRouter>
  ),
};

/** Forget… a handler no longer declared. */
export const Forget: StoryObj<typeof HandlerActionDialog> = {
  render: () => (
    <StoryRouter path="/system/handlers">
      <HandlerActionDialog action={{ kind: "forget", handler: handlers.removed as unknown as Handler }} onClose={() => undefined} onDone={() => undefined} />
    </StoryRouter>
  ),
};
