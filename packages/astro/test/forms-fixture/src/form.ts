// The contact form the fake CMS serves in the fixture: one input of every built-in type, so the Astro components'
// markup can be checked against the contract (docs/spec/14-forms.md#accessibility-and-appearance).
export const FORM_ID = "0195f0e0-0000-7000-8000-000000000001";

const option = (key: string, label: string) => ({ key, type: "formOption", fields: { label } });

export const FORM = {
  id: FORM_ID,
  type: "form",
  locale: "en",
  sys: {
    site: "main", version: "1", status: "published", title: "Contact form", url: "/contact-form",
    alternates: {}, createdAt: "", updatedAt: "", publishedAt: "", firstPublishedAt: "", parent: null, requestedLocale: "en",
  },
  fields: {
    title: "Contact form",
    submitText: "Send",
    successMessage: "Thank you for your message.",
    successPage: null,
    retentionDays: null,
    inputs: [
      {
        key: "intro",
        type: "formRichTextInput",
        fields: {
          label: null,
          text: { type: "doc", attrs: { schemaVersion: 1 }, content: [{ type: "paragraph", content: [{ type: "text", text: "Tell us what you need." }] }] },
        },
      },
      { key: "name", type: "formShortTextInput", fields: { label: "Name", required: true, name: "name", minLength: 2, maxLength: 100 } },
      { key: "email", type: "formEmailInput", fields: { label: "Email", required: true, name: "email" } },
      { key: "phone", type: "formPhoneInput", fields: { label: "Phone", required: false, name: "phone" } },
      { key: "people", type: "formNumberInput", fields: { label: "People", required: false, name: "people", min: 1, max: 10 } },
      { key: "date", type: "formDateInput", fields: { label: "Date", required: false, name: "date", min: "2026-01-01", max: "2026-12-31" } },
      {
        key: "topic",
        type: "formChoiceInput",
        fields: { label: "Topic", required: true, helpText: "What is it about?", options: [option("order", "An order"), option("other", "Something else")] },
      },
      {
        key: "products",
        type: "formMultipleChoiceInput",
        fields: { label: "Products", required: false, options: [option("clothing", "Clothing"), option("books", "Books")] },
      },
      { key: "message", type: "formLongTextInput", fields: { label: "Message", required: false, name: "message", minLength: 1, maxLength: 1000 } },
      { key: "agree", type: "formCheckboxInput", fields: { label: "I agree that you may contact me by email.", required: true, name: "agree" } },
    ],
  },
};
