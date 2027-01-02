// Covers: CommentPopover.tsx, CommentThread.tsx, AskFix.tsx
import type { Meta, StoryObj } from "@storybook/react-vite";
import { useEffect, useState } from "react";
import { assistantConfig, assistantHost } from "../../testing/assistantFixtures.js";
import { libraryComments, withComments } from "../../testing/commentsFixtures.js";
import { problem } from "../../testing/fakeHost.js";
import { ids, libraryHost } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { AssistantProvider } from "../assistant/AssistantProvider.js";
import type { Staged } from "../components/frame.js";
import { PreviewChannel } from "../editor/preview/link.js";
import { CommentsButton } from "./CommentsButton.js";
import { CommentsProvider, useComments } from "./CommentsProvider.js";
import { CommentsTab } from "./CommentsTab.js";
import { draftKey } from "./model.js";
import { PageComments } from "./PageComments.js";

const springHours: Staged = { id: ids.springHours, type: "newsStory", site: "main", locale: "en", status: "changed", title: "Spring opening hours" };

interface Shown {
  /** The list in the panel, a thread or the composer over the page, or the bar's button. */
  part: "list" | "thread" | "composer" | "button";
  comment?: string;
  /** On an entry's page, or elsewhere in the admin. */
  page: boolean;
  /** The list of this page's comments. */
  scoped?: boolean;
  typed?: string;
}

function Inside({ part, comment, scoped, typed }: Shown) {
  const comments = useComments();
  const ready = comments !== null;
  const [channel] = useState(() => new PreviewChannel());
  const [began, setBegan] = useState(false);
  useEffect(() => {
    if (!comments || began) return;
    setBegan(true);
    if (scoped) comments.setScope("page");
    if (part === "thread" && comment) {
      comments.choose(comment);
      if (typed) comments.type(comment, typed);
    }
    if (part === "composer") {
      const words = { entry: ids.springHours, locale: "en", path: "summary", quote: "open every day from 10 to 18", before: "", after: "" };
      comments.begin({ ...words, rect: { x: 0, y: 0, width: 0, height: 0 } });
      if (typed) comments.type(draftKey(words), typed);
    }
  }, [ready, began]);
  if (!comments) return null;
  if (part === "list")
    return (
      <div className="story-comments">
        <CommentsTab shown />
      </div>
    );
  if (part === "button")
    return (
      <div className="story-bar">
        <CommentsButton />
      </div>
    );
  return <PageComments channel={channel} mode="browse" page={false} away={false} />;
}

function Comments(props: Shown) {
  return (
    <StoryRouter path={props.page ? `/entries/${ids.springHours}` : "/content"}>
      <AssistantProvider>
        <CommentsProvider staged={props.page ? springHours : null}>
          <Inside {...props} />
        </CommentsProvider>
      </AssistantProvider>
    </StoryRouter>
  );
}

/**
 * Comments on content: the panel's tab lists them by page, the ticks say which go to an agent, and a thread stands over the
 * page under the words it is about (`PageComments`, in the demonstration's scene `comments`).
 */
const meta = {
  title: "Comments",
  component: Comments,
  args: { part: "list", page: true },
  parameters: { layout: "fullscreen", fakeHost: withComments(libraryHost()) },
} satisfies Meta<typeof Comments>;

export default meta;
type Story = StoryObj<typeof meta>;

/** The site's open comments. Those already fixed, or that an agent couldn't fix, aren't ticked. */
export const WholeSite: Story = {};

/** Only this page's, in the page's order. */
export const ThisPage: Story = { args: { scoped: true } };

/** Away from an entry there is no page to comment on. */
export const AwayFromAPage: Story = { args: { page: false } };

/** With the assistant on, it is asked first, and copying comes second. */
export const WithTheAssistant: Story = { parameters: { fakeHost: withComments(assistantHost()), assistant: assistantConfig } };

/** A person who may not write content reads the comments: no ticks, and nothing to hand on. */
export const ReadOnly: Story = { parameters: { fakeHost: withComments(libraryHost(), { may: "read" }) } };

export const Empty: Story = { parameters: { fakeHost: withComments(libraryHost(), { comments: [] }) } };

export const EmptyReadOnly: Story = { parameters: { fakeHost: withComments(libraryHost(), { comments: [], may: "read" }) } };

export const Loading: Story = { parameters: { fakeHost: withComments(libraryHost(), { answer: () => new Promise(() => undefined) }) } };

export const Refused: Story = { parameters: { fakeHost: withComments(libraryHost(), { answer: () => problem(503, "unavailable", "busy", "The host is busy.", "Try again in a moment.") }) } };

/** A question and its answer. Without a page that marks the words, the thread says them. */
export const Thread: Story = { args: { part: "thread", comment: libraryComments.answered.id } };

export const ThreadWithAReply: Story = { args: { part: "thread", comment: libraryComments.answered.id, typed: "Thank you. I'll write that." } };

/** The words it was about are gone: it says which they were. */
export const TextHasChanged: Story = { args: { part: "thread", comment: libraryComments.changed.id } };

/** Fixed in a request, and resolved when that is published. */
export const Fixed: Story = { args: { part: "thread", comment: libraryComments.fixed.id } };

/** An agent answered without fixing it: a person has to say something. */
export const AgentAsks: Story = { args: { part: "thread", comment: libraryComments.needsYou.id } };

export const Resolved: Story = { args: { part: "thread", comment: libraryComments.resolved.id } };

/** Somebody resolved it while the person was answering: the answer stays, and can be sent all the same. */
export const ResolvedWhileAnswering: Story = { args: { part: "thread", comment: libraryComments.resolved.id, typed: "It is the stop by the harbor." } };

/** Somebody deleted it while the person was answering. */
export const DeletedWhileAnswering: Story = { args: { part: "thread", comment: "0195f3c0-0000-7000-8000-00000000dead", typed: "Thank you. I'll write that." } };

/** What has become of it can't be read. */
export const CannotBeRead: Story = {
  args: { part: "thread", comment: libraryComments.resolved.id },
  parameters: { fakeHost: withComments(libraryHost(), { answer: (call) => (/[?&]ids=/.test(call.path) ? problem(503, "unavailable", "busy", "The host is busy.", "Try again in a moment.") : undefined) }) },
};

export const ThreadWithTheAssistant: Story = { args: { part: "thread", comment: libraryComments.open.id }, parameters: { fakeHost: withComments(assistantHost()), assistant: assistantConfig } };

export const ThreadReadOnly: Story = { args: { part: "thread", comment: libraryComments.answered.id }, parameters: { fakeHost: withComments(libraryHost(), { may: "read" }) } };

/** A new comment on selected words. */
export const Composer: Story = { args: { part: "composer", typed: "Sundays are 12 to 16 from April." } };

/** In the bar: how many are open on the page. */
export const Button: Story = { args: { part: "button" } };
