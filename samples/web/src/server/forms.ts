import { isAroniaError } from "@aronia-cms/client";
import { formStateOf, withRequest, type FormState } from "@aronia-cms/tanstack-start/server";
import { createServerFn } from "@tanstack/react-start";
import type { FormEntry } from "../aronia.gen";
import { isLocale, type Locale } from "../i18n";
import { cms } from "./cms";

/**
 * Reads a form whole, in the page's language (the preview stack's in preview). Null when the form isn't live there:
 * a form that isn't live draws nothing.
 */
export const loadForm = createServerFn({ method: "GET" })
  .validator((input: unknown): { id: string; locale: Locale } => {
    const { id, locale } = (input ?? {}) as { id?: unknown; locale?: unknown };
    if (typeof id !== "string" || !/^[0-9a-f-]{36}$/i.test(id) || typeof locale !== "string" || !isLocale(locale)) {
      throw new TypeError("loadForm needs a form id and one of the site's locales.");
    }
    return { id, locale };
  })
  .handler(({ data }): Promise<FormEntry | null> =>
    withRequest(cms, async (client) => {
      try {
        const form = await client.entry(data.id, { type: "form", locale: data.locale });
        // A form that isn't published in the page's language is unavailable: a fallback language doesn't count.
        return form.locale === data.locale ? form : null;
      } catch (error) {
        if (isAroniaError(error, "not_found")) return null;
        throw error;
      }
    }),
  );

/**
 * The state of one form on this page: the problems, kept answers or notice of a plain post drawn again, or the
 * sent state after the 303 (with both the sent cookie of this form and its copy and the `aronia_form` parameter).
 */
export const readFormState = createServerFn({ method: "GET" })
  .validator((input: unknown): { formId: string; instance: string } => {
    const { formId, instance } = (input ?? {}) as { formId?: unknown; instance?: unknown };
    if (typeof formId !== "string" || !/^[0-9a-f-]{36}$/i.test(formId)) throw new TypeError("readFormState needs a form id.");
    if (typeof instance !== "string" || !/^\d{1,3}$/.test(instance)) throw new TypeError("readFormState needs a form instance of one to three digits.");
    return { formId, instance };
  })
  .handler(({ data }): FormState | null => formStateOf(data.formId, data.instance));
