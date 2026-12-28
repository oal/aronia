import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { Welcome } from "../pages/Start.js";
import { BarSlot, useBreadcrumbs } from "../components/frame.js";
import { Frame } from "../components/Shell.js";
import { changesets, libraryHost } from "../../testing/fixtures.js";
import { EntryActions, Holders, ModeControl, SaveIndicator, type Holder, type MainAction, ModeToggle } from "./EditorBar.js";
import type { EditorMode } from "./search.js";
import type { SaveState } from "./session.js";

interface Args {
  mode: EditorMode;
  modes: readonly EditorMode[];
  state: SaveState;
  others: readonly Holder[];
  main: MainAction | null;
  open: boolean;
}

function Page({ mode, modes, state, others, main, open }: Args) {
  const [chosen, setChosen] = useState(mode);
  const [drawer, setDrawer] = useState(open);
  useBreadcrumbs([{ label: "Content", to: "/content" }, { label: "Garden talk in April" }]);
  return (
    <>
      <Welcome model={null} site={null} problem={null} empty={false} />
      <aside id="editor-drawer" hidden={!drawer} />
      <BarSlot place="modes">{modes.length > 1 ? <ModeControl modes={modes} mode={chosen} onChange={setChosen} /> : null}</BarSlot>
      <BarSlot place="state">
        <Holders others={others} />
        <SaveIndicator state={state} savedAt="2027-04-01T10:12:00Z" onRetry={state === "unsaved" ? () => undefined : null} />
      </BarSlot>
      <BarSlot place="action">
        <EntryActions
          drawer={{ open: drawer, label: "All fields", onToggle: () => setDrawer(!drawer) }}
          main={main}
          onMain={() => undefined}
          menu={[
            { id: "check", label: "Check for problems", icon: "alert" },
            { id: "delete", label: "Delete", icon: "trash", danger: true, apart: true },
          ]}
          onMenu={() => undefined}
        />
      </BarSlot>
    </>
  );
}

function InFrame(args: Args) {
  return (
    <StoryRouter path="/">
      <Frame>
        <Page {...args} />
      </Frame>
    </StoryRouter>
  );
}

/**
 * What an entry puts in the bar: Browse, Edit and Translate as one control, who else is editing and whether what is typed is
 * saved, the drawer's button, the "…" menu and the main action.
 */
const meta = {
  title: "Editor/Bar",
  component: InFrame,
  args: { mode: "edit", modes: ["browse", "edit", "translate"], state: "saved", others: [], main: { kind: "publish", label: "Publish…", short: "Publish…", icon: "check" }, open: false },
  parameters: { layout: "fullscreen", fakeHost: libraryHost() },
} satisfies Meta<typeof InFrame>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Publish: Story = {};

/** Everything is published already: a fact, not a button. */
export const NothingToPublish: Story = { args: { main: { kind: "nothing" }, mode: "browse" } };

/** Something stops it from publishing: how much, and the way there. */
export const ToFix: Story = { args: { main: { kind: "fix", count: 2 }, open: true } };

/** Fields with two texts to choose between: how many, and the way to the first. */
export const ToDecide: Story = { args: { main: { kind: "decide", count: 2 } } };

/** What is typed didn't arrive. */
export const NotSaved: Story = { args: { state: "unsaved", main: { kind: "publish", label: "Publish…", short: "Publish…", icon: "check", disabled: true } } };

/** In a changeset, with a colleague and an agent in the same entry. */
export const WithOthers: Story = {
  args: { others: [{ key: "nora", name: "Nora Vik", agent: false }, { key: "claude", name: "Claude, for Kari", agent: true }], main: { kind: "publish", label: "Publish changeset…", short: "Publish…", icon: "check" } },
  parameters: { workingIn: changesets.april },
};

/** On a phone: one line, with the modes as one button and the rest in the "…" menu. */
export const Phone: Story = { globals: { viewport: { value: "mobile2", isRotated: false } } };

/** A phone's one button for the modes: lit while the person edits, or translates. */
export const OneModeButton: Story = {
  render: () => (
    <div className="bar" data-size="phone">
      {(["browse", "edit", "translate"] as const).map((mode) => (
        <ModeToggle key={mode} modes={["browse", "edit", "translate"]} mode={mode} onChange={() => undefined} />
      ))}
    </div>
  ),
};
