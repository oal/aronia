// Stories for the extension API's documents, tabs, controls and pages.
import type { Meta, StoryObj } from "@storybook/react-vite";
import { AroniaError } from "@aronia-cms/client";
import { useState, type ReactNode } from "react";
import { Frame } from "../../components/Shell.js";
import { libraryHost } from "../../../testing/fixtures.js";
import type { AdminExtensionConfig } from "../../config.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { Button, Notice } from "../runtime.js";
import {
  Badge,
  DocumentPage,
  DocumentPart,
  EmptyDocument,
  Icon,
  Loading,
  NotFound,
  ProblemNotice,
  SectionTabs,
  SiteName,
  TextAreaField,
  Toast,
} from "./components.js";
import type { AdminIconName } from "@aronia-cms/admin-extensions";
import { SectionNameContext } from "../sections/context.js";

const ICONS: readonly AdminIconName[] = [
  "home", "inbox", "folder", "pencil", "trash", "restore", "menu", "filter", "close", "chevronDown", "chevronUp",
  "chevronRight", "arrowLeft", "arrowRight", "check", "plus", "copy", "more", "history", "arrowUp", "arrowDown",
  "upload", "alert", "clock", "info", "search", "external", "reload", "link", "globe",
];

const trail = [{ label: "Inbox", path: ["f1"] }] as const;

const FORMS: AdminExtensionConfig = {
  name: "forms",
  api: 1,
  base: "/admin/static/ext/forms/",
  script: "index-abc123.js",
  styles: [],
  editors: [],
  section: { titles: { en: "Forms", nb: "Skjemaer" }, icon: "inbox", operations: ["entries.find"] },
};

function InFrame({ children, path = "/forms/f1" }: { children: ReactNode; path?: string }) {
  return (
    <StoryRouter path={path}>
      <Frame>
        <SectionNameContext.Provider value="forms">{children}</SectionNameContext.Provider>
      </Frame>
    </StoryRouter>
  );
}

function refusal(): AroniaError {
  return new AroniaError({
    type: "about:blank",
    title: "Approval required",
    status: 403,
    code: "refused",
    reason: "approvalRequired",
    detail: "This request needs an approval before it publishes.",
    hint: "Ask for approval, then publish once it is approved.",
    fix: null,
    errors: [],
  });
}

function TabsShow({ withCounts = true }: { withCounts?: boolean }) {
  return (
    <InFrame>
      <SectionTabs
        label="Form sections"
        tabs={[
          { label: "Inbox", path: ["f1"], count: withCounts ? 12 : null, testId: "tab-inbox" },
          { label: "Spam", path: ["f1", "spam"], count: withCounts ? 0 : null, testId: "tab-spam" },
          { label: "Recipients", path: ["f1", "recipients"], search: { show: "all" }, testId: "tab-recipients" },
        ]}
      />
      <p className="section-text">The form's inbox, as its tabs open it.</p>
    </InFrame>
  );
}

function FieldsShow() {
  const [message, setMessage] = useState("Copy for the autumn issue: bulbs, pruning and the first frost.");
  return (
    <div className="story-stack story-form">
      <TextAreaField label="Message" value={message} onChange={setMessage} description="Shown to reviewers beside the change." rows={3} />
      <TextAreaField label="Refused" value="" onChange={() => undefined} errorMessage="Say what changed, for whoever reviews it." />
      <TextAreaField label="Disabled" value="Read only for now" onChange={() => undefined} isDisabled />
    </div>
  );
}

function ToastShow() {
  return (
    <div className="story-pad">
      <Toast
        message={{ id: 1, text: "Dismissed for everyone. It comes back if it doubles, or after 90 days.", action: { label: "Undo", run: () => undefined } }}
        onClose={() => undefined}
      />
    </div>
  );
}

const meta = {
  title: "Extensions/Components",
  component: Button,
  parameters: { layout: "fullscreen", fakeHost: libraryHost(), extensions: [FORMS] },
} satisfies Meta<typeof Button>;

export default meta;
type Story = StoryObj<typeof meta>;

const MANY = ["Posteingang", "Spamverdacht", "Empfängerinnen und Empfänger", "Benachrichtigungen", "Aufbewahrungsfristen", "Zugriffsberechtigungen", "Verknüpfte Seiten", "Änderungsverlauf"];

