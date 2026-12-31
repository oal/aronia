// The form elements on a page rendered by Aronia.Forms.Razor (docs/spec/14-forms.md#forms): every
// form[data-aronia-form] posts as JSON to /__aronia/form and shows the answer in place, without loading the page
// again. The page works without this script; this only adds sending in place. No inline script is needed.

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

function newId(): string {
  const cryptoApi = globalThis.crypto;
  if (cryptoApi && typeof cryptoApi.randomUUID === "function") return cryptoApi.randomUUID();
  // A fallback for an older browser: a version 4 UUID from random bytes.
  const bytes = new Uint8Array(16);
  if (cryptoApi && typeof cryptoApi.getRandomValues === "function") cryptoApi.getRandomValues(bytes);
  else for (let i = 0; i < 16; i++) bytes[i] = Math.floor(Math.random() * 256);
  bytes[6] = ((bytes[6] ?? 0) & 0x0f) | 0x40;
  bytes[8] = ((bytes[8] ?? 0) & 0x3f) | 0x80;
  const hex = [...bytes].map((b) => b.toString(16).padStart(2, "0")).join("");
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`;
}

function collect(form: HTMLFormElement): Record<string, Answer> {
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
  const answers: Record<string, Answer> = {};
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
  form.insertBefore(p, form.querySelector("[data-aronia-input]"));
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
    const message = problems[key];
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
      link.textContent = `${item.label}: ${item.message}`;
      li.append(link);
    } else {
      li.textContent = item.message;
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

async function send(form: HTMLFormElement): Promise<void> {
  if (form.getAttribute("aria-busy") === "true") return;
  const button = form.querySelector<HTMLButtonElement>("button[type=submit], button:not([type])");
  const id = (form.dataset["aroniaSubmissionId"] ??= newId());
  const payload = {
    id,
    form: fieldValue(form, "form"),
    locale: fieldValue(form, "locale"),
    page: fieldValue(form, "page"),
    instance: fieldValue(form, "instance"),
    answers: collect(form),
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
      if (sent.successPage) {
        // Keep the id and the disabled button while leaving, so a double click can't send twice. A back navigation
        // (pageshow with persisted) resets both for a new submission.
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

// One listener on the document, so a form added after the script runs works too. A script tag is loaded once.
if (document.documentElement.dataset["aroniaFormsListening"] !== "true") {
  document.documentElement.dataset["aroniaFormsListening"] = "true";
  document.addEventListener("submit", (event) => {
    if (event.defaultPrevented) return;
    const form = event.target;
    if (!(form instanceof HTMLFormElement) || !form.matches("form[data-aronia-form]")) return;
    event.preventDefault();
    void send(form);
  });
  globalThis.addEventListener("pageshow", (event) => {
    if (!event.persisted) return;
    for (const form of Array.from(document.querySelectorAll<HTMLFormElement>("form[data-aronia-form]"))) resetSending(form, true);
  });
}
