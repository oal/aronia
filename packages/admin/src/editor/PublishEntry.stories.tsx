import type { Meta, StoryObj } from "@storybook/react-vite";
import { useMemo, useState } from "react";
import { expect, fireEvent, userEvent, waitFor, within } from "storybook/test";
import type { Answer, Handler, Json } from "../../testing/fakeHost.js";
import { accessOf } from "../../testing/fakeHost.js";
import { approvers, ago, ids, libraryHost, manifest, people } from "../../testing/fixtures.js";
import { matchedHost, matchedIds, matchedManifest, matchedWorld } from "../../testing/matchedFixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { useI18n } from "../i18n/i18n.js";
import { readForm } from "../model/form.js";
import type { EndScope } from "./endTime/EndTimeFields.js";
import { PublishEntryDialog } from "./PublishEntry.js";

const BASE = "/api/authoring/v1";
const CHANGESET = "0195f3b0-1a2b-7c3d-8e4f-00000000c0a1";
const PICTURE = "0195f3b0-0000-7000-8000-0000000000a3";
const INGRID = "0195f3b0-0000-7000-8000-0000000000a2";

type Row = { id: string; type: string; title: string; status: string; minutes: number; by: Json; mine: boolean };
const rows: Row[] = [
  { id: ids.gardenTalk, type: "eventPage", title: "Garden talk in April", status: "changed", minutes: 5, by: people.ola, mine: true },
  { id: ids.hours, type: "landingPage", title: "Opening hours", status: "changed", minutes: 40, by: people.ola, mine: true },
  { id: INGRID, type: "author", title: "Ingrid Berg", status: "unpublished", minutes: 60 * 20, by: people.ola, mine: true },
  { id: PICTURE, type: "image", title: "Seed trays on a bench", status: "unpublished", minutes: 4, by: people.ola, mine: true },
  { id: ids.about, type: "landingPage", title: "About us", status: "changed", minutes: 18, by: people.nora, mine: false },
  { id: ids.volunteer, type: "landingPage", title: "Volunteer with us", status: "unpublished", minutes: 60 * 3, by: people.claude, mine: false },
];
const changed: { [entry: string]: string[] } = { [ids.gardenTalk]: ["summary", "starts"], [ids.hours]: ["title"], [INGRID]: ["name"], [ids.about]: ["title"], [ids.volunteer]: ["title"] };

const operations = ["access.mine", "schema.get", "sites.list", "entries.find", "entries.get", "entries.update", "entries.publish", "drafts.list", "changesets.list", "changesets.get", "changesets.create", "changesets.addEntry", "changesets.requestReview", "entries.approvers", "changesets.schedule", "changesets.publish", "changesets.abandon"];

const refusal = (reason: string, title: string, detail: string, errors: Json = []): Answer => ({ status: reason === "approvalRequired" ? 403 : 422, body: { type: "about:blank", title, status: 422, code: "refused", reason, detail, hint: null, errors } });

interface Options {
  /** The opened entry's dry run. */
  opened?: "approval" | "nothing" | "refused" | "needs" | "section";
  /** What it refers to that isn't on the site: the person's own new picture, or someone else's page too. */
  lacks?: readonly string[];
  /** It comes off the site again at a time. */
  ends?: boolean;
  /** A page under it stays on the site after any end time. */
  below?: boolean;
  /** Someone holds an edit lease on it. */
  leased?: boolean;
  /** Nobody can approve it. */
  nobody?: boolean;
  /** Moving the second entry fails. */
  fails?: boolean;
}

