import type { Meta, StoryObj } from "@storybook/react-vite";
import { AroniaError } from "@aronia-cms/client";
import type { ReactNode } from "react";
import { libraryHost } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { BarAction, DocumentPage, DocumentPart, DocumentSection, EmptyDocument, NoAccess, Read, type Reading } from "./DocumentPage.js";
import { Frame } from "./Shell.js";
import { Badge, Button } from "./ui.js";

const TABS = [
  { to: "/settings", label: "General" },
  { to: "/settings/passkeys", label: "Passkeys" },
  { to: "/settings/connections", label: "Connections" },
] as const;

function Page({ children }: { children: ReactNode }) {
  return (
    <StoryRouter path="/settings/passkeys">
      <Frame>
        <DocumentSection label="Settings sections" tabs={TABS}>
          {children}
        </DocumentSection>
      </Frame>
    </StoryRouter>
  );
}

const reading = <T,>(over: Partial<Reading<T>>): Reading<T> => ({ data: undefined, error: null, isPending: false, isError: false, refetch: () => {}, ...over });

const trail = [{ label: "Settings", to: "/settings" }] as const;

/** The page People, System, Statistics, the settings and the schema plan share: tabs, one heading, one width, the main action in the bar. */
const meta = {
  title: "Frame/Document",
  component: Page,
  args: { children: null },
  parameters: { layout: "fullscreen", fakeHost: libraryHost() },
} satisfies Meta<typeof Page>;

export default meta;
type Story = StoryObj<typeof meta>;

/** What was just done is said under the heading. */
export const Default: Story = {
  render: () => (
    <Page>
      <DocumentPage title="Reading room" trail={trail} lede="Where it is and when it is open." mark={<Badge tone="success">Open</Badge>} tools={<Button>Print</Button>} said="The opening hours are saved." action={<BarAction icon="plus" label="Add opening hours" short="Add" onPress={() => {}} />}>
        <DocumentPart id="hours" title="Opening hours" text="The same every week.">
          <dl className="facts">
            <div>
              <dt>Weekdays</dt>
              <dd>10 to 18</dd>
            </div>
          </dl>
        </DocumentPart>
      </DocumentPage>
    </Page>
  ),
};

/** A very long title is cut with an ellipsis in the bar, with its whole text as a tooltip; the main action stays in sight. */
export const LongTitle: Story = {
  render: () => (
    <Page>
      <DocumentPage
        title="Spring opening hours at the main library, extended for the whole summer season and every holiday in between, with evening readings on Thursdays, a late night every last Friday of the month, and a family reading on the first Sunday."
        trail={trail}
        action={<BarAction icon="plus" label="Add opening hours" short="Add" onPress={() => {}} />}
      >
        <DocumentPart id="hours" title="Opening hours" text="The same every week.">
          <dl className="facts">
            <div>
              <dt>Weekdays</dt>
              <dd>10 to 18</dd>
            </div>
          </dl>
        </DocumentPart>
      </DocumentPage>
    </Page>
  ),
};

export const Loading: Story = {
  render: () => (
    <Page>
      <DocumentPage title="Reading room" trail={trail}>
        <Read query={reading({ isPending: true })}>{() => null}</Read>
      </DocumentPage>
    </Page>
  ),
};

/** A read that failed says why, and offers to try again. */
export const Failed: Story = {
  render: () => (
    <Page>
      <DocumentPage title="Reading room" trail={trail}>
        <Read query={reading({ isError: true, error: new AroniaError({ title: "Unavailable", status: 503, code: "unavailable", reason: null, detail: "The database can't be reached.", hint: null, fix: null, errors: [] }) })}>{() => null}</Read>
      </DocumentPage>
    </Page>
  ),
};

export const Empty: Story = {
  render: () => (
    <Page>
      <DocumentPage title="Reading room" trail={trail}>
        <EmptyDocument icon="clock" title="No opening hours yet." />
      </DocumentPage>
    </Page>
  ),
};

export const WithoutAccess: Story = {
  render: () => (
    <Page>
      <NoAccess title="Reading room" trail={trail} text="You can't see the reading room here." />
    </Page>
  ),
};
