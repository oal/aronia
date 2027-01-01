// Covers: FormsList.tsx, FormPage.tsx, SubmissionDetail.tsx, DeleteSubmissionDialog.tsx, FormsSection.tsx
import type { Meta, StoryObj } from "@storybook/react-vite";
import { EntryActionDialog } from "../content/EntryActions.js";
import { formsHost, formIds, submissionIds, type FormsOptions } from "../../../testing/formsFixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { SectionNameContext } from "../../extensions/sections/context.js";
import { catalogs } from "../../i18n/i18n.js";
import { DeleteSubmissionDialog } from "./DeleteSubmissionDialog.js";
import { FormsSection } from "./FormsSection.js";
import { SubmissionDetail } from "./SubmissionDetail.js";

const FORMS_TITLES: Readonly<Record<string, string>> = Object.fromEntries(Object.entries(catalogs).map(([language, catalog]) => [language, catalog["nav.forms"]]));
const FORMS_EXTENSION = {
  name: "forms",
  api: 1,
  base: "/",
  script: "",
  styles: [],
  editors: [],
  section: { titles: FORMS_TITLES, icon: "inbox", operations: ["forms.list"] },
};

type View =
  | { kind: "list" }
  | { kind: "inbox"; show?: "handled" | "all"; form?: string }
  | { kind: "spam"; form?: string }
  | { kind: "recipients"; form?: string }
  | { kind: "detail"; submission?: string }
  | { kind: "delete"; submission?: string }
  | { kind: "deleteForm" };

function Section({ path, search = {} }: { path: string[]; search?: Record<string, string> }) {
  return (
    <StoryRouter path={`/forms${path.length > 0 ? `/${path.join("/")}` : ""}`}>
      <SectionNameContext.Provider value="forms">
        <FormsSection path={path} search={search} />
      </SectionNameContext.Provider>
    </StoryRouter>
  );
}

function Show({ view }: { view: View }) {
  if (view.kind === "list") return <Section path={[]} />;
  if (view.kind === "detail")
    return (
      <StoryRouter path={`/forms/${formIds.contact}`}>
        <SubmissionDetail
          formId={formIds.contact}
          submissionId={view.submission ?? submissionIds.latest}
          prev={null}
          next={null}
          onOpen={() => {}}
          onNext={() => {}}
          onClose={() => {}}
          onHandle={() => {}}
          onDelete={() => {}}
        />
      </StoryRouter>
    );
  if (view.kind === "delete")
    return (
      <StoryRouter path={`/forms/${formIds.contact}`}>
        <DeleteSubmissionDialog formId={formIds.contact} submission={view.submission ?? submissionIds.latest} onClose={() => {}} onDeleted={() => {}} onGone={() => {}} />
      </StoryRouter>
    );
  if (view.kind === "deleteForm")
    return (
      <StoryRouter path={`/entries/${formIds.contact}`}>
        <EntryActionDialog action="delete" entry={formIds.contact} title="Contact us" changeset={null} type="form" onClose={() => {}} onDone={() => {}} />
      </StoryRouter>
    );
  const form = view.form ?? formIds.contact;
  if (view.kind === "spam") return <Section path={[form, "spam"]} />;
  if (view.kind === "recipients") return <Section path={[form, "recipients"]} />;
  return <Section path={[form]} search={view.show ? { show: view.show } : {}} />;
}

/**
 * The Forms section: the forms with their counts and a way into each inbox, one form's submissions across languages,
 * a submission in full, its spam folder, and its recipients. Only on a host with the forms package; who may open,
 * export or change what comes from the core.
 */
const meta = {
  title: "Forms/Forms",
  component: Show,
  args: { view: { kind: "list" } },
  parameters: { fakeHost: formsHost(), extensions: [FORMS_EXTENSION] },
} satisfies Meta<typeof Show>;

export default meta;
type Story = StoryObj<typeof Show>;

export const Forms: Story = {};
export const NoForms: Story = { parameters: { fakeHost: formsHost({ empty: true }) } };
/** No forms.readSubmissions: the forms and their numbers stay, the inbox is closed and says why. */
export const WithoutPermission: Story = { parameters: { fakeHost: formsHost({ noPermission: true }) } };
/** A grant limited to English: no counts for the form, no export and no recipients. */
export const LimitedToLanguage: Story = { parameters: { fakeHost: formsHost({ localeLimited: true }) } };
/** A grant limited to one site: only that site's forms. */
export const LimitedToOneSite: Story = {
  parameters: { fakeHost: formsHost({ otherSite: true, siteLimited: true }) },
};

export const Inbox: Story = { args: { view: { kind: "inbox" } } };
/** A failed email is marked quietly on the row, with words for a screen reader. */
export const InboxWithFailedEmail: Story = { args: { view: { kind: "inbox" } }, parameters: { fakeHost: formsHost({ emailFailure: "noEmailSender" }) } };
export const Handled: Story = { args: { view: { kind: "inbox", show: "handled" } } };
export const All: Story = { args: { view: { kind: "inbox", show: "all" } } };
export const EmptyInbox: Story = { args: { view: { kind: "inbox" } }, parameters: { fakeHost: formsHost({ emptyInbox: true }) } };
export const InboxClosed: Story = { args: { view: { kind: "inbox" } }, parameters: { fakeHost: formsHost({ noPermission: true }) } };
export const InboxLimitedToLanguage: Story = { args: { view: { kind: "inbox" } }, parameters: { fakeHost: formsHost({ localeLimited: true }) } };
/** A deleted form keeps its submissions under the title it had. */
export const DeletedForm: Story = { args: { view: { kind: "inbox", form: formIds.deleted } } };
export const InboxPhone: Story = { args: { view: { kind: "inbox" } }, globals: { viewport: { value: "mobile2", isRotated: false } } };

export const Detail: Story = { args: { view: { kind: "detail" } } };
/** A submission whose email failed says why, what to do, and that the submission itself is safe. */
export const DetailWithFailedEmail: Story = { args: { view: { kind: "detail" } }, parameters: { fakeHost: formsHost({ emailFailure: "sendFailed", failedRecipients: 2 }) } };
/** Markup, a long line, an address and direction marks in answers stay text and wrap. */
export const DetailWithMarkup: Story = { args: { view: { kind: "detail", submission: submissionIds.markup } } };
export const DetailPhone: Story = { args: { view: { kind: "detail" } }, globals: { viewport: { value: "mobile2", isRotated: false } } };
/** Somebody else deleted it before it could be read. */
export const DetailGone: Story = { args: { view: { kind: "detail" } }, parameters: { fakeHost: formsHost({ submissionGone: true }) } };

export const Spam: Story = { args: { view: { kind: "spam" } } };
export const SpamWithoutPermission: Story = { args: { view: { kind: "spam" } }, parameters: { fakeHost: formsHost({ noPermission: true }) } };

export const Recipients: Story = { args: { view: { kind: "recipients" } } };
/** Recipients on a host with no email sender: nobody gets an email until the host is set up to send. */
export const RecipientsWithoutEmailSender: Story = { args: { view: { kind: "recipients" } }, parameters: { fakeHost: formsHost({ emailSender: false }) } };
export const RecipientsPhone: Story = { args: { view: { kind: "recipients" } }, globals: { viewport: { value: "mobile2", isRotated: false } } };
export const RecipientsLimitedToLanguage: Story = { args: { view: { kind: "recipients" } }, parameters: { fakeHost: formsHost({ localeLimited: true }) } };

export const DeleteDialog: Story = { args: { view: { kind: "delete" } } };
export const DeleteFormDialog: Story = { args: { view: { kind: "deleteForm" } } };

export type { FormsOptions };