/** The library with unpublished edits by Ola and by others, and a changeset that takes what is ticked. */
function publishHost({ opened, ends, below, lacks = [], leased, fails, nobody }: Options = {}): Handler {
  const library = libraryHost();
  let title = "";
  const view = (): Json => ({ id: CHANGESET, title, description: null, kind: "named", state: "open", owner: people.ola, publishAt: null, version: 1, contentHash: "sha256:1", createdAt: ago(0), updatedAt: ago(0), publishedAt: null, failure: null, conflicts: 0, authors: [], entries: [], warnings: [] });
  return (call) => {
    const url = new URL(call.path, "https://library.example.com");
    const path = url.pathname.slice(BASE.length);
    if (path === "/access") return { status: 200, body: accessOf({ operations }) };
    if (path === "/entries" && call.method === "GET") {
      const status = url.searchParams.get("status") === "draft" ? "unpublished" : "changed";
      const items = rows
        .filter((r) => r.status === status && (url.searchParams.get("editedBy") !== "me" || r.mine))
        .map((r): Json => ({ id: r.id, type: r.type, locale: "en", title: r.title, status: r.status, site: "main", url: null, locales: ["en"], parent: null, updatedAt: ago(r.minutes), lastEdit: { at: ago(r.minutes), by: r.by }, leases: [], hasDraftChanges: true }));
      return { status: 200, body: { items, next: null } };
    }
    if (path === "/entries/approvers") return { status: 200, body: { approvers: nobody ? { names: [], count: 0, you: false } : { ...approvers, you: opened !== "approval" } } };
    const entry = /^\/entries\/([^/]+)\/publish$/.exec(path)?.[1];
    if (entry !== undefined) {
      const first = entry === ids.gardenTalk;
      if (first && opened === "approval") return refusal("approvalRequired", "Approval required", "Publishing on this site needs an approved changeset.");
      if (first && opened === "refused")
        return refusal("validationFailed", "The entry can't be published", "One field needs a value.", [{ pointer: "/fields/place", code: "required", message: "Place is required.", entry, locale: "en" }]);
      if (first && opened === "needs")
        return refusal("requiredRefNotLive", "The entry can't be published", "Its speaker isn't live.", [{ pointer: "/fields/speaker", code: "requiredRefNotLive", message: "The speaker isn't live in 'en'.", target: INGRID, locale: "en" }]);
      if (first && opened === "section")
        return refusal("parentNotLive", "The entry can't be published", "Its parent isn't live.", [{ pointer: "/sys/parent", code: "parentNotLive", message: "The parent isn't live in 'nb'.", target: ids.news, locale: "nb" }]);
      if (entry === ids.volunteer) return refusal("requiredMissing", "The entry can't be published", "One field needs a value.", [{ pointer: "/fields/title", code: "requiredMissing", message: "Title is required to publish.", entry, locale: "en" }]);
      const until = (call.body as { publishUntil?: string }).publishUntil;
      if (first && until && below) return refusal("liveChildren", "The page still has live children", "A page is under it.", [{ pointer: "/children/0", code: "liveChildren", message: "It is live.", target: ids.hours, locale: "en" }]);
      const nothing = first && opened === "nothing";
      return {
        status: 200,
        headers: { "aronia-confirm-token": "ct_1" },
        body: {
          entry: first && ends ? { id: entry, type: "eventPage", locale: "en", sys: { publishUntil: "2027-04-25T16:00:00Z", publishUntilEntry: "2027-05-01T16:00:00Z", publishUntilLocale: "2027-04-25T16:00:00Z" }, fields: {} } : first && until ? { id: entry, type: "eventPage", locale: "en", sys: { publishUntil: until, publishUntilEntry: until, publishUntilLocale: null }, fields: {} } : null,
          changes: nothing ? [] : (changed[entry] ?? []).map((at) => ({ path: at, before: null, after: "New" })),
          warnings: nothing ? [{ code: "nothingToPublish", path: null, message: "Nothing to publish.", count: null, entries: null }] : first ? lacks.map((target): Json => ({ code: "refNotLive", path: target === PICTURE ? "/fields/image" : "/fields/related", message: "It won't be live.", entry, target, locales: ["en"], count: null, entries: null })) : [],
          published: { version: "v2", number: 2, locales: ["en"], parts: [{ locale: "en", version: "v2", number: 2 }], routes: first ? [{ site: "main", locale: "en", path: "/garden-talk-in-april" }] : [] },
        },
      };
    }
    if (path === `/entries/${ids.news}/drafts`) return { status: 200, body: { entry: ids.news, items: [{ changeset: { id: CHANGESET, title: "Norwegian news", kind: "named", state: "open", owner: people.nora }, locale: "nb", revision: 4, changedFields: ["title"], conflicts: 0, updatedBy: people.nora, updatedAt: ago(90) }], changes: [] } };
    if (path === `/entries/${ids.volunteer}/drafts`) return { status: 200, body: { entry: ids.volunteer, items: [{ changeset: null, locale: "en", revision: 1, changedFields: ["title"], conflicts: 0, updatedBy: people.nora, updatedAt: ago(180) }], changes: [] } };
    if (/^\/entries\/[^/]+\/drafts$/.test(path)) return { status: 200, body: { entry: path.split("/")[2]!, items: [{ changeset: null, locale: "en", revision: 1, changedFields: ["title"], conflicts: 0, updatedBy: people.ola, updatedAt: ago(5) }], changes: [] } };
    if (path === `/entries/${ids.news}`) return { status: 200, body: { id: ids.news, type: "landingPage", locale: "en", sys: { site: "main", title: "News", status: "published", url: null, locales: ["en"], leases: [] }, fields: { title: "News" } } };
    const read = rows.find((r) => path === `/entries/${r.id}`);
    if (read && call.method === "GET")
      return { status: 200, body: { id: read.id, type: read.type, locale: "en", sys: { site: "main", version: null, revision: 1, status: read.status, title: read.title, url: null, locales: ["en"], createdAt: ago(9000), updatedAt: ago(read.minutes), publishedAt: null, firstPublishedAt: null, parent: null, leases: [] }, fields: { title: read.title } } };
    if (path === "/changesets" && call.method === "POST") {
      title = String((call.body as { title: string }).title);
      return { status: 201, body: view() };
    }
    if (path === `/changesets/${CHANGESET}/entries`) {
      const dry = url.searchParams.get("dryRun") === "true";
      const own = (call.body as { entry: string }).entry;
      if (fails && !dry && own !== ids.gardenTalk) return refusal("entriesBusy", "The entries are busy", "Someone else is publishing many entries.");
      const warnings: Json = leased && own === ids.gardenTalk ? [{ code: "leasedBy", path: null, message: "Nora Berg is editing the shared draft (English).", count: null, entries: null }] : [];
      return { status: 200, headers: { "aronia-confirm-token": "ct_2" }, body: { ...(view() as { [key: string]: Json }), warnings } };
    }
    return library(call);
  };
}