function ManyTabs() {
  return (
    <SectionTabs
      label="Bereiche des Formulars"
      tabs={MANY.map((label, index) => ({ label, path: ["f1", String(index)], count: index < 2 ? 1204 - index * 1204 : null }))}
    />
  );
}

/** A document page with its trail, state, action, one part and one empty part. */
export const DocumentPageStory: Story = {
  render: () => (
    <InFrame>
      <DocumentPage
        title="Contact us"
        trail={trail}
        description="Answers from the contact form."
        badge={<Badge tone="success">Live</Badge>}
        tools={<Button icon="pencil">Edit form</Button>}
        mainAction={<Button variant="primary" icon="plus" onPress={() => undefined}>New form</Button>}
      >
        <DocumentPart title="Details" description="Where the form lives." badge={<Badge>Draft changes</Badge>}>
          <dl className="facts">
            <div>
              <dt>Site</dt>
              <dd>
                <SiteName site="main" />
              </dd>
            </div>
            <div>
              <dt>Submissions</dt>
              <dd>24</dd>
            </div>
          </dl>
        </DocumentPart>
        <DocumentPart title="Submissions" bare>
          <EmptyDocument icon="inbox" title="No submissions yet">
            Answers will show here as they arrive.
          </EmptyDocument>
        </DocumentPart>
      </DocumentPage>
    </InFrame>
  ),
};

/** Long words everywhere: they wrap, the tabs scroll sideways to the one shown, and the main action stays in the bar. */
export const DocumentPageLong: Story = {
  render: () => (
    <InFrame path="/forms/f1/5">
      <DocumentPage
        title="Anmeldung zur Veranstaltungsreihe Grundstücksverkehrsgenehmigungszuständigkeit und Gartenpflege"
        trail={[{ label: "Formulare", path: ["forms"] }, { label: "Veranstaltungsanmeldungen und Warteliste" }]}
        description={
          <>
            <SiteName site="main" /> <Badge>Nicht veröffentlicht</Badge>
          </>
        }
        tools={<Button size="sm" icon="pencil">Formular bearbeiten</Button>}
        mainAction={<Button variant="primary" icon="plus">Neues Formular erstellen</Button>}
      >
        <ManyTabs />
        <DocumentPart
          title="Datenschutzgrundverordnungsbestimmungen für eingesandte Anmeldungen"
          description="Wie lange die Antworten bleiben."
          badge={<Badge tone="warning">Überprüfung ausstehend</Badge>}
          tools={<Button size="sm">Einstellungen ändern</Button>}
        >
          <p>Antworten werden nach neunzig Tagen gelöscht.</p>
        </DocumentPart>
      </DocumentPage>
    </InFrame>
  ),
};

/** A document page that loads. */
export const DocumentPageLoading: Story = {
  render: () => (
    <InFrame>
      <DocumentPage title="Contact us" trail={trail}>
        <Loading label="Loading…" />
      </DocumentPage>
    </InFrame>
  ),
};

/** A document page whose read failed. */
export const DocumentPageFailed: Story = {
  render: () => (
    <InFrame>
      <DocumentPage title="Contact us" trail={trail}>
        <ProblemNotice error={refusal()}>
          <div className="buttons">
            <Button onPress={() => undefined}>Try again</Button>
          </div>
        </ProblemNotice>
      </DocumentPage>
    </InFrame>
  ),
};

/** A part with nothing to show: the words stand in the part's own card. */
export const EmptyDocumentStory: Story = {
  render: () => (
    <InFrame path="/forms">
      <DocumentPage title="Forms">
        <DocumentPart title="All forms">
          <EmptyDocument icon="inbox" title="No forms yet">
            Forms that the site's model declares will show here.
          </EmptyDocument>
        </DocumentPart>
      </DocumentPage>
    </InFrame>
  ),
};

/** The admin's not found page. */
export const NotFoundStory: Story = {
  render: () => (
    <StoryRouter path="/missing">
      <NotFound />
    </StoryRouter>
  ),
};

