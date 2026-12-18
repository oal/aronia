// Covers: PageSessions.tsx (its states are the bar's stories; the field it opens over the page has its own, FieldSurface.stories.tsx)
import type { Meta, StoryObj } from "@storybook/react-vite";
import type { Handler } from "../../../testing/fakeHost.js";
import { changesetHost, changesets, editorHost, ids } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { FullScreenPreviewPage } from "./FullScreenPreview.js";
import { AssistantProvider } from "../../assistant/AssistantProvider.js";
import { assistantConfig, assistantHost, conversations } from "../../../testing/assistantFixtures.js";
import type { FullScreenSearch } from "../../editor/preview/fullScreen.js";

/** The library's host, with the Query API resolving the event's page in the preview token's stack. */
function fullScreenHost(changeset: string | null): Handler {
  const editor = editorHost(changeset ? { changeset } : {});
  const review = changeset ? changesetHost(changeset) : null;
  return (call) => {
    const path = new URL(call.path, "https://cms.example.com").pathname;
    if (path === "/api/query/v1/sites/main/resolve")
      return { status: 200, body: { kind: "entry", entry: { id: ids.gardenTalk, type: "eventPage", locale: "en", sys: {}, fields: {} }, route: { site: "main", locale: "en", path: "/garden-talk-in-april" }, breadcrumbs: [], meta: { cacheTags: [] } } };
    return review?.(call) ?? editor(call);
  };
}

function Page({ search, assistant = false }: { search: FullScreenSearch; assistant?: boolean }) {
  return (
    <StoryRouter path="/preview">
      {assistant ? (
        <AssistantProvider initial={{ open: true, conversation: conversations["pointed"]! }}>
          <FullScreenPreviewPage search={search} />
        </AssistantProvider>
      ) : (
        <FullScreenPreviewPage search={search} />
      )}
    </StoryRouter>
  );
}

/** The full screen's host with the assistant on for Ola (M22-C). */
function withAssistant(host: Handler): Handler {
  const assistant = assistantHost();
  return (call) => {
    const path = new URL(call.path, "https://cms.example.com").pathname;
    if (path === "/api/authoring/v1/assistant" || path === "/api/authoring/v1/access") return assistant(call);
    return host(call);
  };
}

/**
 * The full-screen preview (M22-A): the site at the whole window, the admin reduced to the bar along the bottom edge.
 * The frame here is a static sample page.
 */
const meta = {
  title: "Preview/Full screen",
  component: Page,
  args: { search: { site: "main", layer: "shared", path: "/garden-talk-in-april", locale: "en" } },
  parameters: { layout: "fullscreen", fakeHost: fullScreenHost(null), previewSite: true },
} satisfies Meta<typeof Page>;

export default meta;
type Story = StoryObj<typeof meta>;

/** The event's page with the shared drafts. */
export const SharedDrafts: Story = {};

/** Opened from a changeset's page: its drafts, its name on the bar. */
export const InAChangeset: Story = {
  args: { search: { site: "main", layer: changesets.april, path: "/garden-talk-in-april", locale: "en", from: `/changesets/${changesets.april}` } },
  parameters: { fakeHost: fullScreenHost(changesets.april) },
};

/** An address without a site: nothing to preview, with the way home. */
export const NoSite: Story = { args: { search: {} } };

/** A page of a site without a preview address here (the events site): the page says so, and what to set. */
export const SiteWithoutPreview: Story = {
  args: { search: { site: "events", layer: "shared", path: "/garden-party", locale: "en" } },
  parameters: { fakeHost: editorHost({ site: "events" }) },
};

/** With the assistant (M22-C): its window over the site's corner, its button on the bar before Exit. */
export const WithTheAssistant: Story = {
  args: { assistant: true, search: { site: "main", layer: changesets.april, path: "/garden-talk-in-april", locale: "en" } },
  parameters: { fakeHost: withAssistant(fullScreenHost(changesets.april)), assistant: assistantConfig },
};
