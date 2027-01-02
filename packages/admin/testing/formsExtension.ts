// The Forms admin extension as the admin's tests, stories and demonstration load it: the host's config for the
// section, and the extension's own source module in place of the script the host serves.
import type { AdminExtension } from "@aronia-cms/admin-extensions";
import formsExtension from "@aronia-cms/forms-admin";
import type { AdminExtensionConfig } from "../src/config.js";
import { extensionLoader } from "../src/extensions/loader.js";

/** The section's title in each UI language, as Aronia.Forms's AddForms declares it. */
export const FORMS_TITLES: Readonly<Record<string, string>> = {
  en: "Forms",
  nb: "Skjema",
  da: "Formularer",
  sv: "Formulär",
  de: "Formulare",
  fr: "Formulaires",
};

/** The host's config for the Forms extension. */
export const FORMS_EXTENSION: AdminExtensionConfig = {
  name: "forms",
  api: 1,
  base: "/admin/static/ext/forms/",
  script: "index-forms.js",
  styles: [],
  editors: [],
  section: { titles: FORMS_TITLES, icon: "inbox", operations: ["forms.list"] },
};

/** The Forms extension's module: its default export declares the Forms section. */
export const FORMS_MODULE: AdminExtension = formsExtension;

const originalImportScript = extensionLoader.importScript;

/** Gives the extension loader the Forms source whenever the admin asks for the Forms extension's script. */
export function serveFormsExtension(): void {
  extensionLoader.importScript = async (url: string) => {
    if (url.startsWith(FORMS_EXTENSION.base)) return { default: FORMS_MODULE };
    return originalImportScript(url);
  };
}

/** Puts the loader's script import back as it was. */
export function restoreExtensionLoader(): void {
  extensionLoader.importScript = originalImportScript;
}
