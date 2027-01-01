// Sending a form in place (docs/spec/14-forms.md#accessibility-and-appearance): every `form[data-aronia-form]`
// posts as JSON to its `action` (or `/__aronia/form`) and shows the answer without loading the page again. The page
// works without this script; it only adds sending in place. Nothing here needs an inline script.

import { newSubmissionId } from "./body.js";
import { summaryItemText } from "./context.js";
import { isLocalPath } from "./path.js";

type Answer = string | string[];
type Problems = Record<string, string>;

interface Sent {
  status: "sent";
  successMessage: string;
  successPage: string | null;
}

interface Invalid {
  status: "problems";
  problems: Problems;
}

interface Retry {
  status: "retry";
  message?: string;
}

const ANSWER = /^answers\[(.*)\]$/;
const LISTENING = "aroniaFormsListening";

/** The answers a form holds, from the `answers[<key>]` fields named by the form's markup. */
export function collectAnswers(form: HTMLFormElement): Record<string, Answer> {
  const values = new Map<string, string[]>();
  for (const element of Array.from(form.elements)) {
    if (!(element instanceof HTMLInputElement || element instanceof HTMLTextAreaElement || element instanceof HTMLSelectElement)) continue;
    const match = ANSWER.exec(element.name);
    if (!match || match[1] === undefined) continue;
    const key = match[1];
    if (element instanceof HTMLInputElement && (element.type === "checkbox" || element.type === "radio")) {
      if (!element.checked) continue;
      const list = values.get(key) ?? [];
      list.push(element.value);
      values.set(key, list);
    } else if (element instanceof HTMLSelectElement && element.multiple) {
      const list = values.get(key) ?? [];
      for (const option of Array.from(element.selectedOptions)) list.push(option.value);
      values.set(key, list);
    } else {
      values.set(key, [element.value]);
    }
  }
  // Without a prototype, so keys such as __proto__ stay ordinary answer keys.
  const answers: Record<string, Answer> = Object.create(null) as Record<string, Answer>;
  for (const [key, list] of values) answers[key] = list.length === 1 ? list[0]! : list;
  return answers;
}

function fieldValue(form: HTMLFormElement, name: string): string {
  const element = form.elements.namedItem(name);
  return element instanceof HTMLInputElement ? element.value : "";
}

function controlsOf(field: HTMLElement): HTMLElement[] {
  return Array.from(field.querySelectorAll<HTMLElement>("input:not([type=hidden]), textarea, select"));
}

/** A choice group's fieldset carries its help and error text; a single control carries its own. */
function describedOf(field: HTMLElement): HTMLElement[] {
  const group = field.querySelector<HTMLElement>("fieldset");
  return group ? [group] : controlsOf(field);
}

function withoutError(describedBy: string | null, errorId: string | undefined): string[] {
  return (describedBy ?? "").split(/\s+/).filter((id) => id.length > 0 && id !== errorId && !id.endsWith("-error"));
}

function clearProblems(form: HTMLFormElement): void {
  for (const old of Array.from(form.querySelectorAll(".aronia-form-errors, [data-aronia-error]"))) old.remove();
  for (const field of Array.from(form.querySelectorAll<HTMLElement>("[data-aronia-input]"))) {
    for (const control of describedOf(field)) {
      if (control instanceof HTMLInputElement && control.type === "checkbox" && control.required) control.setAttribute("aria-invalid", "false");
      else control.removeAttribute("aria-invalid");
      const ids = withoutError(control.getAttribute("aria-describedby"), field.dataset["aroniaErrorId"]);
      if (ids.length === 0) control.removeAttribute("aria-describedby");
      else control.setAttribute("aria-describedby", ids.join(" "));
    }
  }
}

function showNotice(form: HTMLFormElement, text: string): void {
  clearProblems(form);
  for (const old of Array.from(form.querySelectorAll(".aronia-form-notice"))) old.remove();
  const p = document.createElement("p");
  p.className = "aronia-form-notice";
  p.setAttribute("role", "alert");
  p.tabIndex = -1;
  p.textContent = text;
  // Before the first input's own part of the form: a site's markup may nest its inputs.
  let before: Element | null = form.querySelector("[data-aronia-input]");
  while (before !== null && before.parentElement !== form) before = before.parentElement;
  form.insertBefore(p, before);
  p.focus();
}

