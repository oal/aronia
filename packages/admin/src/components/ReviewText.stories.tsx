import type { Meta, StoryObj } from "@storybook/react-vite";
import type { InlineNode, Mark, RichText } from "@aronia-cms/richtext";
import { ReviewText } from "./ReviewText.js";

const link = (href: string, title?: string): Mark => ({ type: "link", attrs: { kind: "external", href, ...(title ? { title } : {}) } });
const text = (value: string, ...marks: Mark[]): InlineNode => ({ type: "text", text: value, ...(marks.length > 0 ? { marks } : {}) });
const hours: Mark = {
  type: "link",
  attrs: { kind: "internal", ref: { id: "0195f3b0-0000-7000-8000-000000000201", type: "landingPage", sys: { title: "Opening hours", url: "/opening-hours" } }, anchor: "easter" },
};

const value: RichText = {
  type: "doc",
  attrs: { schemaVersion: 1 },
  content: [
    {
      type: "paragraph",
      content: [
        text("Sign up on "),
        text("the ", link("https://events.example.org/garden-talk")),
        text("events", link("https://events.example.org/garden-talk"), { type: "bold" }),
        text(" page", link("https://events.example.org/garden-talk")),
        text(" before Friday, and see "),
        text("when we are open", hours),
        text("."),
      ],
    },
    { type: "paragraph", content: [text("Everything is at "), text("https://example.org/", link("https://example.org/")), text(", with "), text("a map", link("https://example.org/map?from=station", "From the station")), text(".")] },
  ],
};

/**
 * Rich text with where its links go: in reviews (a changeset's changes, the compare route's drawer, a version) the whole address
 * after an external link's text and the entry an internal one leads to, in the assistant's answers an external link's host.
 */
const meta = {
  title: "Changesets/Review text",
  component: ReviewText,
  args: { value, show: "address" },
  render: (args) => (
    <div className="rich-text">
      <ReviewText {...args} />
    </div>
  ),
} satisfies Meta<typeof ReviewText>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Address: Story = {};
export const Host: Story = { args: { show: "host" } };