const one: EndScope = { locales: ["en"], whole: true, current: "en" };
const several: EndScope = { locales: ["en", "nb"], whole: true, current: "en" };

function PublishPage({ end = one }: { end?: EndScope | null }) {
  const [open, setOpen] = useState(true);
  const { lang } = useI18n();
  const model = useMemo(() => readForm(manifest as Parameters<typeof readForm>[0], lang), [lang]);
  return (
    <StoryRouter path={`/entries/${ids.gardenTalk}`}>
      <PublishEntryDialog isOpen={open} onOpenChange={setOpen} target={{ entry: ids.gardenTalk }} site="main" model={model} type={model.types.get("eventPage")!} title="Garden talk in April" end={end} onReleased={() => undefined} />
    </StoryRouter>
  );
}

const dialog = () => within(document.body);
async function press(testId: string) {
  const button = await dialog().findByTestId<HTMLButtonElement>(testId);
  await waitFor(() => expect(button.disabled).toBe(false));
  await userEvent.click(button);
}
async function tick(entry: string, state = "ready") {
  const row = await waitFor(() => {
    const found = dialog().getAllByTestId("publish-row").find((r) => r.dataset["entry"] === entry);
    if (!found) throw new Error("It isn't listed yet.");
    return found;
  });
  await userEvent.click(within(row).getByRole("checkbox"));
  await waitFor(() => expect(row.dataset["state"]).toBe(state));
}

async function pictureTicked(on: boolean) {
  await waitFor(() => expect(dialog().getByRole<HTMLInputElement>("checkbox", { name: "Seed trays on a bench" }).checked).toBe(on));
}

/**
 * Publishing from the entry editor: the opened entry ticked, the person's other unpublished edits and others' under it,
 * and for each ticked one what publishing them together does or why it can't go. They are scheduled and sent for approval
 * through a changeset.
 */
const meta = {
  title: "Editor/Publish",
  component: PublishPage,
  parameters: { fakeHost: publishHost() },
} satisfies Meta<typeof PublishPage>;

export default meta;
type Story = StoryObj<typeof meta>;

export const OnePage: Story = {};

export const Several: Story = {
  play: async () => {
    await tick(ids.hours);
    await tick(INGRID);
  },
};

/** Ticks the end time and gives it a day far enough ahead to stay the same. */
async function endAt(date = "2031-05-01") {
  const fields = await dialog().findByTestId("end-fields");
  await userEvent.click(within(fields).getAllByRole("checkbox")[0]!);
  fireEvent.change(await dialog().findByTestId("end-date"), { target: { value: date } });
  fireEvent.change(dialog().getByTestId("end-time"), { target: { value: "09:00" } });
}

/** Taken off the site at a time, chosen as it is published. */
export const TakenOffLater: Story = { play: () => endAt() };

/** In several languages: all of them at first, or the ones that are ticked. */
export const TakenOffInOneLanguage: Story = {
  args: { end: several },
  play: async () => {
    await endAt();
    await userEvent.click(within(await dialog().findByTestId("end-languages")).getAllByRole("checkbox")[0]!);
  },
};

