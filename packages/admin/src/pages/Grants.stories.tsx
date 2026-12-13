import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { expect, userEvent, within } from "storybook/test";
import { ids, peopleHost } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { GrantLimitsText, LimitedGrants, useLimitNames, type Grant, type HeldRole } from "./Grants.js";

const roles = [{ name: "editor" }, { name: "author" }, { name: "viewer" }];
const label = (role: string) => role.charAt(0).toUpperCase() + role.slice(1);

function Grants({ initial, held = [], isDisabled = false }: { initial: Grant[]; held?: HeldRole[]; isDisabled?: boolean }) {
  const [grants, setGrants] = useState<Grant[]>(initial);
  return (
    <StoryRouter path="/people">
      <div className="dialog-body">
        <LimitedGrants roles={roles} grants={grants} held={held} onChange={setGrants} isDisabled={isDisabled} roleLabel={label} />
      </div>
    </StoryRouter>
  );
}

/**
 * Limited grants in the roles and invitation dialogs (M21-B): a role given only in a site, under a page, for some
 * content types, in some locales or for the person's own entries. The core refuses a grant wider than the giver's own.
 */
const meta = {
  title: "People/Limited grants",
  component: Grants,
  parameters: { fakeHost: peopleHost() },
  args: { initial: [] },
} satisfies Meta<typeof Grants>;

export default meta;
type Story = StoryObj<typeof meta>;

/** Nobody limited yet: the form to add a grant. */
export const Empty: Story = {};

/** An author under News, and an editor of events in Norwegian only; an editor role from login.example.com, read-only. */
export const WithGrants: Story = {
  args: {
    initial: [
      { role: "author", site: "main", subtree: ids.news },
      { role: "editor", site: "main", types: ["eventPage"], locales: ["nb"] },
    ],
    held: [{ role: "viewer", source: "provider:corp", sourceName: "login.example.com", limits: { site: "main", ownOnly: true } }],
  },
};

/** Adding a grant: an author, in main, for their own entries. */
export const Adding: Story = {
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await userEvent.click(await canvas.findByRole("checkbox", { name: /Only entries they created|Bare oppføringer de har laget/ }));
    await userEvent.click(canvas.getByTestId("grant-add"));
    await expect(await canvas.findByTestId("grant-item")).toBeTruthy();
  },
};

/** While the dialog saves: nothing can change. */
export const Disabled: Story = { args: { initial: [{ role: "author", site: "main", subtree: ids.news }], isDisabled: true } };

function Limits({ limits }: { limits: Omit<Grant, "role"> }) {
  const names = useLimitNames([limits]);
  return <GrantLimitsText limits={limits} names={names} />;
}

/** A role's limits in words, as People shows them beside a role. */
export const LimitsInWords: StoryObj<typeof Limits> = {
  render: () => (
    <StoryRouter path="/people">
      <Limits limits={{ site: "main", subtree: ids.news, types: ["eventPage", "article"], locales: ["en", "nb"], ownOnly: true }} />
    </StoryRouter>
  ),
};
