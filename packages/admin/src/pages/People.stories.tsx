import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState, type ReactNode } from "react";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { expect, userEvent, within } from "storybook/test";
import { useAccess } from "../app.js";
import { peopleHost, peopleRows } from "../../testing/fixtures.js";
import type { Call, Json } from "../../testing/fakeHost.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { Frame } from "../components/Shell.js";
import { Connections } from "./Connections.js";
import { PeopleList, PeopleSection, PersonPage } from "./People.js";
import { AccessDialog, HandedLink, InviteDialog, LinkDialog, RolesDialog, type Action } from "./PeopleDialogs.js";

type User = AuthoringResult<"users.list">["items"][number];
type Role = AuthoringResult<"roles.list">["items"][number];

const rows = peopleRows() as unknown as User[];
const roles: Role[] = [
  { name: "admin", permissions: ["*"], source: "builtIn" },
  { name: "editor", permissions: ["content.read", "content.write", "content.publish"], source: "builtIn" },
  { name: "reviewer", permissions: ["content.read", "changesets.approve"], source: "configuration" },
  { name: "author", permissions: ["content.read", "content.write"], source: "builtIn" },
] as unknown as Role[];

function Page({ path = "/people", children = <PeopleList search={{}} /> }: { path?: string; children?: ReactNode }) {
  return (
    <StoryRouter path={path} outlet={children}>
      <Frame>
        <PeopleSection />
      </Frame>
    </StoryRouter>
  );
}

/**
 * People (for those with users.manage): each person with their state, roles and where each comes from, how they sign
 * in, and their last sign-in (or until when an invitation is open), with the search and the state in the panel and Invite…
 * in the bar (by email or as a link to share). A name opens that person's page, with Set roles… in the bar and what else may
 * be done about them. Every rule stays the core's.
 */
const meta = {
  title: "People/People",
  component: Page,
  parameters: { layout: "fullscreen", fakeHost: peopleHost() },
} satisfies Meta<typeof Page>;

export default meta;
type Story = StoryObj<typeof meta>;

/** The library's staff: Ola (configuration's administrator), Nora, Kari (through login.example.com), an invitation, someone disabled. */
export const Default: Story = {};

/** Nobody matches the search or filter. */
export const Empty: Story = { parameters: { fakeHost: peopleHost({ empty: true }) } };

/** On a phone: each person as a card. */
export const Phone: Story = { globals: { viewport: { value: "mobile2", isRotated: false } } };

/** One person: the roles, how they sign in, and what may be done about their access. */
export const Person: Story = { render: () => <Page path="/people/nora@example.com"><PersonPage id="nora@example.com" /></Page> };

/** Someone invited: until when the invitation is open, and sending or revoking it. */
export const PersonInvited: Story = { render: () => <Page path="/people/ingrid.berg@example.com"><PersonPage id="ingrid.berg@example.com" /></Page> };

/** Someone disabled: Enable… is what the bar offers. */
export const PersonDisabled: Story = { render: () => <Page path="/people/per.hansen@example.com"><PersonPage id="per.hansen@example.com" /></Page> };

const LONG = "maximiliane.hohenstein-wiedenbrueck.reading-room-volunteers@branch-libraries.example.com";

/** Someone without a name, whose long email address is the heading, on a phone. */
export const PersonLongAddress: Story = {
  globals: { viewport: { value: "mobile2", isRotated: false } },
  parameters: { fakeHost: (call: Call) => (call.path.includes("/users/") ? { status: 200, body: { ...(rows[1] as object), id: LONG, email: LONG, name: null } as Json } : peopleHost()(call)) },
  render: () => <Page path={`/people/${LONG}`}><PersonPage id={LONG} /></Page>,
};

/** Nobody here has that id. */
export const PersonMissing: Story = { render: () => <Page path="/people/nobody@example.com"><PersonPage id="nobody@example.com" /></Page> };

/** The apps that act for everyone, for those with tokens.manage. */
export const ConnectedApps: Story = {
  parameters: { fakeHost: peopleHost({ connections: true }) },
  render: () => <Page path="/people/connections"><Connections everyone /></Page>,
};

type Which = "invite" | "roles" | "disable" | "delete" | "enable" | "recover" | "resend";

function Dialog({ which, resumed = false }: { which: Which; resumed?: boolean }) {
  const access = useAccess();
  const [open, setOpen] = useState(true);
  const close = () => setOpen(false);
  const action = (kind: Action["kind"], user: User): Action | null => (open ? { kind, user } : null);
  return (
    <StoryRouter path="/people">
      {which === "invite" ? <InviteDialog isOpen={open} onClose={close} roles={roles} access={access.data} onDone={close} resumed={resumed ? { email: "anne@example.com", name: "Anne Larsen", roles: ["editor"], grants: [], language: "nb", delivery: "email" } : null} /> : null}
      {which === "roles" ? <RolesDialog action={open ? rows[2]! : null} roles={roles} onClose={close} onDone={close} resumed={resumed ? { roles: ["reviewer"], grants: [] } : null} /> : null}
      {which === "disable" ? <AccessDialog action={action("disable", rows[1]!)} onClose={close} onDone={close} /> : null}
      {which === "enable" ? <AccessDialog action={action("enable", rows[4]!)} onClose={close} onDone={close} /> : null}
      {which === "delete" ? <AccessDialog action={action("delete", rows[4]!)} onClose={close} onDone={close} resumed={resumed} /> : null}
      {which === "recover" ? <LinkDialog action={open ? { kind: "recover", user: rows[1]! } : null} onClose={close} onDone={close} /> : null}
      {which === "resend" ? <LinkDialog action={open ? { kind: "resend", user: rows[3]! } : null} onClose={close} onDone={close} /> : null}
    </StoryRouter>
  );
}

