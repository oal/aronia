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

const reserved = new AroniaError({
  title: "The address is reserved",
  status: 422,
  code: "validation",
  reason: "addressReserved",
  detail: "'0195f3a2' would be at '/admin' in 'main' (en), which belongs to the CMS: it shares the host name www.example.com with the site.",
  hint: "Choose another address, or give the CMS a host name of its own (Aronia:Admin:Origin).",
  fix: null,
  errors: [{ pointer: "/fields/slug", code: "addressReserved", message: "'/admin' is reserved", entry: ids.springHours, locale: "en" }],
  extensions: { path: "/admin", reserved: "/admin", sharedHostName: "www.example.com" },
});

const errors = { invalid, route: routeTaken, reserved };

function Problems({ which }: { which: keyof typeof errors }) {
  return (
    <StoryRouter path={`/changesets/${changesets.newsletter}`}>
      <div className="story-narrow">
        <PublishProblems error={errors[which]} changeset={changesets.newsletter} />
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

/** An address the CMS has on the host name it shares with the site, in the page's own words. */
export const ReservedAddress: Story = { args: { which: "reserved" } };
