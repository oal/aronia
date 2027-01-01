// Stories for the extension API's Dialog and Drawer, as an extension's section would draw them.
import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { Button as AdminButton } from "../../components/ui.js";
import { Button } from "../runtime.js";
import { Dialog, Drawer, TextAreaField } from "./components.js";

function DialogShow({ kind }: { kind: "dialog" | "alert" | "stuck" | "stacked" }) {
  const [open, setOpen] = useState(true);
  const [second, setSecond] = useState(false);
  const [note, setNote] = useState("");
  return (
    <div className="story-pad">
      <AdminButton onPress={() => setOpen(true)}>Open the dialog</AdminButton>
      {open ? (
        <Dialog
          title={kind === "alert" ? "Delete this form?" : kind === "stuck" ? "Saving…" : "Edit the recipients"}
          role={kind === "alert" ? "alertdialog" : "dialog"}
          isDismissable={kind !== "stuck"}
          testId="story-dialog"
          onClose={() => setOpen(false)}
          actions={
            <>
              <Button onPress={() => setOpen(false)}>Cancel</Button>
              <Button
                variant={kind === "alert" ? "danger" : "primary"}
                onPress={() => setOpen(false)}
                testId="story-dialog-confirm"
              >
                {kind === "alert" ? "Delete" : "Save"}
              </Button>
            </>
          }
        >
          <p>Updates go to everyone who reads this form.</p>
          <TextAreaField label="Note" value={note} onChange={setNote} description="Shown beside the change." rows={2} />
          {kind === "stacked" ? (
            <Button
              onPress={() => setSecond(true)}
              testId="story-open-second"
            >
              Open another
            </Button>
          ) : null}
        </Dialog>
      ) : null}
      {second ? (
        <Dialog
          title="A second dialog"
          testId="story-dialog-second"
          onClose={() => setSecond(false)}
          actions={
            <Button variant="primary" onPress={() => setSecond(false)}>
              Done
            </Button>
          }
        >
          <p>Escape closes this one first.</p>
        </Dialog>
      ) : null}
    </div>
  );
}

function DrawerShow({ long }: { long: boolean }) {
  const [open, setOpen] = useState(true);
  const [text, setText] = useState("Ada Lovelace wrote: Is the reading room open on Sunday?");
  return (
    <div className="story-pad">
      <AdminButton onPress={() => setOpen(true)}>Open the drawer</AdminButton>
      {open ? (
        <Drawer labelledBy="story-drawer-title" testId="story-drawer" onClose={() => setOpen(false)}>
          <div className="story-stack">
            <h2 id="story-drawer-title" className="section-title">
              One submission
            </h2>
            <p className="section-text">From the contact form, in English.</p>
            {long
              ? Array.from({ length: 12 }, (_, index) => (
                  <p key={index}>
                    {index + 1}. A long answer with a whole paragraph of text, so the drawer scrolls and its heading stays in reach.
                  </p>
                ))
              : null}
            <TextAreaField label="Your reply" value={text} onChange={setText} description="Sent to the visitor by email." rows={4} />
            <div className="buttons">
              <Button onPress={() => setOpen(false)}>Close</Button>
              <Button variant="primary" onPress={() => setOpen(false)} testId="story-drawer-save">
                Save
              </Button>
            </div>
          </div>
        </Drawer>
      ) : null}
    </div>
  );
}

const meta = {
  title: "Extensions/Dialogs and drawers",
  component: Dialog,
  args: { title: "Edit the recipients", onClose: () => undefined },
  parameters: { layout: "fullscreen" },
} satisfies Meta<typeof Dialog>;

export default meta;
type Story = StoryObj<typeof meta>;

/** A dialog with a field and its actions. */
export const DialogStory: Story = { render: () => <DialogShow kind="dialog" /> };
/** An alert dialog for something that can't be undone. */
export const AlertDialog: Story = { render: () => <DialogShow kind="alert" /> };
/** A dialog that stays while the work runs: Escape does not dismiss it. */
export const NotDismissable: Story = { render: () => <DialogShow kind="stuck" /> };
/** A dialog opened over another: Escape closes the topmost first. */
export const StackedDialogs: Story = { render: () => <DialogShow kind="stacked" /> };
/** The drawer from the page's edge. */
export const DrawerStory: Story = { render: () => <DrawerShow long={false} /> };
/** A long drawer, scrolling inside itself. */
export const LongDrawer: Story = { render: () => <DrawerShow long /> };
