// Covers: AssistantProvider.tsx, parts.tsx
import type { Meta, StoryObj } from "@storybook/react-vite";
import { assistantChangeset, assistantConfig, assistantHost, assistantTitle, conversations, pointedHeading, shortenTurn, storyPointer } from "../../testing/assistantFixtures.js";
import { problem } from "../../testing/fakeHost.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { ids } from "../../testing/fixtures.js";
import { AroniaError, toProblem } from "@aronia-cms/client";
import { AssistantButton, AssistantPanel } from "./AssistantPanel.js";
import { AssistantProvider, type AssistantInitial } from "./AssistantProvider.js";
import { EMPTY, transcript, type Item } from "./conversation.js";

function Panel({ initial, variant = "docked" }: { initial: AssistantInitial; variant?: "docked" | "window" }) {
  return (
    <StoryRouter path={variant === "window" ? "/preview" : `/entries/${ids.springHours}`}>
      <AssistantProvider initial={{ open: true, ...initial }}>
        {variant === "window" ? (
          <div className="story-site">
            <p className="story-site-kicker">News</p>
            <h1>Spring opening hours at the main library</h1>
            <p>From April the main library stays open until eight on weekdays, and the branch libraries until six.</p>
            <AssistantPanel variant="window" />
          </div>
        ) : (
          <div className="story-assistant">
            <div>
              <AssistantButton />
            </div>
            <AssistantPanel />
          </div>
        )}
      </AssistantProvider>
    </StoryRouter>
  );
}

/**
 * The assistant's panel (M22-B): the conversation as a log (the person's messages, the assistant's Markdown, its tool
 * calls as rows linking to their entries at the changeset), the changeset's card at the top, a confirmation as a card,
 * and the box, which takes Enter to send and Shift+Enter for a new line. Every state comes from the turns' events.
 */
const meta = {
  title: "Assistant/Panel",
  component: Panel,
  args: { initial: { conversation: EMPTY } },
  parameters: { fakeHost: assistantHost(), assistant: assistantConfig, layout: "fullscreen" },
} satisfies Meta<typeof Panel>;

export default meta;
type Story = StoryObj<typeof meta>;

/** A new conversation: nothing asked yet, the budget left today under the box, and Work in (a new changeset, or an open one). */
export const Empty: Story = {};

/** With more than one model on the host, a new conversation offers the choice. */
export const ChooseAModel: Story = { parameters: { fakeHost: assistantHost({ models: ["default", "thorough"] }), assistant: { models: ["default", "thorough"], budget: true } } };

/** A turn on its way: the person's message, a tool row still working, and text as it streams (not read out until done). */
export const Streaming: Story = {
  args: {
    initial: {
      conversation: EMPTY,
      live: {
        person: shortenTurn.person,
        waiting: [], answered: {},
        items: [
          { kind: "tool", key: "l0", toolCall: "c1", tool: "search", input: { q: "spring hours" }, outcome: "ok", reason: null, message: null, result: null },
          { kind: "tool", key: "l1", toolCall: "c2", tool: "get_entry", input: { entry: ids.springHours }, outcome: "running", reason: null, message: null, result: null },
          { kind: "text", key: "l2", text: "Found it. I'll shorten the **summary** of" },
        ],
      },
    },
  },
};

/** After a turn: the changeset the first write made (Open and Preview), the tool rows, the answer in Markdown. */
export const ChangesetAndToolRows: Story = { args: { initial: { conversation: conversations["edited"]! } } };

/** Links in an answer: each says the host it goes to, unless its text does. */
export const LinksInAnAnswer: Story = {
  args: {
    initial: {
      conversation: EMPTY,
      live: {
        person: "Where do people sign up for the garden talk?",
        waiting: [],
        answered: {},
        items: [
          {
            kind: "text",
            key: "l0",
            text: "The entry links to [the events page](https://events.example.org/garden-talk) and to [a guide to cuttings](https://example.org/cuttings).\n\nThe library's own site is [library.example.com](https://library.example.com/).",
          },
        ],
      },
    },
  },
};

/** The first write made a changeset this tab doesn't work in: the panel offers to switch, so the form shows its changes. */
export const OffersTheChangeset: Story = { args: { initial: { conversation: conversations["edited"]!, switchOffer: assistantChangeset } } };

/** A write the host asks about: the card says what the dry run showed, with Apply and Don't; the box waits. */
export const Confirmation: Story = { args: { initial: { conversation: conversations["asking"]! } } };