/** Section tabs with counts, the current one marked. */
export const SectionTabsStory: Story = { render: () => <TabsShow /> };
/** Section tabs without counts. */
export const SectionTabsWithoutCounts: Story = { render: () => <TabsShow withCounts={false} /> };
/** Exact tabs are current only on their own address, not on a page below them. */
export const SectionTabsExact: Story = {
  render: () => (
    <InFrame path="/forms/f1/recipients">
      <SectionTabs
        label="Form sections"
        tabs={[
          { label: "Inbox", path: ["f1"], exact: true, testId: "tab-inbox" },
          { label: "Spam", path: ["f1", "spam"], exact: true, testId: "tab-spam" },
        ]}
      />
      <p className="section-text">No tab is current on a page below them.</p>
    </InFrame>
  ),
};

/** More tabs than there is room for: they scroll sideways, and the one shown is in view. */
export const SectionTabsMany: Story = { render: () => <InFrame path="/forms/f1/5"><ManyTabs /></InFrame> };

/** The admin's button variants, with icons, a tooltip and a test id. */
export const ButtonStory: Story = {
  render: () => (
    <div className="story-pad story-stack">
      <div className="buttons">
        <Button variant="primary" icon="plus" tip="Add a form" testId="add">
          Add
        </Button>
        <Button icon="pencil" tip="Edit the form">
          Edit
        </Button>
        <Button variant="quiet" icon="more" tip="More actions" />
        <Button variant="danger" icon="trash">
          Delete
        </Button>
        <Button icon="upload" isPending>
          Uploading
        </Button>
        <Button icon="check" isDisabled>
          Disabled
        </Button>
      </div>
      <div className="buttons">
        <Button size="sm" icon="check" testId="small">
          Small
        </Button>
        <Button variant="primary" icon="reload" isDisabled>
          Disabled primary
        </Button>
      </div>
    </div>
  ),
};

/** The admin's notices in every tone, with test ids. */
export const Notices: Story = {
  render: () => (
    <div className="story-pad story-stack">
      <Notice tone="success" title="Saved" testId="notice-success">
        <p>The recipients were saved.</p>
      </Notice>
      <Notice tone="warning" title="Check this" testId="notice-warning" reason="concurrentChange">
        <p>Somebody changed the form meanwhile.</p>
      </Notice>
      <Notice tone="danger" title="Refused" testId="notice-danger">
        <p>The permission is missing.</p>
      </Notice>
      <Notice tone="info" testId="notice-info">
        <p>It stays in the draft until you publish.</p>
      </Notice>
    </div>
  ),
};

/** The admin's badges in every tone. */
export const Badges: Story = {
  render: () => (
    <div className="story-pad buttons">
      <Badge>Neutral</Badge>
      <Badge tone="accent">Accent</Badge>
      <Badge tone="changeset">Changeset</Badge>
      <Badge tone="success">Success</Badge>
      <Badge tone="warning">Warning</Badge>
      <Badge tone="danger">Danger</Badge>
    </div>
  ),
};

/** A text area's states. */
export const TextAreas: Story = { render: () => <div className="story-pad"><FieldsShow /></div> };

/** A quiet loading line. */
export const LoadingLine: Story = { render: () => <div className="story-pad"><Loading label="Loading…" /></div> };

/** A refusal and an unexpected error. */
export const Problems: Story = {
  render: () => (
    <div className="story-pad story-stack">
      <ProblemNotice error={refusal()} />
      <ProblemNotice error={new Error("Failed to fetch")} />
    </div>
  ),
};

/** The admin's icons by their public names. */
export const Icons: Story = {
  render: () => (
    <div className="story-pad">
      <ul className="story-icons">
        {ICONS.map((name) => (
          <li key={name}>
            <Icon name={name} />
            <code>{name}</code>
          </li>
        ))}
      </ul>
    </div>
  ),
};

/** A site's mark and name, in the UI language. */
export const SiteNames: Story = {
  render: () => (
    <div className="story-pad story-stack">
      <p>
        <SiteName site="main" />
      </p>
      <p>
        <SiteName site="events" />
      </p>
      <p>
        <SiteName site="unknown-site" />
      </p>
      <p>
        <SiteName site={null} />
        (no site)
      </p>
    </div>
  ),
};

/** The admin's toast with an action. */
export const ToastStory: Story = { render: () => <ToastShow /> };
