// Stories for the extension API's Dialog and Drawer, as an extension's section would draw them.
import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import type { ToastMessage } from "@aronia-cms/admin-extensions";
import { Button, SelectField } from "../runtime.js";
import { Dialog, Drawer, TextAreaField, Toast } from "./components.js";

const LANGUAGES = [
  { id: "en", label: "English" },
  { id: "nb", label: "Norwegian" },
  { id: "de", label: "German" },
] as const;

type Language = (typeof LANGUAGES)[number]["id"];

type DialogKind = "dialog" | "alert" | "stuck" | "stacked" | "long" | "empty";

const DIALOG_TITLES: Readonly<Record<DialogKind, string>> = {
  dialog: "Edit the recipients",
  alert: "Delete this form?",
  stuck: "Saving the recipients",
  stacked: "Edit the recipients",
  long: "Benachrichtigungsempfänger der Veranstaltungsanmeldungen bearbeiten",
  empty: "Leave without saving?",
};

function DialogShow({ kind }: { kind: DialogKind }) {
  const [open, setOpen] = useState(true);
  const [second, setSecond] = useState(false);
  const [note, setNote] = useState("");
  const [language, setLanguage] = useState<Language>("en");
  const close = () => setOpen(false);
  const long = kind === "long";
  const asks = kind === "alert" || kind === "empty";
  return (
    <div className="story-pad">
      <Button onPress={() => setOpen(true)}>Open the dialog</Button>
      {open ? (
        <Dialog
          title={DIALOG_TITLES[kind]}
          role={asks ? "alertdialog" : "dialog"}
          isDismissable={kind !== "stuck"}
          testId="story-dialog"
          onClose={close}
          actions={
            <>
              <Button onPress={close} isDisabled={kind === "stuck"}>
                {long ? "Änderungen verwerfen" : kind === "empty" ? "Stay" : "Cancel"}
              </Button>
              <Button variant={asks ? "danger" : "primary"} onPress={close} isPending={kind === "stuck"} testId="story-dialog-confirm">
                {long ? "Empfänger speichern" : kind === "alert" ? "Delete" : kind === "empty" ? "Leave" : "Save"}
              </Button>
            </>
          }
        >
          {kind === "empty" ? null : kind === "alert" ? (
            <p>Its 24 submissions stay readable until they are deleted.</p>
          ) : (
            <>
              <p>{long ? "Jede Einsendung geht an alle Adressen in dieser Liste." : "Each submission goes to everyone on the list."}</p>
              {long ? Array.from({ length: 14 }, (_, index) => <p key={index}>redaktion-veranstaltungsanmeldungen-{index + 1}@example.com</p>) : null}
              <SelectField label={long ? "Sprache der Benachrichtigung" : "Language"} value={language} onChange={setLanguage} options={LANGUAGES} isDisabled={kind === "stuck"} />
              <TextAreaField label={long ? "Anmerkung" : "Note"} value={note} onChange={setNote} description={long ? "Steht neben der Änderung." : "Shown beside the change."} rows={2} isDisabled={kind === "stuck"} />
            </>
          )}
          {kind === "stacked" ? (
            <Button onPress={() => setSecond(true)} testId="story-open-second">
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

type DrawerKind = "short" | "long" | "empty" | "bare";

function DrawerShow({ kind }: { kind: DrawerKind }) {
  const [open, setOpen] = useState(true);
  const [deleting, setDeleting] = useState(false);
  const [handled, setHandled] = useState(false);
  const [text, setText] = useState("");
  const [language, setLanguage] = useState<Language>("en");
  const [toast, setToast] = useState<ToastMessage | null>(null);
  const close = () => setOpen(false);
  const long = kind === "long";
  const handle = () => {
    setHandled(true);
    setToast({
      id: 1,
      text: "Marked as handled.",
      action: {
        label: "Undo",
        run: () => {
          setHandled(false);
          setToast(null);
        },
      },
    });
  };
  const body =
    kind === "empty" ? (
      <p>This submission has no answers.</p>
    ) : (
      <>
        <p>Is the reading room open on Sunday?</p>
        {long ? Array.from({ length: 14 }, (_, index) => <p key={index}>{index + 1}. Ich möchte mich und meine Familie für die Gartenführung im Mai anmelden.</p>) : null}
        <SelectField label="Language" value={language} onChange={setLanguage} options={LANGUAGES} />
        <TextAreaField label="Your note" value={text} onChange={setText} description="Only for people in the admin." rows={4} />
      </>
    );
  return (
    <div className="story-pad">
      <Button onPress={() => setOpen(true)}>Open the drawer</Button>
      {open ? (
        kind === "bare" ? (
          <Drawer labelledBy="story-drawer-title" testId="story-drawer" onClose={close}>
            <div className="story-pad story-stack">
              <h2 id="story-drawer-title" className="section-title">
                One submission
              </h2>
              {body}
              <div className="buttons">
                <Button onPress={close}>Close</Button>
              </div>
            </div>
          </Drawer>
        ) : (
          <Drawer
            title={long ? "Anmeldung zur Veranstaltungsreihe Grundstücksverkehrsgenehmigungszuständigkeit" : "Ada Lovelace"}
            description={long ? "Eingegangen am 9. Dezember 2026 um 14:30 Uhr" : "9 Dec 2026, 14:30"}
            testId="story-drawer"
            onClose={close}
            actions={
              <>
                <Button variant="danger" onPress={() => setDeleting(true)} testId="story-drawer-delete">
                  {long ? "Einsendung löschen" : "Delete"}
                </Button>
                <Button variant="primary" onPress={handle} isDisabled={handled} testId="story-drawer-handle">
                  {long ? "Als erledigt markieren" : "Mark as handled"}
                </Button>
              </>
            }
          >
            {body}
          </Drawer>
        )
      ) : null}
      {deleting ? (
        <Dialog
          title="Delete the submission?"
          role="alertdialog"
          testId="story-drawer-dialog"
          onClose={() => setDeleting(false)}
          actions={
            <>
              <Button onPress={() => setDeleting(false)}>Cancel</Button>
              <Button
                variant="danger"
                onPress={() => {
                  setDeleting(false);
                  close();
                }}
              >
                Delete
              </Button>
            </>
          }
        >
          <p>It can't be restored.</p>
        </Dialog>
      ) : null}
      <Toast message={toast} onClose={() => setToast(null)} />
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
/** A title that wraps and a body that scrolls, with the buttons in reach. */
export const LongDialog: Story = { render: () => <DialogShow kind="long" /> };
/** A question the title asks in full: no body. */
export const DialogWithoutBody: Story = { render: () => <DialogShow kind="empty" /> };
/** The drawer from the page's edge, with a toast and a dialog of its own. */
export const DrawerStory: Story = { render: () => <DrawerShow kind="short" /> };
/** A long drawer: what it holds scrolls between its heading and its buttons. */
export const LongDrawer: Story = { render: () => <DrawerShow kind="long" /> };
/** A drawer with next to nothing in it. */
export const EmptyDrawer: Story = { render: () => <DrawerShow kind="empty" /> };
/** A drawer around content with a heading and a way to close of its own. */
export const DrawerWithItsOwnHeading: Story = { render: () => <DrawerShow kind="bare" /> };