/** A refusal reaches the model and shows as the row's reason in words. */
export const Refusal: Story = { args: { initial: { conversation: conversations["refused"]! } } };

/** A step whose end nobody saw may have made its change, and another answer took this turn's place. */
export const OutcomeUnknown: Story = { args: { initial: { conversation: conversations["unknown"]! } } };

/** The turn stopped at the step limit: what it did stays, and it says how to go on. */
export const StepLimit: Story = { args: { initial: { conversation: conversations["steps"]! } } };

/** The model failed mid-turn: what was done stays, with the provider's message. */
export const ModelFailed: Story = { args: { initial: { conversation: conversations["failed"]! } } };

const writes = transcript(conversations["edited"]!.messages).filter((i): i is Extract<Item, { kind: "tool" }> => i.kind === "tool" && i.tool === "update_entry");

/** The person stopped a turn after it changed something: the changes it finished stay in the changeset, named here. */
export const Stopped: Story = {
  args: { initial: { conversation: conversations["edited"]!, stopped: { how: "stopped", person: "Shorten the other two stories' intros as well", early: false, changes: writes.map((w) => ({ ...w, key: `stopped-${w.key}` })) } } },
};

/** Stopped before any step: the message went back into the box. */
export const StoppedEarly: Story = { args: { initial: { conversation: conversations["edited"]!, stopped: { how: "stopped", person: null, early: true, changes: [] } } } };

/** The connection broke while a change was on its way: it may have been made, so it isn't said to be refused or undone. */
export const BrokenOff: Story = {
  args: { initial: { conversation: conversations["edited"]!, stopped: { how: "broke", person: "Shorten the other two stories' intros as well", early: false, changes: writes.slice(0, 1).map((w) => ({ ...w, key: `cut-${w.key}`, outcome: "unknown", reason: "outcomeUnknown" })) } } },
};

/** A module's own tool asks: what it was given and what its trial run showed, with no promise about the changeset. */
export const ModuleToolAsks: Story = {
  args: { initial: { conversation: { ...conversations["edited"]!, pending: { toolCall: "m1", tool: "send_newsletter", input: { list: "everyone", subject: "Spring hours" }, dryRun: { recipients: 5120 } } } } },
};

/** Refused before it started: the conversation is longer than the host takes, so it offers a new one. */
export const TooLong: Story = {
  args: {
    initial: {
      conversation: conversations["edited"]!,
      problem: new AroniaError(
        toProblem(400, (problem(400, "usage", "conversationTooLong", "The conversation is longer than this host's 200000 tokens.", "Start a new conversation.").body)),
      ),
    },
  },
};

/** Today's budget is spent: the box is closed until tomorrow (UTC). */
export const BudgetSpent: Story = { args: { initial: { conversation: conversations["edited"]! } }, parameters: { fakeHost: assistantHost({ remaining: 0 }) } };

/** The host turned it off (here, a database restored from another environment). */
export const Off: Story = {
  parameters: { fakeHost: assistantHost({ off: "the database was restored from another environment, so outbound calls are off until it is adopted (aronia env adopt)." }) },
};

/** Its changeset changes three entries, in review. */
export const ChangesetInReview: Story = {
  args: { initial: { conversation: { ...conversations["edited"]!, changeset: { id: assistantChangeset, title: assistantTitle } } } },
  parameters: { fakeHost: assistantHost({ entries: 3, state: "in_review" }) },
};

/** M22-C: the window over the full-screen preview's site, after a request made pointing at the page's heading. */
export const WindowOverThePage: Story = { args: { variant: "window", initial: { conversation: conversations["pointed"]!, pointer: storyPointer() } } };

/** Pointing: the page outlines what is under the pointer, and the next click is what the person means. */
export const Pointing: Story = { args: { variant: "window", initial: { conversation: EMPTY, pointer: storyPointer({ pointing: true }) } } };

/** What was pointed at, as a chip above the box, sent with the next message; removable. */
export const PointedAt: Story = { args: { variant: "window", initial: { conversation: EMPTY, pointer: storyPointer(), pointed: pointedHeading } } };

/** The page's overlay doesn't point (an older front end): the panel says so. */
export const CantPoint: Story = { args: { variant: "window", initial: { conversation: EMPTY, pointer: storyPointer({ can: false }) } } };

/** An open changeset chosen: what that means for its approvals. */
export const WorkingInAChosenChangeset: Story = {
  args: { initial: { conversation: { ...EMPTY, changeset: { id: assistantChangeset, title: assistantTitle }, chosen: true } } },
};
