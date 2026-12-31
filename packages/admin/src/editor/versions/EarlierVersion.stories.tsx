import type { Meta, StoryObj } from "@storybook/react-vite";
import { useEffect, useState } from "react";
import type { Handler, Json } from "../../../testing/fakeHost.js";
import { SAMPLE_ID, ScratchForm, formHost, type Scratch } from "../../../testing/editorStory.js";
import { ago, people } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { useCompactBar } from "../../components/frame.js";
import { Frame } from "../../components/Shell.js";
import type { FormModel, TypeDef } from "../../model/form.js";
import type { EditorSession, EditorTarget } from "../session.js";
import { EarlierVersion } from "./EarlierVersion.js";
import { useEarlier } from "./useEarlier.js";
import type { Version } from "./versionPage.js";
import { atOnce } from "../../../testing/editorStory.js";

const scratch: Scratch = {
  fields: [
    { key: "title", kind: "text", label: "Title", required: true },
    { key: "summary", kind: "text", label: "Summary", multiLine: true, nullable: true },
  ],
  values: { title: "Garden talk in April", summary: "Bring your questions about spring planting: our gardener answers them over coffee." },
};

const saved: Version = {
  id: "0195f3b0-0000-7000-8000-0000000007c3", number: 8, locale: null, kind: "checkpoint", reason: "manual", note: "Before the new summary", changeset: null,
  actor: people.nora as unknown as Version["actor"], createdAt: ago(60 * 26), parents: [], current: false,
};

const host = (changes: Json[]): Handler => (call) =>
  new URL(call.path, "https://cms.example.com").pathname === `/api/authoring/v1/entries/${SAMPLE_ID}/versions/${saved.id}/restore`
    ? { status: 200, headers: { "aronia-confirm-token": "ct" }, body: { changes, unchanged: changes.length === 0, sideEffects: [], warnings: [] } }
    : undefined;

function Shown({ target, session, model, type, may }: { target: EditorTarget; session: EditorSession; model: FormModel; type: TypeDef; may: boolean }) {
  const title = "Garden talk in April";
  const earlier = useEarlier({ session, target, type, model, title, mayBringBack: may, withWhole: atOnce });
  const [stage, setStage] = useState<HTMLElement | null>(null);
  const [strip, setStrip] = useState<HTMLElement | null>(null);
  const compact = useCompactBar() !== null;
  const { choose } = earlier;
  useEffect(() => choose(saved, [saved]), []);
  return (
    <>
      <div className="editor-cover" ref={setStage} />
      <div ref={setStrip} />
      <aside id="editor-drawer" hidden />
      {earlier.version !== null && stage !== null && strip !== null ? (
        <EarlierVersion earlier={{ ...earlier, version: earlier.version }} target={target} type={type} model={model} title={title} site={null} paned={false} stage={stage} strip={strip} drawer={{ open: false, label: "History", onToggle: () => undefined }} compact={compact} />
      ) : null}
    </>
  );
}

function OnStage({ may }: { may: boolean }) {
  return (
    <StoryRouter path="/entries/sample">
      <Frame>
        <ScratchForm scratch={scratch}>{(form) => <Shown {...form} may={may} />}</ScratchForm>
      </Frame>
    </StoryRouter>
  );
}

const summary: Json = { path: "summary", before: scratch.values["summary"] ?? null, after: "Bring your questions about spring planting." };

/**
 * An earlier version on the stage: which one it is, what bringing it back changes in the draft, Bring back, and the way back to
 * the draft. A saved draft has no page, so its differences show as text.
 */
const meta = {
  title: "Editor/Earlier version",
  component: OnStage,
  args: { may: true },
  parameters: { layout: "fullscreen", fakeHost: formHost(scratch, host([summary])) },
} satisfies Meta<typeof OnStage>;

export default meta;
type Story = StoryObj<typeof meta>;

export const SavedDraft: Story = {};

export const SameAsTheDraft: Story = { parameters: { fakeHost: formHost(scratch, host([])) } };