/** What is in the way is named, with what to do. */
export const EndTimeRefused: Story = { parameters: { fakeHost: publishHost({ below: true }) }, play: async () => (await endAt(), void (await dialog().findByTestId("end-refused"))) };

/** Both times, in one time zone. */
export const BothTimes: Story = {
  args: { end: several },
  play: async () => {
    await press("publish-schedule");
    fireEvent.change(await dialog().findByTestId("schedule-date"), { target: { value: "2031-04-01" } });
    await endAt();
  },
};

/** It has end times, which the publish keeps. */
export const EndTime: Story = { parameters: { fakeHost: publishHost({ ends: true }) } };

export const NothingToPublish: Story = { parameters: { fakeHost: publishHost({ opened: "nothing" }) } };

/** A problem, linked to its field. */
export const Refused: Story = { parameters: { fakeHost: publishHost({ opened: "refused" }) } };

/** One of several has a problem: it stops the rest until it is unticked. */
export const OneStopsTheRest: Story = {
  play: async () => {
    await tick(ids.hours);
    await tick(ids.volunteer, "stopped");
  },
};

/** Its section isn't live in one language, and what would put it there is in a changeset: nothing to tick. */
export const NeedsWhatIsInAChangeset: Story = { parameters: { fakeHost: publishHost({ opened: "section" }) } };

/** It needs an author who isn't on the site: offered by name. */
export const NeedsAnother: Story = { parameters: { fakeHost: publishHost({ opened: "needs" }) } };

/** The picture the person uploaded for it goes out with it. */
export const WithItsPicture: Story = { parameters: { fakeHost: publishHost({ lacks: [PICTURE] }) }, play: () => pictureTicked(true) };

/** The picture left out: what will be missing is said before the button. */
export const WithoutItsPicture: Story = {
  parameters: { fakeHost: publishHost({ lacks: [PICTURE] }) },
  play: async () => {
    await pictureTicked(true);
    await userEvent.click(dialog().getByRole("checkbox", { name: "Seed trays on a bench" }));
    await dialog().findByTestId("not-live");
    await pictureTicked(false);
  },
};

/** What isn't media, or is someone else's, is named with what to do. */
export const RefersToOthers: Story = { parameters: { fakeHost: publishHost({ lacks: [ids.volunteer, ids.about] }) } };

/** Both ticked, they go out together. */
export const TickedBoth: Story = { parameters: { fakeHost: publishHost({ opened: "needs" }) }, play: () => press("publish-tick-with") };

/** Nobody can approve it: said before they ask. */
export const NobodyApproves: Story = { parameters: { fakeHost: publishHost({ opened: "approval", nobody: true }) } };

/** Where the person may not publish directly, asking for approval is the main action. */
export const NeedsApproval: Story = { parameters: { fakeHost: publishHost({ opened: "approval" }) } };

export const AskForApproval: Story = { play: () => press("publish-ask") };

export const Schedule: Story = {
  play: async () => {
    await tick(ids.hours);
    await press("publish-schedule");
  },
};

/** Someone else is editing what would move. */
export const Leased: Story = {
  parameters: { fakeHost: publishHost({ leased: true }) },
  play: async () => {
    await tick(ids.hours);
    await press("publish-ask");
    await press("publish-request-confirm");
  },
};

/** A step failed: what was made stays, and trying again goes on from there. */
export const StoppedHalfway: Story = {
  parameters: { fakeHost: publishHost({ fails: true }) },
  play: async () => {
    await tick(ids.hours);
    await press("publish-ask");
    await press("publish-request-confirm");
  },
};

function MatchedPublishPage() {
  const { lang } = useI18n();
  const model = useMemo(() => readForm(matchedManifest as Parameters<typeof readForm>[0], lang), [lang]);
  return (
    <StoryRouter path={`/entries/${matchedIds.checklist}`}>
      <PublishEntryDialog
        isOpen
        onOpenChange={() => undefined}
        target={{ entry: matchedIds.checklist }}
        site="main"
        model={model}
        type={model.types.get("checklist")!}
        title="Packing list"
        locales={["en", "nb"]}
        language="en"
        onReleased={() => undefined}
      />
    </StoryRouter>
  );
}

/** A matched list's publish: English is ready and ticked, Norwegian is left out and named. */
export const MatchedLanguageLeftOut: Story = {
  render: () => <MatchedPublishPage />,
  parameters: { fakeHost: matchedHost(matchedWorld({ missing: ["nb"] })) },
};
