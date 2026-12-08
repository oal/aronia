import type { Meta, StoryObj } from "@storybook/react-vite";
import { ICON_NAMES, Icon, Mark } from "./icons.js";

/** The admin's icons: stroke drawings sized by the text around them (1.25em), coloured by it. */
const meta = {
  title: "Building blocks/Icons",
  component: Icon,
  args: { name: "home" },
  argTypes: { name: { control: "select", options: ICON_NAMES } },
} satisfies Meta<typeof Icon>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Single: Story = {};

/** Every icon by name. */
export const Gallery: Story = {
  render: () => (
    <ul className="story-icons">
      {ICON_NAMES.map((name) => (
        <li key={name}>
          <Icon name={name} />
          <code>{name}</code>
        </li>
      ))}
    </ul>
  ),
};

/** Icons take the size and colour of their text. */
export const Sizes: Story = {
  render: () => (
    <div className="story-sizes">
      <span className="small">
        <Icon name="spark" /> Assistant
      </span>
      <span>
        <Icon name="spark" /> Assistant
      </span>
      <span className="story-large">
        <Icon name="spark" /> Assistant
      </span>
    </div>
  ),
};

/** The product mark. */
export const ProductMark: Story = {
  render: () => (
    <div className="story-mark">
      <Mark />
      <span>Aronia</span>
    </div>
  ),
};
