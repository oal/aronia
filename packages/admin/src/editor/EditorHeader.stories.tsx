import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { changesets } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { useI18n } from "../i18n/i18n.js";
import type { SaveState } from "./session.js";
import { EditorHeader, type HeaderAction, type HeaderHolder } from "./EditorHeader.js";
import { SaveIndicator } from "./EntryEditor.js";

interface Props {
  layer: "shared" | "changeset" | "agent";
  primary: "entry" | "changeset" | "request";
  saving?: SaveState;
  others?: readonly HeaderHolder[];
  problems?: number | null;
  narrow?: boolean;
  variants?: boolean;
}

function Header({ layer, primary, saving = "saved", others = [], problems = null, narrow = false, variants = true }: Props) {
  const { t } = useI18n();
  const [on, setOn] = useState(false);
  const menu: HeaderAction[] = [
    { id: "check", label: t("problems.check"), icon: "alert" },
    { id: "checkpoint", label: t("editor.saveVersion"), icon: "history" },
    { id: "duplicate", label: t("content.action.duplicate"), icon: "copy" },
    { id: "unpublish", label: t("content.action.unpublish"), icon: "close", apart: true },
    { id: "discard", label: t("discard.open"), icon: "trash", danger: true, apart: true },
    { id: "delete", label: t("content.action.delete"), icon: "trash", danger: true, apart: true },
  ];
  const layers = {
    shared: { changeset: null, name: t("working.shared"), agent: false },
    changeset: { changeset: changesets.april, name: "April programme", agent: false },
    agent: { changeset: changesets.claude, name: "Claude · Kari Nilsen", agent: true },
  };
  return (
    <StoryRouter path="/entries/garden-talk">
      <div className="editor story-editor-header">
        <EditorHeader
          title={variants ? "Garden talk in April" : "Ingrid Berg"}
          typeName={variants ? "Event" : "Author"}
          layer={layers[layer]}
          save={<SaveIndicator state={saving} savedAt={new Date(Date.now() - 60_000).toISOString()} onRetry={() => undefined} />}
          translate={variants ? { on, onChange: setOn } : null}
          others={others}
          problems={problems}
          onProblems={() => undefined}
          onHistory={() => undefined}
          primary={{
            label: primary === "changeset" ? t("publish.changeset.open") : primary === "request" ? t("publish.request.open") : t("publish.entry.open"),
            icon: primary === "request" ? "review" : "check",
            onPress: () => undefined,
          }}
          menu={menu}
          onMenu={() => undefined}
          preview={narrow ? { open: false, onOpen: () => undefined } : null}
        />
      </div>
    </StoryRouter>
  );
}

/**
 * The entry editor's header: the title, the save state, History and the primary action, the rest in "…"; below it, quiet,
 * where edits go, the type, Translate, who else has the entry open and, at its end, how many problems the last check
 * found (a link to the Problems tab). In the editor the locale switcher sits after the type.
 */
const meta = {
  title: "Editor/Header",
  component: Header,
  args: { layer: "shared", primary: "entry" },
  parameters: { layout: "fullscreen" },
} satisfies Meta<typeof Header>;

export default meta;
type Story = StoryObj<typeof meta>;

/** In the shared draft: a neutral token, Publish… as the primary action. */
export const SharedDraft: Story = {};

/** In a changeset: its token in the changeset colour, the changeset's Publish…; saving. */
export const InAChangeset: Story = { args: { layer: "changeset", primary: "changeset", saving: "saving" } };

/** In an agent's changeset, with Claude and Nora in the entry; Request review for someone who can't publish. */
export const AgentAndOthers: Story = {
  args: {
    layer: "agent",
    primary: "request",
    others: [
      { key: "claude", name: "Kari Nilsen (Claude)", agent: true },
      { key: "nora", name: "Nora Berg", agent: false },
    ],
  },
};

/** After a check: three problems to fix, a link to the Problems tab; a write that didn't arrive. */
export const WithProblems: Story = { args: { problems: 3, saving: "unsaved" } };

/** The narrow arrangement: Preview opens the preview sheet. */
export const Narrow: Story = { args: { narrow: true }, globals: { viewport: { value: "tablet", isRotated: false } } };

/** An entry without variants: no Translate. */
export const NoVariants: Story = { args: { variants: false } };
