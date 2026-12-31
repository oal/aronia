// Covers: EditsGo.tsx
import type { Meta, StoryObj } from "@storybook/react-vite";
import { useEffect, useState } from "react";
import { expect, within } from "storybook/test";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import type { Handler, Json } from "../../../testing/fakeHost.js";
import { changesetHost, changesets, changesetView, ids, inHours } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { TakeOutDialog } from "./TakeOutDialog.js";

type View = AuthoringResult<"changesets.get">;

const nothing = () => undefined;
const record = (state: string, out = false): { [key: string]: Json } => {
  const view = changesetView(changesets.summer, { state }) as { [key: string]: Json };
  return { ...view, state, publishAt: state === "scheduled" ? inHours(50) : null, warnings: [], entries: (view["entries"] as { id: string }[]).filter((e) => !out || e.id !== ids.gardenTalk) as Json };
};

/** A host on which the three steps run, until one is refused. */
function steps(options: { refuse?: "remove" | "schedule"; hangs?: boolean; due?: boolean; lost?: boolean; both?: boolean } = {}): Handler {
  const base = changesetHost(changesets.summer);
  let now = record("scheduled");
  if (options.due) now = { ...now, publishAt: inHours(0.01) };
  return (call) => {
    const url = new URL(call.path, "https://cms.example.com");
    const dry = url.searchParams.get("dryRun") === "true";
    const at = url.pathname.split(`/changesets/${changesets.summer}`)[1];
    if (url.pathname.endsWith(`/entries/${ids.gardenTalk}`) && call.method === "GET") return { status: 200, body: { id: ids.gardenTalk, type: "eventPage", locale: "en", sys: { title: "Garden talk in April", url: null, status: "changed", parent: null, conflicts: [] }, fields: {} } };
    if (!options.both && url.pathname.endsWith("/drafts")) return { status: 200, body: { entry: ids.gardenTalk, items: [], changes: [] } };
    if (options.both && url.pathname.endsWith("/drafts")) return { status: 200, body: { entry: ids.gardenTalk, items: [{ changeset: null, locale: "en", revision: 12, changedFields: (now["entries"] as { parts: { changedFields: string[] }[] }[]).flatMap((e) => e.parts.flatMap((p) => p.changedFields)).slice(0, 1), conflicts: 0 }], changes: [] } };
    const refused = (reason: string, detail: string) => ({ status: 409, body: { type: "about:blank", title: "Refused", status: 409, code: "refused", reason, detail, hint: null } });
    if (url.pathname.endsWith("/references")) return { status: 200, body: { items: [], next: null } };
    const failed = { status: 503, body: { type: "about:blank", title: "Unavailable", status: 503, code: "unavailable", reason: "unavailable", detail: "The host is restarting.", hint: null } };
    if (at === "" && call.method === "GET") return options.lost && now["state"] !== "scheduled" ? failed : { status: 200, body: now };
    if (at === "/unschedule") {
      if (options.hangs && !dry) return new Promise(() => undefined);
      if (!dry) now = record("open");
      if (options.lost && !dry) return failed;
      return { status: 200, body: now };
    }
    if (at?.endsWith("/remove")) {
      if (options.refuse === "remove") return refused("referenced", "Other drafts in the changeset refer to it.");
      if (!dry) now = record("open", true);
      return { status: 200, body: now };
    }
    if (at === "/schedule" && options.refuse === "schedule") return refused("approvalRequired", "This changeset needs a person's approval before it is published.");
    return base(call);
  };
}

function TakingOut({ start, discard }: { start: boolean; discard: boolean }) {
  const [open, setOpen] = useState(true);
  // As if the person had pressed it.
  useEffect(() => {
    if (!start) return;
    const timer = setInterval(() => {
      const button = document.querySelector<HTMLButtonElement>('[data-testid="take-out-confirm"]:not([disabled])');
      if (button === null) return;
      clearInterval(timer);
      button.click();
    }, 20);
    return () => clearInterval(timer);
  }, [start]);
  useEffect(() => {
    if (!discard) return;
    const timer = setInterval(() => {
      const radio = document.querySelector<HTMLInputElement>('[data-testid="edits-discard"] input');
      if (radio === null) return;
      clearInterval(timer);
      radio.click();
    }, 20);
    return () => clearInterval(timer);
  }, [discard]);
  return (
    <StoryRouter path={`/changesets/${changesets.summer}`}>
      <TakeOutDialog
        view={record("scheduled") as unknown as View}
        entry={open ? { id: ids.gardenTalk, title: "Garden talk in April", type: "event" } : null}
        onClose={() => setOpen(false)}
        onDone={nothing}
        onLeft={nothing}
        onNext={nothing}
        mayRequestReview
      />
    </StoryRouter>
  );
}

/**
 * One entry out of a scheduled changeset: what will happen, the steps as they run, and where they stopped with what can be done
 * from there.
 */
const meta = {
  title: "Changesets/Take out of the schedule",
  component: TakingOut,
  args: { start: false, discard: false },
  parameters: { fakeHost: steps() },
} satisfies Meta<typeof TakingOut>;

export default meta;
type Story = StoryObj<typeof meta>;

const said = (testId: string) => within(document.body).findByTestId(testId);

export const WhatWillHappen: Story = {
  play: async () => {
    await expect((await said("take-out-steps")).children).toHaveLength(3);
  },
};

/** The shared draft changed one of the same fields: both edits are kept, to choose between. */
export const BothChanged: Story = { parameters: { fakeHost: steps({ both: true }) }, play: async () => void (await said("edits-not-as-is")) };

/** The person chose to throw the edits away. */
export const ThrowAway: Story = { args: { discard: true } };

/** It is due in less than the three steps may take. */
export const TooLate: Story = { parameters: { fakeHost: steps({ due: true }) } };

export const Running: Story = { args: { start: true }, parameters: { fakeHost: steps({ hangs: true }) } };

/** The entry couldn't be removed: it is still in the changeset, which is off its schedule. */
export const RemovalRefused: Story = { args: { start: true }, parameters: { fakeHost: steps({ refuse: "remove" }) } };

/** The entry is out, and the rest needs an approval before it can be scheduled. */
export const NeedsApproval: Story = { args: { start: true }, parameters: { fakeHost: steps({ refuse: "schedule" }) } };

/** No answer came to a step, and the changeset can't be read: nothing is said of it. */
export const NotKnown: Story = { args: { start: true }, parameters: { fakeHost: steps({ lost: true }) } };
