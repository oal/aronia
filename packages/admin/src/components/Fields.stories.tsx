import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { Label, Radio, RadioGroup, Text } from "react-aria-components";
import { useI18n } from "../i18n/i18n.js";
import { CheckboxField, InputError, SelectField, TextAreaField, TextInputField } from "./ui.js";

/** The fields together, as a form shows them, and the radio cards pages build from React Aria's RadioGroup. */
const meta = { title: "Building blocks/Fields" } satisfies Meta;

export default meta;
type Story = StoryObj<typeof meta>;

export const Overview: Story = {
  render: function Overview() {
    const [title, setTitle] = useState("Planning a spring garden");
    const [slug, setSlug] = useState("Spring garden!");
    const [summary, setSummary] = useState("");
    const [language, setLanguage] = useState<"en" | "nb">("en");
    const [notify, setNotify] = useState(true);
    return (
      <form className="story-form" onSubmit={(e) => e.preventDefault()}>
        <TextInputField label="Title" value={title} onChange={setTitle} />
        <TextInputField label="Slug" value={slug} onChange={setSlug} description="The last part of the page's address." errorMessage="Use lowercase letters, digits, hyphens (-) and underscores (_), starting and ending with a letter or digit." />
        <TextAreaField label="Summary" value={summary} onChange={setSummary} description="One or two sentences for lists and search results." />
        <SelectField
          label="Language"
          value={language}
          onChange={setLanguage}
          options={[
            { id: "en", label: "English" },
            { id: "nb", label: "Norsk bokmål" },
          ]}
        />
        <TextInputField label="Address" value="/garden/spring" onChange={() => {}} isDisabled />
        <CheckboxField isSelected={notify} onChange={setNotify}>
          Tell me when it publishes
        </CheckboxField>
      </form>
    );
  },
};

/** A field's own message, and the hidden version that keeps its room while something is typed. */
export const InputErrors: Story = {
  render: () => (
    <div className="story-form">
      <p className="field-label">Slug</p>
      <InputError id="slug-error">Use lowercase letters, digits, hyphens (-) and underscores (_), starting and ending with a letter or digit.</InputError>
      <p className="field-label">Date</p>
      <InputError held>Enter a date that exists, with day, month and year.</InputError>
    </div>
  ),
};

/** A choice among a few, each with a line that explains it (Settings' language, Discard's scope). */
export const RadioCards: Story = {
  render: function RadioCards() {
    const { t } = useI18n();
    const [value, setValue] = useState("browser");
    return (
      <RadioGroup className="radio-group story-form" value={value} onChange={setValue}>
        <Label className="field-label">{t("nav.settings")}</Label>
        <Radio value="browser" className="radio-card">
          <span className="radio-dot" aria-hidden="true" />
          <span className="radio-text">
            <span className="radio-label">Follow the browser</span>
            <Text slot="description" className="radio-description">
              English or Norwegian, whichever your browser prefers.
            </Text>
          </span>
        </Radio>
        <Radio value="en" className="radio-card">
          <span className="radio-dot" aria-hidden="true" />
          <span className="radio-text">
            <span className="radio-label">English</span>
          </span>
        </Radio>
        <Radio value="nb" className="radio-card" isDisabled>
          <span className="radio-dot" aria-hidden="true" />
          <span className="radio-text">
            <span className="radio-label">Norsk bokmål</span>
            <Text slot="description" className="radio-description">
              Not shipped by this host.
            </Text>
          </span>
        </Radio>
      </RadioGroup>
    );
  },
};
