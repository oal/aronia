import type { Meta, StoryObj } from "@storybook/react-vite";
import { problem } from "../../testing/fakeHost.js";
import { ScratchForm, formHost, type Scratch } from "../../testing/editorStory.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { sharedAuthorHost, sharedAuthorId } from "../../testing/fixtures.js";
import type { LeaseState } from "./lease.js";
import { CarriedNotice, FormNotices, OtherEntryNote, StripNotices } from "./EditorNotices.js";

const scratch: Scratch = { fields: [{ key: "title", kind: "text", label: "Title", required: true }], values: { title: "Garden talk in April" } };

const held: LeaseState = {
  status: "other",
  holder: { actor: { kind: "user", id: "kari@example.com", client: null }, name: "Kari Nilsen", locale: "en", layer: null, field: null, since: "2026-11-30T08:00:00Z", expiresAt: "2026-11-30T08:02:00Z" },
};

function Notices({ which }: { which: "held" | "shared" | "outside" | "none" | "noPreview" | "other" | "offline" | "carried" | "carriedUnsaved" | "carriedNotAllowed" | "carriedLeased" | "live" }) {
  return (
    <StoryRouter path="/entries/sample">
      <ScratchForm scratch={scratch}>
        {({ session, model, type }) =>
          which === "other" ? (
            <OtherEntryNote region={{ entry: sharedAuthorId, locale: "en", path: "name" }} changeset={null} onEdit={() => undefined} onClose={() => undefined} />
          ) : which === "offline" ? (
            <StripNotices lease={{ status: "mine", holder: null }} onTakeOver={() => undefined} session={session} saving={{ offline: true, unsaved: true }} model={model} type={type} from={null} onDismissFrom={() => undefined} />
          ) : which === "live" ? (
            <CarriedNotice from={{ id: "c1", title: "Garden talk in April", by: "live" }} fresh={false} saved onSite="https://www.example.com/garden-talk" onClose={() => undefined} />
          ) : which.startsWith("carried") ? (
            <CarriedNotice from={{ id: "c1", title: "Spring campaign", by: "published" }} fresh saved={which === "carried"} waits={which === "carriedNotAllowed" ? { for: "right" } : which === "carriedLeased" ? { for: "lease", name: "Kari Nilsen" } : null} onClose={() => undefined} />
          ) : which === "held" ? (
            <StripNotices lease={held} onTakeOver={() => undefined} session={session} saving={{ offline: false, unsaved: false }} model={model} type={type} from={null} onDismissFrom={() => undefined} />
          ) : (
            <FormNotices reads={which === "shared" || which === "outside" || which === "none" ? which : null} noPreviewOn={which === "noPreview" ? "main" : null} />
          )
        }
      </ScratchForm>
    </StoryRouter>
  );
}

/** What the person must know about the open entry: over the bar what is so now, at the top of the form what is always so. */
const meta = { title: "Editor/Notices", component: Notices, args: { which: "held" }, parameters: { fakeHost: formHost(scratch) } } satisfies Meta<typeof Notices>;

export default meta;
type Story = StoryObj<typeof meta>;

export const HeldBySomeoneElse: Story = {};
/** A region of another entry was pressed on the page: whose it is, and the way to edit it there. */
export const AnotherEntry: Story = { args: { which: "other" }, parameters: { fakeHost: sharedAuthorHost() } };
/** The same for a person who may not open that entry. */
export const AnotherEntryClosed: Story = { args: { which: "other" }, parameters: { fakeHost: formHost(scratch, () => problem(404, "not_found", "entry", "There is no such entry.", "Check the id.")) } };
/** There is no connection: why it isn't saved, and that it is tried again. */
export const NoConnection: Story = { args: { which: "offline" } };
/** Its changeset was published while the person had it open with nothing unsaved. */
export const PublishedAndLive: Story = { args: { which: "live" } };
/** The changeset was published while the person typed: their last words are in a new draft. */
export const PublishedMeanwhile: Story = { args: { which: "carried" } };
/** The same before they are saved: they wait for a choice, or for the connection. */
export const PublishedMeanwhileUnsaved: Story = { args: { which: "carriedUnsaved" } };
/** The person may not write the shared draft, or someone else has it open: what to do with the words. */
export const PublishedMeanwhileNotAllowed: Story = { args: { which: "carriedNotAllowed" } };
export const PublishedMeanwhileLeased: Story = { args: { which: "carriedLeased" } };
export const SharedAcrossSites: Story = { args: { which: "shared" } };
export const OutsideLimits: Story = { args: { which: "outside" } };
export const ReadOnly: Story = { args: { which: "none" } };
export const NoPreview: Story = { args: { which: "noPreview" } };
