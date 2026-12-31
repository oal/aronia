import type { Meta, StoryObj } from "@storybook/react-vite";
import type { Json } from "../../testing/fakeHost.js";
import { changesets, ids, libraryHost, people } from "../../testing/fixtures.js";
import { presentAt, withOthers } from "../../testing/live.js";
import { PresenceAvatars } from "./PresenceAvatars.js";

const at = (...present: Json[]) => ({ parameters: { fakeHost: withOthers(libraryHost(), { present }) } });
const claude = { ...people.kari, client: "Claude" };
const someone = (name: string) => ({ id: `${name.split(" ")[0]!.toLowerCase()}@example.com`, name });

/** Who else has an entry open, in the content tree, the lists and the editor's bar: at most three, and how many more. The names are in the title and for a screen reader. */
const meta = { title: "Components/Presence avatars", component: PresenceAvatars, args: { entry: ids.gardenTalk } } satisfies Meta<typeof PresenceAvatars>;

export default meta;
type Story = StoryObj<typeof meta>;

export const OnePerson: Story = at(presentAt(ids.gardenTalk, people.nora, { locale: "en" }));
export const FivePeople: Story = at(...["Nora Berg", "Kari Hansen", "Jonas Lie", "Sofie Dahl", "Emil Moen"].map((name) => presentAt(ids.gardenTalk, someone(name), { locale: "en" })));
/** Its spark, and in words whom it works for. */
export const AnAgent: Story = at(presentAt(ids.gardenTalk, claude, { locale: "en" }));
/** The words say which changeset it writes in. */
export const AnAgentInAChangeset: Story = at(presentAt(ids.gardenTalk, claude, { locale: "nb", changeset: changesets.claude }));
