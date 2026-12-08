import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import { useI18n } from "../i18n/i18n.js";
import { Button, ConfirmDialog, Notice, TextInputField } from "./ui.js";

const meta = {
  title: "Building blocks/Dialog",
  component: ConfirmDialog,
  args: {
    isOpen: true,
    title: "Delete this page?",
    confirmLabel: "Delete",
    children: <p>Planning a spring garden and its 2 child pages go to the deleted pages, where they can be restored.</p>,
    onOpenChange: () => {},
    onConfirm: () => {},
  },
  parameters: { layout: "fullscreen" },
  render: function Render(args) {
    const [open, setOpen] = useState(args.isOpen);
    return (
      <div className="story-pad">
        <Button variant="danger" icon="trash" onPress={() => setOpen(true)}>
          Delete…
        </Button>
        <ConfirmDialog {...args} isOpen={open} onOpenChange={setOpen} />
      </div>
    );
  },
} satisfies Meta<typeof ConfirmDialog>;

export default meta;
type Story = StoryObj<typeof meta>;

/** Asks before something that can't be undone, with the action's own words on its button. */
export const Confirm: Story = {};
export const Closed: Story = { args: { isOpen: false } };

/** A dialog with a form, as the pages build them (Modal, Dialog and the dialog classes). */
export const FormDialog: Story = {
  render: function FormDialog() {
    const { t } = useI18n();
    const [open, setOpen] = useState(true);
    const [title, setTitle] = useState("Spring campaign");
    return (
      <div className="story-pad">
        <Button variant="primary" icon="plus" onPress={() => setOpen(true)}>
          New changeset…
        </Button>
        <ModalOverlay className="modal-overlay" isOpen={open} onOpenChange={setOpen} isDismissable>
          <Modal className="modal">
            <Dialog className="dialog">
              {({ close }) => (
                <>
                  <Heading slot="title" className="dialog-title">
                    New changeset
                  </Heading>
                  <div className="dialog-body">
                    <p>Edits made in it stay out of the shared draft until it publishes.</p>
                    <TextInputField label="Title" value={title} onChange={setTitle} />
                    <Notice tone="info">
                      <p>You'll work in it straight away.</p>
                    </Notice>
                  </div>
                  <div className="dialog-actions">
                    <Button onPress={close}>{t("common.cancel")}</Button>
                    <Button variant="primary" onPress={close}>
                      Create
                    </Button>
                  </div>
                </>
              )}
            </Dialog>
          </Modal>
        </ModalOverlay>
      </div>
    );
  },
};
