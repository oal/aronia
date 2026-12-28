import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { expect, waitFor, within } from "storybook/test";
import { ScratchForm, formHost, SAMPLE_ID, type Scratch } from "../../testing/editorStory.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { PublishedValues } from "./onSite.js";
import { TextToolsSlot } from "./richtext/toolsSlot.js";
import { FormSections } from "./Form.js";
import { TextToolsStrip } from "./TextToolsStrip.js";

const doc = (words: string) => ({ type: "doc", attrs: { schemaVersion: 1 }, content: [{ type: "paragraph", content: [{ type: "text", text: words }] }] });
const VERSION = "0195f3b0-0000-7000-8000-0000000005b1";
const scratch: Scratch = {
  fields: [
    { key: "intro", kind: "richText", label: "Introduction" },
    { key: "body", kind: "richText", label: "Text" },
  ],
  values: { intro: doc("Come and see the courtyard."), body: doc("We plant the beds together at noon.") },
  sys: { version: VERSION },
};
const onSite = formHost(scratch, (call) =>
  decodeURIComponent(call.path).includes(`${SAMPLE_ID}@${VERSION}`) ? { status: 200, body: { id: SAMPLE_ID, type: "sample", locale: null, sys: {}, fields: { ...scratch.values, body: doc("We plant the beds at noon.") } } } : undefined,
);

function OverTheBar({ page }: { page: boolean }) {
  const [slot, setSlot] = useState<HTMLElement | null>(null);
  return (
    <StoryRouter path="/entries/sample">
      <TextToolsSlot element={slot}>
        <div className="editor">
          <ScratchForm scratch={scratch}>
            {({ session, target, type }) => (
              <PublishedValues on target={target} sys={session.sys} type={type} shape={session.buffer.shape}>
                <form className="editor-form story-form" aria-label="Sample" onSubmit={(e) => e.preventDefault()}>
                  <FormSections fields={type.fields} owner={{ type: "sample" }} />
                </form>
              </PublishedValues>
            )}
          </ScratchForm>
          <TextToolsStrip slot={setSlot} on={page ? "page" : "text"} />
        </div>
      </TextToolsSlot>
    </StoryRouter>
  );
}

/**
 * The strip of text tools over the bar: the tools of the text with the caret, and whether that text is as it is on the site.
 * With no caret in a text it says how to begin, so its room is always there. On a phone it comes with the tools.
 */
const meta = { title: "Editor/Text tools strip", component: OverTheBar, args: { page: false }, parameters: { fakeHost: onSite } } satisfies Meta<typeof OverTheBar>;

export default meta;
type Story = StoryObj<typeof meta>;

const writeIn =
  (path: string): NonNullable<Story["play"]> =>
  async ({ canvasElement }) => {
    const text = await waitFor(() => {
      const found = canvasElement.querySelector<HTMLElement>(`.rt[data-path="${path}"] .ProseMirror`);
      if (!found) throw new Error("The text isn't drawn yet.");
      return found;
    });
    text.focus();
    await expect(await within(canvasElement).findByRole("toolbar")).toBeTruthy();
  };

export const NoText: Story = {};
export const OverThePage: Story = { args: { page: true } };
export const WritingUnchanged: Story = { play: writeIn("intro") };
export const WritingChanged: Story = { play: writeIn("body") };
export const Phone: Story = { play: writeIn("body"), globals: { viewport: { value: "mobile2", isRotated: false } } };