function showProblems(form: HTMLFormElement, problems: Problems): void {
  clearProblems(form);
  for (const old of Array.from(form.querySelectorAll(".aronia-form-notice"))) old.remove();
  const listed: { id: string; label: string; message: string }[] = [];
  const seen = new Set<string>();
  // In the form's order, whatever order the problems arrived in.
  for (const field of Array.from(form.querySelectorAll<HTMLElement>("[data-aronia-input]"))) {
    const key = field.dataset["aroniaInput"] ?? "";
    const message = Object.hasOwn(problems, key) ? problems[key] : undefined;
    if (!message) continue;
    seen.add(key);
    const errorId = field.dataset["aroniaErrorId"] ?? `${key}-error`;
    const p = document.createElement("p");
    p.className = "aronia-form-error";
    p.id = errorId;
    p.dataset["aroniaError"] = key;
    p.textContent = message;
    field.append(p);
    for (const control of describedOf(field)) {
      control.setAttribute("aria-invalid", "true");
      const ids = withoutError(control.getAttribute("aria-describedby"), errorId);
      if (!ids.includes(errorId)) ids.push(errorId);
      control.setAttribute("aria-describedby", ids.join(" "));
    }
    const first = controlsOf(field)[0];
    listed.push({ id: first?.id ?? "", label: field.dataset["aroniaLabel"] ?? key, message });
  }
  // A problem whose field has no matching element (a site's own markup left it out) is still listed, with its message.
  for (const [key, message] of Object.entries(problems)) {
    if (!seen.has(key)) listed.push({ id: "", label: "", message });
  }
  const summary = document.createElement("div");
  summary.className = "aronia-form-errors";
  summary.id = form.dataset["aroniaSummaryId"] ?? "";
  summary.setAttribute("role", "alert");
  summary.tabIndex = -1;
  const heading = document.createElement("p");
  heading.textContent = form.dataset["aroniaSummary"] ?? "";
  summary.append(heading);
  const list = document.createElement("ul");
  for (const item of listed) {
    const li = document.createElement("li");
    if (item.id) {
      const link = document.createElement("a");
      link.href = `#${item.id}`;
      link.textContent = summaryItemText(item.label, item.message);
      li.append(link);
    } else {
      li.textContent = summaryItemText(item.label, item.message);
    }
    list.append(li);
  }
  summary.append(list);
  form.insertBefore(summary, form.firstChild);
  summary.focus();
}

function replaceForm(form: HTMLFormElement, message: string): void {
  const p = document.createElement("p");
  p.className = "aronia-form-sent";
  p.setAttribute("role", "status");
  p.tabIndex = -1;
  p.textContent = message;
  form.replaceWith(p);
  p.focus();
}

function resetSending(form: HTMLFormElement, clearId = false): void {
  if (clearId) delete form.dataset["aroniaSubmissionId"];
  form.removeAttribute("aria-busy");
  const button = form.querySelector<HTMLButtonElement>("button[type=submit], button:not([type])");
  if (button) button.disabled = false;
}

/** Sends one form as JSON to its action and shows the answer in place. */
export async function sendForm(form: HTMLFormElement): Promise<void> {
  if (form.getAttribute("aria-busy") === "true") return;
  const button = form.querySelector<HTMLButtonElement>("button[type=submit], button:not([type])");
  const id = (form.dataset["aroniaSubmissionId"] ??= newSubmissionId());
  const payload = {
    id,
    form: fieldValue(form, "form"),
    locale: fieldValue(form, "locale"),
    page: fieldValue(form, "page"),
    instance: fieldValue(form, "instance"),
    answers: collectAnswers(form),
    hidden: fieldValue(form, "hidden"),
  };
  if (button) button.disabled = true;
  form.setAttribute("aria-busy", "true");
  let leaving = false;
  try {
    const response = await fetch(form.getAttribute("action") || form.dataset["aroniaEndpoint"] || "/__aronia/form", {
      method: "POST",
      headers: { "Content-Type": "application/json", Accept: "application/json" },
      credentials: "same-origin",
      body: JSON.stringify(payload),
    });
    let body: unknown = null;
    try {
      body = await response.json();
    } catch {
      body = null;
    }
    if (response.status === 200 && body && typeof body === "object" && (body as Sent).status === "sent") {
      const sent = body as Sent;
      if (typeof sent.successPage === "string" && isLocalPath(sent.successPage)) {
        // Keep the id and the disabled button while leaving, so a double click can't send twice. A back navigation
        // (pageshow with persisted) resets both for a new submission. Only a path on this site is followed.
        leaving = true;
        globalThis.location.assign(sent.successPage);
      } else {
        delete form.dataset["aroniaSubmissionId"];
        replaceForm(form, sent.successMessage ?? form.dataset["aroniaTryAgain"] ?? "");
      }
      return;
    }
    if (response.status === 422 && body && typeof body === "object" && (body as Invalid).status === "problems") {
      showProblems(form, (body as Invalid).problems ?? {});
      return;
    }
    if (response.status === 400 || response.status === 404 || response.status === 413) {
      showNotice(form, form.dataset["aroniaCannotSend"] || "");
      return;
    }
    const retry = body && typeof body === "object" ? (body as Retry).message : undefined;
    showNotice(form, retry || form.dataset["aroniaTryAgain"] || "");
  } catch {
    showNotice(form, form.dataset["aroniaTryAgain"] || "");
  } finally {
    if (!leaving) resetSending(form);
  }
}

/**
 * Listens for `submit` on the document and sends any `form[data-aronia-form]` in place. Safe to call more than once
 * (the listener is added once per document), and a no-op where there is no document.
 */
export function enhanceForms(): void {
  if (typeof document === "undefined" || typeof globalThis.addEventListener !== "function") return;
  if (document.documentElement.dataset[LISTENING] === "true") return;
  document.documentElement.dataset[LISTENING] = "true";
  document.addEventListener("submit", (event) => {
    if (event.defaultPrevented) return;
    const form = event.target;
    if (!(form instanceof HTMLFormElement) || !form.matches("form[data-aronia-form]")) return;
    event.preventDefault();
    void sendForm(form);
  });
  globalThis.addEventListener("pageshow", (event) => {
    if (!(event as PageTransitionEvent).persisted) return;
    for (const form of Array.from(document.querySelectorAll<HTMLFormElement>("form[data-aronia-form]"))) resetSending(form, true);
  });
}
