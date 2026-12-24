import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { expect, userEvent, within } from "storybook/test";
import { deliveryList, systemHost, webhooks } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { DeliveryTable, SecretDialog, SystemDialog, TestResult, WebhookDialog, WebhookPage, WebhooksPage, type Delivery, type Webhook } from "./Webhooks.js";
import { Button } from "../../components/ui.js";

function Page() {
  return (
    <StoryRouter path="/system/webhooks">
      <WebhooksPage />
    </StoryRouter>
  );
}

/**
 * Webhooks: each one's address, events and state (failing since when, or disabled and why); New webhook… with the
 * event picker, filters, headers and, for entry events only, the document with where and select, checked by the core's
 * dry run as you type; the secret shown once.
 */
const meta = {
  title: "System/Webhooks",
  component: Page,
  parameters: { fakeHost: systemHost() },
} satisfies Meta<typeof Page>;

export default meta;
type Story = StoryObj<typeof meta>;

/** A search index fed with documents, the front end's revalidation (from configuration), a failing one and a disabled one. */
export const Default: Story = {};

/** No webhooks yet. */
export const Empty: Story = { parameters: { fakeHost: systemHost({ empty: true }) } };

/** On a phone: each webhook as a card. */
export const Phone: Story = { globals: { viewport: { value: "mobile2", isRotated: false } } };

function One({ id }: { id: string }) {
  return (
    <StoryRouter path={`/system/webhooks/${id}`}>
      <WebhookPage id={id} />
    </StoryRouter>
  );
}

/** A webhook's page: its documents read as Ola, filtered by where and select, and its deliveries with Redeliver. */
export const WithDocuments: StoryObj<typeof One> = { render: () => <One id={webhooks.search.id} /> };

/** A webhook from configuration: read only, but it can be tested and its deliveries redelivered. */
export const FromConfiguration: StoryObj<typeof One> = { render: () => <One id={webhooks.frontend.id} /> };

/** A disabled webhook: why, and Enable again. */
export const Disabled: StoryObj<typeof One> = { render: () => <One id={webhooks.old.id} /> };

/** Send test, and the receiver's answer. */
export const SendTest: StoryObj<typeof One> = {
  render: () => <One id={webhooks.slack.id} />,
  play: async () => {
    const page = within(document.body);
    await userEvent.click(await page.findByTestId("webhook-test"));
    await expect(await page.findByTestId("webhook-test-result")).toBeTruthy();
  },
};

/** Send test to a receiver that fails. */
export const SendTestFails: StoryObj<typeof One> = { ...SendTest, parameters: { fakeHost: systemHost({ testFails: true }) } };

function Dialog({ webhook }: { webhook: Webhook | null }) {
  const [open, setOpen] = useState(true);
  return (
    <StoryRouter path="/system/webhooks">
      <WebhookDialog isOpen={open} webhook={webhook} onClose={() => setOpen(false)} onSaved={() => setOpen(false)} />
    </StoryRouter>
  );
}

/** New webhook…: name, address, the events by group, the filters and headers. */
export const New: StoryObj<typeof Dialog> = { render: () => <Dialog webhook={null} /> };

/** Only entry events chosen: the document can be included, with where and select. */
export const NewWithDocuments: StoryObj<typeof Dialog> = {
  render: () => <Dialog webhook={null} />,
  play: async () => {
    const page = within(document.body);
    await userEvent.click(await page.findByRole("checkbox", { name: /Entry published|Oppføring publisert/ }));
    await userEvent.click(await page.findByRole("checkbox", { name: /Send each entry|Send hver oppførings/ }));
    await expect(await page.findByRole("textbox", { name: /where/ })).toBeTruthy();
  },
};

/** The core refuses the filter: its words, under the field it points at. */
export const RefusedFilter: StoryObj<typeof Dialog> = {
  render: () => <Dialog webhook={null} />,
  play: async () => {
    const page = within(document.body);
    await userEvent.click(await page.findByRole("checkbox", { name: /Entry published|Oppføring publisert/ }));
    await userEvent.click(await page.findByRole("checkbox", { name: /Send each entry|Send hver oppførings/ }));
    const where = await page.findByRole("textbox", { name: /where/ });
    await userEvent.click(where);
    await userEvent.paste('{"nosuchfield": 1}');
    await expect(await page.findByText(/nosuchfield/, { selector: ".field-error" }, { timeout: 3000 })).toBeTruthy();
  },
};

/** Edit…: the webhook as it is; header values aren't shown, only their names. */
export const Edit: StoryObj<typeof Dialog> = { render: () => <Dialog webhook={webhooks.search as unknown as Webhook} /> };

/** The address moves to another server: the headers were given for the old one, so they are asked for again. */
export const MovedToAnotherServer: StoryObj<typeof Dialog> = {
  render: () => <Dialog webhook={webhooks.slack as unknown as Webhook} />,
  play: async () => {
    const page = within(document.body);
    const url = (await page.findAllByRole("textbox"))[0]!;
    await userEvent.clear(url);
    await userEvent.type(url, "https://other.example.org/hooks");
    await expect(await page.findByText(/X-Channel-Key/, { selector: ".field-error" }, { timeout: 3000 })).toBeTruthy();
  },
};

/** The secret, shown once after creating, with Copy. */
export const Secret: StoryObj<typeof SecretDialog> = {
  render: () => (
    <StoryRouter path="/system/webhooks">
      <SecretDialog shown={{ name: "search-index", secret: "whsec_9f8e7d6c5b4a39281706f5e4d3c2b1a0" }} onClose={() => undefined} />
    </StoryRouter>
  ),
};

/** Deliveries: delivered, waiting after a 503, and given up. */
export const Deliveries: StoryObj<typeof DeliveryTable> = {
  render: () => (
    <StoryRouter path="/system/webhooks">
      <DeliveryTable deliveries={(deliveryList(webhooks.search.id) as { items: Delivery[] }).items} onRedelivered={() => undefined} onError={() => undefined} />
    </StoryRouter>
  ),
};

/** What Send test got back. */
export const TestAnswer: StoryObj<typeof TestResult> = {
  render: () => <TestResult delivery={(deliveryList(webhooks.search.id) as { items: Delivery[] }).items[0]!} />,
};

/** The System section's dialog frame. */
export const Frame: StoryObj<typeof SystemDialog> = {
  render: () => (
    <SystemDialog isOpen onClose={() => undefined} busy={false} testId="frame" title="A dialog" actions={<Button variant="primary">OK</Button>}>
      <p>Its body.</p>
    </SystemDialog>
  ),
};
