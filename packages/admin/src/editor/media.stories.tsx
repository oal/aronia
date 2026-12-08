import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import type { Handler, Json } from "../../testing/fakeHost.js";
import { SAMPLE_ID, ScratchForm, formHost, type Scratch } from "../../testing/editorStory.js";
import { ids } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import type { FocalPoint } from "../model/assets.js";
import { FocalPointPicker } from "./FocalPoint.js";
import { WhereUsedPanel } from "./WhereUsed.js";

const BASE = "/api/authoring/v1";

/** A drawn picture of apple trees in bloom (an image the story needs no file for). */
const picture =
  "data:image/svg+xml;utf8," +
  encodeURIComponent(
    '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 640 400"><rect width="640" height="250" fill="#cfe6f2"/><rect y="250" width="640" height="150" fill="#8fbf98"/>' +
      '<g fill="#6d5443"><rect x="128" y="200" width="14" height="80"/><rect x="318" y="190" width="16" height="90"/><rect x="500" y="210" width="12" height="70"/></g>' +
      '<g fill="#f2c9d0"><circle cx="135" cy="170" r="70"/><circle cx="326" cy="150" r="84"/><circle cx="506" cy="185" r="56"/></g></svg>',
  );

function Focal({ readOnly }: { readOnly: boolean }) {
  const [point, setPoint] = useState<FocalPoint | null>({ x: 0.51, y: 0.38 });
  return (
    <div className="story-form">
      <FocalPointPicker src={picture} alt="Apple trees in bloom" value={point} readOnly={readOnly} onChange={setPoint} onCommit={() => undefined} />
    </div>
  );
}

const scratch: Scratch = { fields: [{ key: "alt", kind: "text", label: "Alt text" }], values: { alt: "Apple trees in bloom" }, types: [{ key: "eventPage", kind: "page", name: "Event", label: "Event", route: { pattern: "{slug}" }, fields: [] }, { key: "landingPage", kind: "page", name: "Landing page", label: "Landing page", route: { pattern: "{slug}" }, fields: [] }] };

const use = (id: string, type: string, title: string, url: string, path: string, status: "published" | "changed"): Json => ({
  from: { id, type, sys: { title, url } },
  to: { id: SAMPLE_ID, type: "sample", sys: { title: "Apple trees in bloom", url: null } },
  locale: "en",
  path,
  kind: "asset",
  required: false,
  published: status === "published",
  draft: status === "changed",
  summary: { id, type, locale: "en", title, status, site: "main", url, locales: ["en", "nb"] },
});

const usesHost: Handler = (call) => {
  const path = new URL(call.path, "https://cms.example.com").pathname;
  if (path === `${BASE}/entries/${SAMPLE_ID}/references`)
    return {
      status: 200,
      body: {
        items: [use(ids.gardenTalk, "eventPage", "Garden talk in April", "/garden-talk-in-april", "image", "published"), use(ids.home, "landingPage", "Home", "/", "sections[k:h1].image", "changed")],
        next: null,
      },
    };
  return undefined;
};

function Uses() {
  return (
    <StoryRouter path="/assets">
      <div className="story-inspector story-pad">
        <ScratchForm scratch={scratch}>{({ model, target }) => <WhereUsedPanel target={target} model={model} />}</ScratchForm>
      </div>
    </StoryRouter>
  );
}

/**
 * An image's focal point (drag the point, or nudge it with the arrow keys; crops keep it in view) and where an entry is
 * used (entries.whereUsed: the pages and entries that point at it, in the form's layer), as the media library and the
 * editor's Details show them.
 */
const meta = {
  title: "Editor/Media",
  component: Focal,
  args: { readOnly: false },
  parameters: { fakeHost: formHost(scratch, usesHost) },
} satisfies Meta<typeof Focal>;

export default meta;
type Story = StoryObj<typeof meta>;

export const FocalPointStory: Story = { name: "Focal point" };

export const FocalPointReadOnly: Story = { name: "Focal point, read-only", args: { readOnly: true } };

export const WhereUsed: Story = { render: () => <Uses /> };
