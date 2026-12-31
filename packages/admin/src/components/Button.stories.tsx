import type { Meta, StoryObj } from "@storybook/react-vite";
import { useI18n } from "../i18n/i18n.js";
import { ICON_NAMES } from "./icons.js";
import { Button } from "./ui.js";

const meta = {
  title: "Building blocks/Button",
  component: Button,
  args: { children: "Save version", variant: "secondary", size: "md", isDisabled: false, isPending: false },
  argTypes: {
    variant: { control: "inline-radio", options: ["primary", "secondary", "quiet", "danger"] },
    size: { control: "inline-radio", options: ["md", "sm"] },
    icon: { control: "select", options: [undefined, ...ICON_NAMES] },
    children: { control: "text" },
  },
} satisfies Meta<typeof Button>;

export default meta;
type Story = StoryObj<typeof meta>;

/** One per view: the action the page is for. */
export const Primary: Story = { args: { variant: "primary", children: "Publish…" } };
export const Secondary: Story = {};
/** No frame until hovered: actions beside text, toolbars, a dialog's lesser choices. */
export const Quiet: Story = { args: { variant: "quiet", children: "Copy", icon: "copy" } };
/** For what can't be undone; a confirmation follows. */
export const Danger: Story = { args: { variant: "danger", children: "Delete…", icon: "trash" } };
export const Small: Story = { args: { size: "sm", children: "Add", icon: "plus" } };
export const WithIcon: Story = { args: { icon: "history", children: "History" } };
export const Disabled: Story = { args: { variant: "primary", children: "Publish…", isDisabled: true } };
/** Waiting for the host: a spinner in place of the icon, still focusable, presses ignored. */
export const Pending: Story = { args: { variant: "primary", children: "Publishing…", isPending: true } };

// The story's own words, per language (borrowed admin strings would name actions these buttons don't do).
const words = {
  en: { primary: "Primary", secondary: "Secondary", quiet: "Quiet", danger: "Danger", icon: "With an icon", sm: "Small", disabled: "Disabled", pending: "Pending" },
  nb: { primary: "Primær", secondary: "Sekundær", quiet: "Stille", danger: "Fare", icon: "Med ikon", sm: "Liten", disabled: "Deaktivert", pending: "Venter" },
  da: { primary: "Primær", secondary: "Sekundær", quiet: "Diskret", danger: "Fare", icon: "Med ikon", sm: "Lille", disabled: "Deaktiveret", pending: "Venter" },
  sv: { primary: "Primär", secondary: "Sekundär", quiet: "Diskret", danger: "Fara", icon: "Med ikon", sm: "Liten", disabled: "Inaktiverad", pending: "Väntar" },
  de: { primary: "Primär", secondary: "Sekundär", quiet: "Dezent", danger: "Gefahr", icon: "Mit Symbol", sm: "Klein", disabled: "Deaktiviert", pending: "Lädt" },
  fr: { primary: "Principal", secondary: "Secondaire", quiet: "Discret", danger: "Danger", icon: "Avec icône", sm: "Petit", disabled: "Désactivé", pending: "En cours" },
} as const;

/** Every variant, size and state, each labelled with what it shows. */
export const AllVariants: Story = {
  render: function AllVariants() {
    const { lang } = useI18n();
    const w = words[lang];
    const variants = ["primary", "secondary", "quiet", "danger"] as const;
    return (
      <div className="story-stack">
        {variants.map((variant) => (
          <div key={variant} className="buttons">
            <Button variant={variant}>{w[variant]}</Button>
            <Button variant={variant} icon="plus">
              {`${w[variant]}: ${w.icon.toLowerCase()}`}
            </Button>
            <Button variant={variant} size="sm">
              {`${w[variant]}: ${w.sm.toLowerCase()}`}
            </Button>
            <Button variant={variant} isDisabled>
              {`${w[variant]}: ${w.disabled.toLowerCase()}`}
            </Button>
            <Button variant={variant} isPending>
              {`${w[variant]}: ${w.pending.toLowerCase()}`}
            </Button>
          </div>
        ))}
      </div>
    );
  },
};
