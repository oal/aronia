import type { Meta, StoryObj } from "@storybook/react-vite";
import { useMemo } from "react";
import { screen, userEvent, waitFor, within } from "storybook/test";
import { matchedHost, matchedIds, matchedManifest, matchedWorld, ordinaryManifest } from "../../../testing/matchedFixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { useI18n } from "../../i18n/i18n.js";
import { readForm } from "../../model/form.js";
import { PublishEntryDialog } from "../PublishEntry.js";

// Covers: PublishLanguages.tsx

/** The dialog of an entry in several languages, opened in English. */
function PublishPage({ locales, matched = false }: { locales: readonly string[]; matched?: boolean }) {
  const { lang } = useI18n();
  const model = useMemo(() => readForm((matched ? matchedManifest : ordinaryManifest()) as Parameters<typeof readForm>[0], lang), [lang, matched]);
  return (
    <StoryRouter path={`/entries/${matchedIds.checklist}`}>
      <PublishEntryDialog
        isOpen
        onOpenChange={() => undefined}
        target={{ entry: matchedIds.checklist }}
        site="main"
        model={model}
        type={model.types.get("checklist")!}
        title="Packing list"
        locales={locales}
        language="en"
        onReleased={() => undefined}
      />
    </StoryRouter>
  );
}

const meta: Meta<typeof PublishPage> = { title: "Editor/Languages to publish", component: PublishPage, args: { locales: ["en", "nb"] } };
export default meta;
type Story = StoryObj<typeof PublishPage>;

const hostOf = (options: Parameters<typeof matchedWorld>[0] = {}) => ({ fakeHost: matchedHost(matchedWorld({ ordinary: true, ...options })) });
const press = async (testId: string) => {
  const button = await within(await screen.findByTestId("publish-entry")).findByTestId<HTMLButtonElement>(testId);
  await waitFor(() => {
    if (button.disabled) throw new Error(`${testId} is still off`);
  });
  await userEvent.click(button);
};

/** Only the open language is ticked. The other says who edited it, and when. */
export const OpenLanguage: Story = { parameters: hostOf() };

/** Every language that can go out, ticked with one press. */
export const EveryReadyLanguage: Story = { parameters: hostOf(), play: () => press("publish-languages-ready") };

/** The fields all languages share go out with any of them, and the line names the languages on the site. */
export const SharedFields: Story = { parameters: hostOf({ shared: true }) };

/** Only the shared fields have changes, so no language can be ticked. */
export const OnlySharedFields: Story = { parameters: hostOf({ shared: true, drafted: [] }) };

/** One was never on the site and Kari has it open, one has changes to choose between. */
export const NotYetAndConflict: Story = {
  args: { locales: ["en", "nb", "sv"] },
  parameters: hostOf({ locales: ["en", "nb", "sv"], neverLive: ["nb"], leased: ["nb"], conflicts: ["sv"] }),
};

/** A matched list's languages enter a request together: each is named, and what is missing in the one that isn't ready. */
export const MatchedListForApproval: Story = {
  args: { matched: true },
  parameters: { fakeHost: matchedHost(matchedWorld({ missing: ["nb"] })) },
  play: () => press("publish-ask"),
};

/** Nothing ticked: the buttons are off, and a line says what to do. */
export const NoneTicked: Story = {
  parameters: hostOf(),
  play: async () => {
    const row = await within(await screen.findByTestId("publish-entry")).findByTestId("publish-language-en");
    await waitFor(() => {
      if (within(row).getByRole<HTMLInputElement>("checkbox").disabled) throw new Error("English is still being checked");
    });
    await userEvent.click(within(row).getByRole("checkbox"));
  },
};
