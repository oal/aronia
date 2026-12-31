// The Forms section for the demonstration's library world: the same made-up forms and submissions the stories show
// (testing/formsFixtures.ts), kept in memory for the life of the page. Reading, handling with Undo, deleting, spam and
// recipients all work offline.
import type { Handler, Json } from "../testing/fakeHost.js";
import { createFormsHost, formIds, formTypeDef, formsOperations, type FormsOptions } from "../testing/formsFixtures.js";

export { formTypeDef, formsOperations };

export function createDemoForms(options: FormsOptions = {}): Handler {
  return createFormsHost(options);
}

export function withFormType(manifest: Json): Json {
  const model = manifest as { [key: string]: Json };
  return { ...model, types: [...(model["types"] as Json[]), formTypeDef] };
}

/** The forms in the demonstration's directory, so each opens as an entry in the ordinary editor. */
export const demoFormEntries: readonly { id: string; title: string; deleted: boolean; successMessage: string }[] = [
  { id: formIds.contact, title: "Contact us", deleted: false, successMessage: "Thank you for your message. We answer by email." },
  { id: formIds.volunteer, title: "Volunteer signup", deleted: false, successMessage: "Thank you! We will be in touch." },
  { id: formIds.deleted, title: "Old contact form", deleted: true, successMessage: "Thank you for your message." },
];
