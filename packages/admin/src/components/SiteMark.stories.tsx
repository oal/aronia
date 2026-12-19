import type { Meta, StoryObj } from "@storybook/react-vite";
import { faviconsFor } from "../model/favicons.js";
import { SITE_TINTS, siteTint } from "../model/siteMark.js";
import { brokenFavicon, libraryFavicon, libraryOrigin } from "../../testing/fixtures.js";
import { AllSitesMark, SiteMark } from "./SiteMark.js";

const library = { id: "main", origin: libraryOrigin };

/**
 * A site's mark, in the site switcher, on Content's site cards and in a changeset's site chips: the site's favicon (from
 * its origin's `/favicon.ico`, else `/favicon.svg`) once it has loaded, its letters in its tint until then and when it
 * doesn't. All sites has a neutral mark. Decorative: the site's name is always beside it.
 */
const meta = {
  title: "Building blocks/Site mark",
  component: SiteMark,
  args: { site: library, label: "Library", size: "lg" },
} satisfies Meta<typeof SiteMark>;

export default meta;
type Story = StoryObj<typeof meta>;

/** A one-word name: its first letter, in the tint its id picks. */
export const Letters: Story = {};

/** A name of two words or more: the first letters of the first two. */
export const TwoLetters: Story = { args: { site: { id: "museum", origin: "https://museum.example.net" }, label: "City Museum" } };

/** The sizes: a site card's, the switcher's and a chip's, and All sites' neutral mark beside them. */
export const Sizes: Story = {
  render: (args) => (
    <div className="story-row">
      <SiteMark {...args} size="lg" />
      <SiteMark {...args} size="sm" />
      <SiteMark {...args} size="chip" />
      <AllSitesMark />
    </div>
  ),
};

/** An id for each tint (the first `site-N` that picks it), so every colour shows. */
const tinted = Array.from({ length: SITE_TINTS }, (_, i) => {
  for (let n = 0; ; n++) if (siteTint(`site-${n}`) === i + 1) return `site-${n}`;
});

/** Every tint, with one letter and two, as a card shows them. */
export const EveryTint: Story = {
  render: () => (
    <div className="story-row">
      {tinted.map((id, i) => (
        <SiteMark key={id} site={{ id, origin: null }} label={i % 2 === 0 ? `Site ${i + 1}` : `Site${i + 1}`} size="lg" />
      ))}
    </div>
  ),
};

/** The site's favicon has loaded (here a data: URL in place of the library's `/favicon.ico`). */
export const Favicon: Story = { parameters: { favicons: { [libraryOrigin]: libraryFavicon } } };

/** While the favicon loads: the letters, in the same box, so nothing moves when it comes. */
export const FaviconLoading: Story = {
  parameters: { favicons: faviconsFor({ urlsOf: (origin) => [`${origin}/favicon.ico`], load: () => new Promise<boolean>(() => undefined) }) },
};

/** The favicon doesn't load (missing, or not an image): the letters stay, with no broken image. */
export const FaviconFailing: Story = { parameters: { favicons: { [libraryOrigin]: brokenFavicon } } };
