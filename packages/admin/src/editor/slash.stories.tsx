import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState, type ReactNode } from "react";
import { RichIcon } from "./richtext/icons.js";
import { SlashMenu, type SlashItem } from "./slash.js";

const inText = "In the text";
const elsewhere = "Elsewhere in this article";
const entries = "Entries";
const items: SlashItem[] = [
  { id: "paragraph", group: inText, icon: <span className="slash-glyph">¶</span>, label: "Paragraph", hint: null, to: null, keywords: "" },
  { id: "h2", group: inText, icon: <span className="slash-glyph">H2</span>, label: "Heading 2", hint: "## and a space", to: null, keywords: "" },
  { id: "bulletList", group: inText, icon: <RichIcon name="bulletList" />, label: "Bulleted list", hint: "- and a space", to: null, keywords: "" },
  { id: "blockquote", group: inText, icon: <RichIcon name="blockquote" />, label: "Quote", hint: "> and a space", to: null, keywords: "" },
  { id: "factBox", group: elsewhere, icon: <RichIcon name="insert" />, label: "Fact box", hint: "A few facts beside the text", to: "Sections", keywords: "" },
  { id: "author", group: elsewhere, icon: <RichIcon name="link" />, label: "Author", hint: "Who wrote it", to: "Author", keywords: "" },
];
const entryItems: SlashItem[] = [
  { id: "entry:1", group: entries, icon: <RichIcon name="link" />, label: "Garden talk in April", hint: "Event · /garden-talk-in-april", to: null, keywords: "" },
  { id: "entry:2", group: entries, icon: <RichIcon name="link" />, label: "Opening hours", hint: "Landing page · /opening-hours", to: null, keywords: "" },
  { id: "entry:3", group: entries, icon: <RichIcon name="link" />, label: "Untitled", hint: "Article", to: null, keywords: "" },
];

function Menu({
  items: shown,
  label = "Insert into Text",
  loading,
  error,
  empty,
}: {
  items: SlashItem[];
  label?: string;
  loading?: ReactNode;
  error?: ReactNode;
  empty?: ReactNode;
}) {
  const [active, setActive] = useState(0);
  return (
    <div className="story-pad">
      <p>
        Start of the second paragraph, then a slash: /
      </p>
      <SlashMenu id="story-slash" label={label} items={shown} active={active} rect={null} onActive={setActive} onPick={() => {}} loading={loading} error={error} empty={empty} />
    </div>
  );
}

/**
 * The `/` and `@` menus share this listbox: typing `/` at the start of a line or after a space in rich text (or on write
 * mode's line under a component list) lists what can go there, by where it lands: the field's own blocks first ("In the
 * text", with the Markdown that makes each as you type), then, in write mode, the entry's other places with where each
 * goes (→ Sections). Typing `@` lists the entries the field may link to, with their title and a second line of type and
 * address. The text box keeps focus and drives it with aria-activedescendant; ↑ ↓ move, Enter or Tab chooses, Esc closes.
 */
const meta = {
  title: "Editor/The / menu",
  component: Menu,
  args: { items },
} satisfies Meta<typeof Menu>;

export default meta;
type Story = StoryObj<typeof meta>;

/** In write mode: the text's blocks, then the entry's other places. */
export const WriteMode: Story = {};

/** In a form's rich-text field: only the text's own blocks. */
export const InTheText: Story = { args: { items: items.filter((i) => i.group === inText) } };

/** Nothing matches what was typed after the slash. */
export const NothingMatches: Story = { args: { items: [], empty: "Nothing matches. Keep typing, or press Esc." } };

/** The `@` menu: entries the field may link to, each with its type and address so same-named entries are told apart. */
export const EntryLinks: Story = { args: { items: entryItems, label: "Link to an entry in Text", empty: "No entries match." } };

/** The `@` menu while the search is on its way. */
export const EntryLinksLoading: Story = { args: { items: [], label: "Link to an entry in Text", loading: "Searching entries…", empty: "No entries match." } };

/** The `@` menu when the search failed. */
export const EntryLinksError: Story = { args: { items: [], label: "Link to an entry in Text", error: "The search failed.", empty: "No entries match." } };
