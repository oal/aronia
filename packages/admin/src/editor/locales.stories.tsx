import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, userEvent, within } from "storybook/test";
import { useState } from "react";
import { ScratchForm, formHost, type Scratch } from "../../testing/editorStory.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { AddLocaleDialog, LocaleSwitcher } from "./locales.js";

const scratch: Scratch = { fields: [{ key: "title", kind: "text", label: "Title", required: true, localized: true }], values: { title: "Garden talk in April" }, localized: true };

function Locales({ adding, missing = false }: { adding: boolean; missing?: boolean }) {
  const [locale, setLocale] = useState<string | null>(adding ? "sv" : null);
  return (
    <StoryRouter path="/entries/sample">
      <ScratchForm scratch={scratch}>
        {({ session, target }) => (
          <div className="editor-sub">
            <LocaleSwitcher
              target={target}
              statuses={[
                { locale: "en", status: "changed" },
                { locale: "nb", status: "published" },
                { locale: "sv", status: null },
              ]}
              {...(missing ? { missing: new Map([["nb", 1]]) } : {})}
              canAdd
              onAdd={setLocale}
            />
            <AddLocaleDialog locale={locale} onClose={() => setLocale(null)} target={target} session={session} existing={["en", "nb"]} />
          </div>
        )}
      </ScratchForm>
    </StoryRouter>
  );
}

/**
 * The locale switcher in the header's second row: each variant with its status, and the site's locales the entry has no
 * variant in yet, each with Add. Add locale makes the variant, empty or copied from one the entry has
 * (entries.addLocale), and opens it.
 */
const meta = {
  title: "Editor/Locales",
  component: Locales,
  args: { adding: false },
  parameters: { fakeHost: formHost(scratch) },
} satisfies Meta<typeof Locales>;

export default meta;
type Story = StoryObj<typeof meta>;

/** The switcher (open it for the variants and Add). */
export const Switcher: Story = {};

/** Add locale: Swedish, empty or copied from English or Norwegian. */
export const AddLocale: Story = { args: { adding: true } };

/** A language whose matched-list text is missing is marked in the menu, and heard by a screen reader. */
export const MissingTexts: Story = {
  args: { missing: true },
  play: async () => {
    const body = within(document.body);
    await userEvent.click(await body.findByTestId("locale-switcher"));
    await expect(await body.findByTestId("locale-missing-nb")).toBeTruthy();
  },
};
