import type { Meta, StoryObj } from "@storybook/react-vite";
import { AroniaError } from "@aronia-cms/client";
import { changesetHost, changesets, ids } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { PublishProblems } from "./PublishProblems.js";

const invalid = new AroniaError({
  title: "Not valid",
  status: 422,
  code: "validation",
  reason: "invalidContent",
  detail: "Two entries can't be published as they are.",
  hint: "Fix the fields named below, then try again.",
  fix: null,
  errors: [
    { pointer: "/fields/slug", code: "requiredMissing", message: "Slug is required to publish.", entry: ids.springHours, locale: "nb" },
    { pointer: "/fields/summary", code: "maxLength", message: "Summary is longer than 300 characters.", entry: ids.gardenTalk, locale: "en" },
  ],
});

const routeTaken = new AroniaError({
  title: "Address taken",
  status: 409,
  code: "conflict",
  reason: "routeTaken",
  detail: "Another page already has the address /news/spring-opening-hours in English.",
  hint: "Change the slug, or move one of the pages.",
  fix: null,
  errors: [],
});

function Problems({ which }: { which: "invalid" | "route" }) {
  return (
    <StoryRouter path={`/changesets/${changesets.newsletter}`}>
      <div className="story-narrow">
        <PublishProblems error={which === "invalid" ? invalid : routeTaken} changeset={changesets.newsletter} />
      </div>
    </StoryRouter>
  );
}

/**
 * Why publishing was refused, as the core said it: its title and detail, and for invalid content each problem with
 * the entry's title, the field's label and the language, linked to the editor there.
 */
const meta = {
  title: "Changesets/Publish problems",
  component: Problems,
  args: { which: "invalid" },
  parameters: { fakeHost: changesetHost(changesets.newsletter) },
} satisfies Meta<typeof Problems>;

export default meta;
type Story = StoryObj<typeof meta>;

export const InvalidContent: Story = {};

export const OtherRefusal: Story = { args: { which: "route" } };
