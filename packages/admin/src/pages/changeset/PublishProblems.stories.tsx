import type { Meta, StoryObj } from "@storybook/react-vite";
import { AroniaError } from "@aronia-cms/client";
import { accessOf, type Call } from "../../../testing/fakeHost.js";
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

const loop = new AroniaError({
  title: "The changeset's moves make a loop of pages",
  status: 422,
  code: "validation",
  reason: "treeCycle",
  detail: `The changeset puts '${ids.board}' under '${ids.about}', which would itself be under '${ids.board}' once it publishes, so the page would be its own ancestor.`,
  hint: "In the changeset, move one of these pages out of the loop, under a page that isn't one of them or below them (entries.move with the changeset).",
  fix: null,
  errors: [{ pointer: "/parent", code: "treeCycle", message: "The parent is in the page's subtree", entry: ids.board }],
  extensions: {
    pages: [
      { entry: ids.board, type: "landingPage", title: "Board members" },
      { entry: ids.about, type: "landingPage", title: "About us" },
    ],
    acrossLayers: true,
  },
});

const incomplete = new AroniaError({
  title: "The entry can't be published",
  status: 422,
  code: "validation",
  reason: "requiredMissing",
  detail: "Label is required to publish in 'nb'.",
  hint: "Set the fields listed in 'errors' on the draft, then publish again.",
  fix: {
    operation: "changesets.removeEntry",
    input: { changeset: changesets.newsletter, entry: ids.gardenTalk, parts: ["nb"] },
  },
  errors: [{ pointer: "/fields/inputs/0/fields/label", code: "requiredMissing", message: "Label is required to publish in 'nb'.", entry: ids.gardenTalk, locale: "nb" }],
});

const targetLanguage = new AroniaError({
  title: "The entry can't be published",
  status: 422,
  code: "validation",
  reason: "targetLanguageMissing",
  detail: `'/fields/form' of '${ids.gardenTalk}' points to '${ids.springHours}', which has no 'nb' variant.`,
  hint: "Add the language to the referenced entry with entries.addLocale. The variant doesn't have to be published.",
  fix: { operation: "entries.addLocale", input: { entry: ids.springHours, locale: "nb" } },
  errors: [{ pointer: "/fields/form", code: "targetLanguageMissing", message: `'/fields/form' points to '${ids.springHours}', which has no 'nb' variant`, entry: ids.gardenTalk, locale: "nb", target: ids.springHours }],
});

const errors = { loop, invalid, route: routeTaken, reserved, incomplete, targetLanguage };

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

/** Pages that would be under each other: the changeset's moves and the published tree make a loop. */
export const LoopOfPages: Story = { args: { which: "loop" } };

/** An address the CMS has on the host name it shares with the site, in the page's own words. */
export const ReservedAddress: Story = { args: { which: "reserved" } };

/** An incomplete language stops a matched list's request: the core's fix offers to take that language out. */
export const IncompleteLanguage: Story = { args: { which: "incomplete" } };

/** A page needs a form in a language it lacks: the refusal names the form and offers to add the language to it. */
export const TargetLanguageMissing: Story = {
  args: { which: "targetLanguage" },
  parameters: {
    fakeHost: (call: Call) => {
      const path = new URL(call.path, "https://cms.example.com").pathname;
      if (path === "/api/authoring/v1/access") return { status: 200, body: accessOf({ operations: ["access.mine", "schema.get", "sites.list", "entries.get", "entries.addLocale", "changesets.get", "changesets.list"] }) };
      if (path === `/api/authoring/v1/entries/${ids.gardenTalk}`) {
        return {
          status: 200,
          body: {
            id: ids.gardenTalk, type: "eventPage", locale: "en",
            sys: { site: "main", version: null, revision: 2, status: "changed", title: "Garden talk in April", url: "/garden-talk-in-april", locales: ["en", "nb"], createdAt: "2026-11-29T09:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: null, firstPublishedAt: null, parent: null, leases: [] },
            fields: {},
          },
        };
      }
      if (path === `/api/authoring/v1/entries/${ids.springHours}`) {
        return {
          status: 200,
          body: {
            id: ids.springHours, type: "form", locale: "en",
            sys: { site: "main", version: null, revision: 2, status: "unpublished", title: "Contact form", url: null, locales: ["en"], createdAt: "2026-11-29T09:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: null, firstPublishedAt: null, parent: null, leases: [] },
            fields: {},
          },
        };
      }
      return changesetHost(changesets.newsletter)(call);
    },
  },
};