/** Invite…: an email, an optional name, by email or as a link to share, the invitation's language, and roles. */
export const Invite: StoryObj<typeof Dialog> = { render: () => <Dialog which="invite" /> };

/** Invite… as a link to share: after the dry run's confirm token, the link, shown once, to copy. */
export const InviteByLink: StoryObj<typeof Dialog> = {
  render: () => <Dialog which="invite" />,
  play: async () => {
    const dialog = within(document.body);
    await userEvent.type(await dialog.findByRole("textbox", { name: /Email|E-post/ }), "anne@example.com");
    await userEvent.click(await dialog.findByRole("radio", { name: /Get a link to share|Få en lenke å dele/ }));
    await userEvent.click(await dialog.findByTestId("invite-confirm"));
    await expect(await dialog.findByTestId("handed-link-url")).toBeTruthy();
  },
};

/** A host with no email sender: sending by email fails, the dialog says why and switches to the link. */
export const InviteWithoutEmail: StoryObj<typeof Dialog> = {
  render: () => <Dialog which="invite" />,
  parameters: { fakeHost: peopleHost({ noEmail: true }) },
  play: async () => {
    const dialog = within(document.body);
    await userEvent.type(await dialog.findByRole("textbox", { name: /Email|E-post/ }), "anne@example.com");
    await userEvent.click(await dialog.findByTestId("invite-confirm"));
    await expect(await dialog.findByRole("alert")).toBeTruthy();
  },
};

/** Back from confirming it's them: the invitation as it was filled in, still theirs to send. */
export const InviteResumed: StoryObj<typeof Dialog> = { render: () => <Dialog which="invite" resumed /> };

/** Back from confirming it's them: the roles as they were chosen, not saved yet. */
export const SetRolesResumed: StoryObj<typeof Dialog> = { render: () => <Dialog which="roles" resumed /> };

/** Delete… when the core asks the person to confirm it's them first: Delete goes there, and comes back here. */
export const DeleteConfirmFirst: StoryObj<typeof Dialog> = {
  render: () => <Dialog which="delete" />,
  parameters: { fakeHost: peopleHost({ needsStepUp: true }) },
};

/** Back from confirming it's them: the deletion, still theirs to confirm. */
export const DeleteResumed: StoryObj<typeof Dialog> = { render: () => <Dialog which="delete" resumed /> };

/** Recovery link… for Nora: what it does, then by email or as a link to share. */
export const Recover: StoryObj<typeof Dialog> = { render: () => <Dialog which="recover" /> };

/** Send the invitation again… to Ingrid: by email, or a link to share instead. */
export const Resend: StoryObj<typeof Dialog> = { render: () => <Dialog which="resend" /> };

/** A link handed to you, as the dialogs show it: the URL to copy, until when it works, and whom it signs in as. */
export const LinkShown: StoryObj<typeof HandedLink> = {
  render: () => (
    <div className="dialog-body">
      <HandedLink shown={{ kind: "invitation", name: "Anne Larsen", link: "https://cms.example.com/auth/invitation?token=inv_9fK2xQ7mLp4TzWb8RcVd3Hs6", expiresAt: "2026-12-13T10:00:00Z" }} />
    </div>
  ),
};

/** A recovery link handed to you, without an expiry time from the host. */
export const RecoveryLinkShown: StoryObj<typeof HandedLink> = {
  render: () => (
    <div className="dialog-body">
      <HandedLink shown={{ kind: "recovery", name: "Nora Berg", link: "https://cms.example.com/auth/recovery?token=rec_9fK2xQ7mLp4TzWb8RcVd3Hs6", expiresAt: null }} />
    </div>
  ),
};

/** Set roles… for Kari: her editor role comes from login.example.com, checked and read-only. */
export const SetRoles: StoryObj<typeof Dialog> = { render: () => <Dialog which="roles" /> };

/** Disable… Nora: what it ends, counted by its dry run. */
export const Disable: StoryObj<typeof Dialog> = { render: () => <Dialog which="disable" /> };

/** Enable… Per again. */
export const Enable: StoryObj<typeof Dialog> = { render: () => <Dialog which="enable" /> };

/** Delete… Per: what goes, and that the history keeps an anonymous id. */
export const Delete: StoryObj<typeof Dialog> = { render: () => <Dialog which="delete" /> };

/** A refusal from the core, in the admin's words: Ola can't take roles.manage from himself. */
export const RefusedOwnRoles: StoryObj<typeof Dialog> = {
  render: () => <OwnRoles />,
  parameters: { fakeHost: peopleHost({ refuseOwn: true }) },
  play: async () => {
    const dialog = within(document.body);
    await userEvent.click(await dialog.findByRole("checkbox", { name: /admin/i }));
    await userEvent.click(await dialog.findByRole("button", { name: /Save|Lagre/ }));
    await expect(await dialog.findByRole("alert")).toBeTruthy();
  },
};

function OwnRoles() {
  const [open, setOpen] = useState(true);
  const ola = { ...rows[0]!, roles: [{ role: "admin", source: "assigned" }] } as unknown as User;
  return (
    <StoryRouter path="/people">
      <RolesDialog action={open ? ola : null} roles={roles} onClose={() => setOpen(false)} onDone={() => setOpen(false)} />
    </StoryRouter>
  );
}
