import type { Meta, StoryObj } from "@storybook/react-vite";
import { useMemo, useState } from "react";
import { problem, type Handler } from "../../../testing/fakeHost.js";
import { SAMPLE_ID, ScratchForm, formHost, type Scratch } from "../../../testing/editorStory.js";
import { ago, changesetRecords, changesets, ids, inHours } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { usePreviewTemplate } from "../../app.js";
import { PreviewChannel, previewOrigin } from "./link.js";
import { PreviewPane } from "./PreviewPane.js";

const BASE = "/api/authoring/v1";

const scratch: Scratch = {
  fields: [{ key: "title", kind: "text", label: "Title", required: true }],
  values: { title: "Garden talk in April" },
  types: [{ key: "eventPage", kind: "page", name: "Event", label: "Event", route: { pattern: "{slug}" }, fields: [] }],
};

const previewHost: Handler = (call) => {
  const path = new URL(call.path, "https://cms.example.com").pathname;
  if (path === `${BASE}/preview-tokens`)
    return {
      status: 201,
      body: {
        token: { id: "t1", kind: "preview", name: "Preview", display: "arp_abc…", user: null, client: null, agent: false, scopes: [], roles: [], site: "main", createdAt: ago(1), expiresAt: inHours(0.25), lastUsedAt: null, revokedAt: null },
        secret: "arp_storybookpreviewtoken",
      },
    };
  if (path === `${BASE}/entries/${SAMPLE_ID}/references`)
    return {
      status: 200,
      body: {
        items: [
          {
            from: { id: ids.gardenTalk, type: "eventPage", sys: { title: "Garden talk in April", url: "/garden-talk-in-april" } },
            to: { id: SAMPLE_ID, type: "sample", sys: { title: "Ingrid Berg", url: null } },
            locale: "en",
            path: "speaker",
            kind: "ref",
            required: false,
            published: true,
            draft: false,
          },
        ],
        next: null,
      },
    };
  return undefined;
};

/** A changeset published while the form is in it: the host refuses its preview token. */
const closedScratch: Scratch = { ...scratch, changeset: changesets.april };

const closedHost: Handler = (call) => {
  const path = new URL(call.path, "https://cms.example.com").pathname;
  if (path === `${BASE}/preview-tokens`) return problem(409, "conflict", "changesetNotOpen", "The changeset isn't open for this.", "Work in an open changeset or the shared draft.");
  if (path === `${BASE}/changesets/${changesets.april}`) return { status: 200, body: changesetRecords[changesets.april]! };
  return undefined;
};

function Pane({ routed, closed = false }: { routed: boolean; closed?: boolean }) {
  const template = usePreviewTemplate("main") ?? "";
  const origin = previewOrigin(template);
  const channel = useMemo(() => (origin ? new PreviewChannel(origin) : null), [origin]);
  const [view, setView] = useState<HTMLElement | null>(null);
  return (
    <StoryRouter path="/entries/sample">
      <ScratchForm scratch={closed ? closedScratch : scratch}>
        {({ model, target }) =>
          channel ? (
            <div className="editor-canvas story-canvas">
              {/* The bar's place for the view menu. */}
              <div className="bar" ref={setView} />
              <PreviewPane channel={channel} template={template} site="main" target={target} model={model} routed={routed} url={routed ? "/garden-talk-in-april" : null} title="Garden talk in April" onFocus={() => undefined} onFields={() => undefined} viewSlot={view} />
            </div>
          ) : null
        }
      </ScratchForm>
    </StoryRouter>
  );
}

// Covers: ViewMenu.tsx, NoEntryHere.tsx (Pages/Page by its address shows it in the bar)

/**
 * The page on the stage: the site in a frame through a preview token for the form's layer, at the stage's own width where
 * that is a desktop's, else drawn at a real device width (Desktop 1280, Tablet 768, Phone 390) and scaled to fit. The bar's
 * button has the width, Reload, open in a new tab, and for an entry without a page of its own, the pages
 * that use it. The frame here is a static sample page, which never answers: the stage says it is opening.
 */
const meta = {
  title: "Editor/Preview pane",
  component: Pane,
  args: { routed: true },
  parameters: { fakeHost: formHost(scratch, previewHost), previewSite: true },
} satisfies Meta<typeof Pane>;

export default meta;
type Story = StoryObj<typeof meta>;

/** An event page. */
export const Page: Story = {};

/** An author (no page of its own), shown on the one page that uses it. */
export const ThroughAPageThatUsesIt: Story = { args: { routed: false } };

/**
 * The changeset the form is in was published meanwhile, so the host makes no preview for it: the pane says so, with
 * the way back to the shared draft.
 */
export const ChangesetClosed: Story = {
  args: { closed: true },
  parameters: { fakeHost: formHost(closedScratch, closedHost), workingIn: changesets.april },
};
