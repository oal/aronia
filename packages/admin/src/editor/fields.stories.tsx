// Covers: fields.tsx (every scalar editor builtins.ts registers), Form.tsx (the scratch form lays each field out through FormSections)
import type { Meta, StoryObj } from "@storybook/react-vite";
import { FieldStates, statesHost, type FieldStatesProps } from "../../testing/editorStory.js";
import { StoryRouter } from "../../testing/StoryRouter.js";

function Field(props: FieldStatesProps) {
  return (
    <StoryRouter path="/entries/sample">
      <FieldStates {...props} />
    </StoryRouter>
  );
}

/**
 * The scalar field editors (registered in builtins.ts), each in its four states: empty, filled, invalid (the core's
 * message under it, the field marked) and read-only. A required field's label has an asterisk (the legend above the form explains it); hints
 * come from the field's constraints. Editors hold no rules: the core's problems are what shows.
 */
const meta = {
  title: "Editor/Fields/Scalar",
  component: Field,
  parameters: { layout: "padded" },
} satisfies Meta<typeof Field>;

export default meta;
type Story = StoryObj<typeof meta>;

function story(props: FieldStatesProps): Story {
  return { args: props, parameters: { fakeHost: statesHost(props) } };
}

export const Text = story({ label: "Headline", field: { kind: "text", required: true, constraints: { maxLength: 120 } }, value: "Garden talk in April", problem: "Headline is required." });

export const MultiLineText = story({ label: "Summary", field: { kind: "text", multiLine: true, nullable: true }, value: "Bring your questions about spring planting: our gardener answers them over coffee.", problem: "Summary is longer than 300 characters." });

export const Color = story({ label: "Accent colour", field: { kind: "text", format: "color", nullable: true }, value: "#2f6f5e", problem: "Accent colour isn't a colour (#rrggbb)." });

export const Slug = story({ label: "Slug", field: { kind: "slug", required: true }, value: "garden-talk-in-april", problem: "Another page under Home has the slug garden-talk-in-april." });

export const WholeNumber = story({ label: "Seats", field: { kind: "number", nullable: true, constraints: { min: 1, max: 200 } }, value: 40, problem: "Seats must be at most 200." });

export const Decimal = story({ label: "Price", field: { kind: "decimal", nullable: true }, value: "120.50", problem: "Price must be at least 0." });

export const YesNo = story({ label: "Sign-up needed", field: { kind: "boolean" }, value: true, problem: "Sign-up needs a number of seats." });

export const DateOnly = story({ label: "Day", field: { kind: "date", required: true }, value: "2027-04-14", problem: "Day is required." });

export const Time = story({ label: "Doors open", field: { kind: "time", nullable: true }, value: "17:30", problem: "Doors open must be before the talk starts." });

export const Instant = story({ label: "Starts", field: { kind: "instant", required: true }, value: "2027-04-14T16:00:00Z", problem: "Starts is required." });

export const Enum = story({
  label: "Audience",
  field: { kind: "enum", enum: "Audience", default: "everyone" },
  value: "adults",
  problem: "Audience isn't one of the choices.",
  enums: [{ name: "Audience", values: ["everyone", "adults", "children"], labels: { everyone: "Everyone", adults: "Adults", children: "Children" } }],
});

export const List = story({ label: "Keywords", field: { kind: "list", item: { kind: "text" }, constraints: { maxItems: 5, unique: true } }, value: ["garden", "spring", "talk"], problem: "Keywords holds garden twice." });

export const Geo = story({ label: "Place on the map", field: { kind: "geo", nullable: true }, value: { lat: 59.9139, lng: 10.7522 }, problem: "Latitude must be between -90 and 90." });

export const JsonData = story({ label: "Extra data", field: { kind: "json", nullable: true }, value: { room: "B2", accessible: true }, problem: "Extra data must be an object." });
