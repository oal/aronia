import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import { Button } from "./ui.js";

export interface LeaveQuestionProps {
  isOpen: boolean;
  title: string;
  text: string;
  /** The button that goes on with what would be lost. It has the focus, and Escape does the same. */
  stay: string;
  leave: string;
  onStay: () => void;
  onLeave: () => void;
  /** The start of the test ids: `{testId}-dialog`, `-stay` and `-go`. */
  testId: string;
}

/** The question before something unsaved is left. The entry editor has one of its own where it lists what isn't saved (editor/leave.tsx). */
export function LeaveQuestion({ isOpen, title, text, stay, leave, onStay, onLeave, testId }: LeaveQuestionProps) {
  return (
    <ModalOverlay className="modal-overlay" isOpen={isOpen} onOpenChange={(open) => (open ? undefined : onStay())}>
      <Modal className="modal">
        <Dialog role="alertdialog" className="dialog" data-testid={`${testId}-dialog`}>
          <Heading slot="title" className="dialog-title">
            {title}
          </Heading>
          <div className="dialog-body">
            <p>{text}</p>
          </div>
          <div className="dialog-actions">
            <Button variant="primary" onPress={onStay} autoFocus data-testid={`${testId}-stay`}>
              {stay}
            </Button>
            <Button variant="danger" onPress={onLeave} data-testid={`${testId}-go`}>
              {leave}
            </Button>
          </div>
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}
