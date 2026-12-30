import type { Meta, StoryObj } from "@storybook/react-vite";
import { useWaitsWords, WaitsMark } from "./Waits.js";
import type { AssistantWaits } from "./AssistantProvider.js";

function Marks() {
  return (
    <div className="story-row">
      <Named waits="answered" />
      <Named waits="question" />
      <Named waits="unfinished" />
    </div>
  );
}

function Named({ waits }: { waits: AssistantWaits }) {
  const words = useWaitsWords(waits);
  return (
    <span className="story-row">
      <WaitsMark waits={waits} />
      {words}
    </span>
  );
}

/** What the assistant has for the person while its tab is out of sight: an answer, a question, a turn that didn't finish. */
const meta = { title: "Assistant/Waiting mark", component: Marks } satisfies Meta<typeof Marks>;

export default meta;

export const All: StoryObj<typeof meta> = {};
