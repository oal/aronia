// What isn't saved, copied as text: rich text becomes Markdown, and the leave dialog says when Markdown dropped a link's
// newTab setting.
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import { useEffect, useState, useSyncExternalStore } from "react";
import { afterEach, describe, expect, it } from "vitest";
import { formHost, ScratchForm, type Scratch } from "../testing/editorStory.js";
import { StoryRouter } from "../testing/StoryRouter.js";
import { FakeAdmin, fakeHost, servicesFor, testQueryClient, type Json } from "../testing/fakeHost.js";
import { LeaveDialog } from "../src/editor/leave.js";

const doc = (...content: Json[]): Json => ({ type: "doc", attrs: { schemaVersion: 1 }, content });
const paragraph = (content: Json[]): Json => ({ type: "paragraph", content });
const linkText = (text: string, attrs: Json): Json => ({ type: "text", text, marks: [{ type: "link", attrs }] });
const body = (newTab: boolean): Json =>
  doc(paragraph([linkText("Read", { kind: "external", href: "https://example.com", ...(newTab ? { newTab: true } : {}) })]));

const initial = () => doc(paragraph([{ type: "text", text: "Old" }]));
const makeScratch = (): Scratch => ({ fields: [{ key: "body", kind: "richText", label: "Text" }], values: { body: initial() } });

afterEach(cleanup);

function UnsavedForm({ session, model, type, newTab }: { session: Parameters<typeof LeaveDialog>[0] extends never ? never : import("../src/editor/session.js").EditorSession; model: import("../src/model/form.js").FormModel; type: import("../src/model/form.js").TypeDef; newTab: boolean }) {
  const [open, setOpen] = useState(true);
  const [, setChanged] = useState(0);
  useSyncExternalStore(session.subscribe, session.getVersion, session.getVersion);
  useEffect(() => {
    session.set("body", body(newTab));
    setChanged(1);
  }, [newTab, session]);
  return <LeaveDialog isOpen={open} kind="leave" forms={[{ session, model, type }]} onKeep={() => setOpen(false)} onDiscard={() => setOpen(false)} />;
}

function Unsaved({ newTab }: { newTab: boolean }) {
  const [scratch] = useState(makeScratch);
  return (
    <StoryRouter path="/entries/sample">
      <ScratchForm scratch={scratch}>
        {({ session, model, type }) => <UnsavedForm session={session} model={model} type={type} newTab={newTab} />}
      </ScratchForm>
    </StoryRouter>
  );
}

function show(newTab: boolean) {
  return render(
    <FakeAdmin services={servicesFor(fakeHost(formHost(makeScratch())))} queries={testQueryClient()}>
      <Unsaved newTab={newTab} />
    </FakeAdmin>,
  );
}

describe("copying what isn't saved", () => {
  it("says when copied Markdown drops a link's newTab", async () => {
    show(true);
    await screen.findByTestId("leave-dialog");
    await waitFor(() => expect(screen.getByTestId("leave-markdown-warning").textContent).toContain("Markdown doesn't support that option"));
  });

  it("has no warning when nothing lost newTab", async () => {
    show(false);
    await screen.findByTestId("leave-dialog");
    await waitFor(() => expect(screen.getByTestId("leave-unsaved").textContent).toContain("Unsaved"));
    expect(screen.queryByTestId("leave-markdown-warning")).toBeNull();
  });
});
