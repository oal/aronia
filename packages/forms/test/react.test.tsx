// @vitest-environment happy-dom
// The React components and the send-in-place script: markup, accessibility (axe), the script's send, errors,
// retries, custom input markup, whole-form replacement, and a keyboard-only pass.

import { renderToStaticMarkup } from "react-dom/server";
import { cleanup, fireEvent, render, waitFor } from "@testing-library/react";
import { userEvent } from "@testing-library/user-event";
import axe from "axe-core";
import { afterEach, describe, expect, it, vi } from "vitest";
import { autocompleteFor, type FormEntry, type FormInput } from "../src/index.js";
import { Form, type FormInputComponentProps, type ReactFormContext } from "../src/react.js";

const FORM_ID = "0195f0e0-0000-7000-8000-000000000001";
const option = (key: string, label: string) => ({ key, type: "formOption" as const, fields: { label } });

const inputs: FormInput[] = [
  { key: "name", type: "formShortTextInput", fields: { label: "Your name", helpText: null, required: true, name: "name", minLength: null, maxLength: null } },
  { key: "email", type: "formEmailInput", fields: { label: "Email", helpText: "We answer at this address.", required: true, name: "email" } },
  { key: "phone", type: "formPhoneInput", fields: { label: "Phone", helpText: null, required: false, name: null } },
  { key: "count", type: "formNumberInput", fields: { label: "Count", helpText: null, required: false, name: null, min: 1, max: 10 } },
  { key: "when", type: "formDateInput", fields: { label: "When", helpText: null, required: false, name: null, min: "2026-01-01", max: "2026-12-31" } },
  {
    key: "topic", type: "formChoiceInput",
    fields: { label: "What is it about?", helpText: "Pick one.", required: true, name: "topic", options: [option("order", "An order"), option("repair", "A repair")] },
  },
  {
    key: "products", type: "formMultipleChoiceInput",
    fields: { label: "What is it about?", helpText: "Choose all that fit.", required: true, name: "products", options: [option("clothing", "Clothing"), option("equipment", "Equipment")] },
  },
  { key: "message", type: "formLongTextInput", fields: { label: "Message", helpText: null, required: true, name: "message", minLength: null, maxLength: null } },
  { key: "agree", type: "formCheckboxInput", fields: { label: "I agree that you may contact me by email.", helpText: null, required: true, name: "agree" } },
];

const formEntry: FormEntry = {
  id: FORM_ID,
  type: "form",
  locale: "en",
  sys: { status: "published", title: "Contact us", url: null },
  fields: {
    title: "Contact us",
    inputs,
    submitText: "Send",
    successMessage: "Thank you for your message.",
    successPage: null,
    retentionDays: null,
  },
};

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
  document.body.innerHTML = "";
});

async function axeViolations(): Promise<string[]> {
  const results = await axe.run(document.body, {
    iframes: false,
    rules: { "color-contrast": { enabled: false } },
    resultTypes: ["violations"],
  });
  return results.violations.map((v) => `${v.id} (${v.impact ?? "?"}): ${v.help}: ${v.nodes.map((n) => n.target.join(" ")).join(", ")}`);
}

const wait = () => new Promise((resolve) => setTimeout(resolve, 10));

describe("Form markup", () => {
  it("draws every input type, unstyled and accessible, with the semantic classes", () => {
    const { container } = render(<Form value={formEntry} locale="en" page="/contact" />);
    const wrapper = container.querySelector("div.aronia-form")!;
    expect(wrapper).not.toBeNull();
    const form = wrapper.querySelector("form.aronia-form-form")!;
    expect(form.getAttribute("method")).toBe("post");
    expect(form.getAttribute("action")).toBe("/__aronia/form");
    expect(form.hasAttribute("novalidate")).toBe(true);
    expect(form.getAttribute("data-aronia-form")).toBe("");
    expect(form.getAttribute("data-aronia-endpoint")).toBe("/__aronia/form");
    expect(form.getAttribute("data-aronia-try-again")).toBe("Something went wrong. Your answers are still here. Please try again.");
    expect(form.getAttribute("data-aronia-cannot-send")).toBe("The form could not be sent. Please check the page and try again.");
    expect(form.getAttribute("data-aronia-summary")).toBe("There are problems with your answers.");
    expect(form.getAttribute("data-aronia-summary-id")).toBe(`aronia-form-${FORM_ID.replaceAll("-", "")}-0-errors`);
    expect([...form.querySelectorAll('input[type="hidden"]')].map((i) => [i.getAttribute("name"), i.getAttribute("value")])).toEqual([
      ["form", FORM_ID], ["locale", "en"], ["page", "/contact"], ["instance", "0"],
    ]);
    // The honeypot is out of the way of screen readers, keyboards and password managers.
    const protection = form.querySelector(".aronia-form-protection")!;
    expect(protection.getAttribute("aria-hidden")).toBe("true");
    expect(protection.hasAttribute("hidden")).toBe(true);
    const honeypot = protection.querySelector("input")!;
    expect(honeypot.getAttribute("name")).toBe("hidden");
    expect(honeypot.getAttribute("tabindex")).toBe("-1");
    expect(honeypot.getAttribute("autocomplete")).toBe("off");
    expect(honeypot.getAttribute("aria-hidden")).toBe("true");

    const id = (index: number) => `aronia-form-${FORM_ID.replaceAll("-", "")}-0-${index}`;
    expect(form.querySelector(`#${id(0)}`)!.getAttribute("type")).toBe("text");
    expect(form.querySelector(`#${id(0)}`)!.getAttribute("required")).toBe("");
    expect(form.querySelector(`#${id(0)}`)!.getAttribute("autocomplete")).toBe("name");
    expect(form.querySelector(`label[for="${id(0)}"]`)!.textContent).toBe("Your name Required");
    expect(form.querySelector(`label[for="${id(0)}"] .aronia-form-required`)!.getAttribute("aria-hidden")).toBe("true");

    const email = form.querySelector(`#${id(1)}`)!;
    expect(email.getAttribute("type")).toBe("email");
    expect(email.getAttribute("inputmode")).toBe("email");
    expect(email.getAttribute("autocomplete")).toBe("email");
    expect(email.getAttribute("maxlength")).toBe("254");
    expect(email.getAttribute("aria-describedby")).toBe(`${id(1)}-help`);
    expect(form.querySelector(`#${id(1)}-help`)!.textContent).toBe("We answer at this address.");
    expect(form.querySelector(`#${id(1)}-help`)!.className).toBe("aronia-form-help");
    expect(form.querySelector(`#${id(2)}`)!.getAttribute("type")).toBe("tel");
    expect(form.querySelector(`#${id(2)}`)!.getAttribute("autocomplete")).toBe("tel");
    expect(form.querySelector(`#${id(2)}`)!.getAttribute("inputmode")).toBe("tel");
    expect(form.querySelector(`#${id(2)}`)!.getAttribute("maxlength")).toBe("32");
    // An unknown name gets no autocomplete attribute at all, not "off" (the date input has no name).
    expect(form.querySelector(`#${id(4)}`)!.getAttribute("type")).toBe("date");
    expect(form.querySelector(`#${id(4)}`)!.getAttribute("min")).toBe("2026-01-01");
    expect(form.querySelector(`#${id(4)}`)!.getAttribute("max")).toBe("2026-12-31");
    expect(form.querySelector(`#${id(4)}`)!.getAttribute("autocomplete")).toBeNull();

    const topic = form.querySelector(`#${id(5)}-group`)!;
    expect(topic.tagName).toBe("FIELDSET");
    expect(topic.getAttribute("role")).toBe("radiogroup");
    expect(topic.getAttribute("aria-required")).toBe("true");
    expect(topic.getAttribute("aria-describedby")).toBe(`${id(5)}-help`);
    expect(topic.querySelector("legend")!.textContent).toBe("What is it about? Required");
    expect(topic.querySelector("legend .aronia-form-required")!.getAttribute("aria-hidden")).toBe("true");
    expect([...topic.querySelectorAll('input[type="radio"]')].map((i) => [i.getAttribute("id"), i.getAttribute("value")])).toEqual([[id(5), "order"], [`${id(5)}-1`, "repair"]]);
    expect(topic.querySelector("#" + id(5))!.getAttribute("aria-describedby")).toBeNull();

    const products = form.querySelector(`#${id(6)}-group`)!;
    expect(products.tagName).toBe("FIELDSET");
    expect(products.hasAttribute("aria-required")).toBe(false);
    expect(products.querySelector("legend")!.textContent).toBe("What is it about? Required");
    expect(products.querySelector("legend .aronia-form-required")!.getAttribute("aria-hidden")).toBeNull();
    expect([...products.querySelectorAll('input[type="checkbox"]')].map((i) => i.getAttribute("value"))).toEqual(["clothing", "equipment"]);

    const message = form.querySelector(`#${id(7)}`)!;
    expect(message.tagName).toBe("TEXTAREA");
    expect(message.getAttribute("rows")).toBe("5");
    expect(message.getAttribute("autocomplete")).toBeNull();

    const agree = form.querySelector(`#${id(8)}`)!;
    expect(agree.getAttribute("type")).toBe("checkbox");
    expect(agree.getAttribute("value")).toBe("true");
    expect(agree.getAttribute("required")).toBe("");
    expect(agree.getAttribute("aria-invalid")).toBe("false");
    expect(form.querySelector("button[type=submit]")!.textContent).toBe("Send");
    expect(container.querySelectorAll(".aronia-form-field")).toHaveLength(inputs.length);
    // No inline script and no forms.js tag: the React bundle carries the script.
    expect(container.querySelector("script")).toBeNull();
    // Every id is unique.
    const ids = [...container.querySelectorAll("[id]")].map((e) => e.id);
    expect(new Set(ids).size).toBe(ids.length);
  });

  it("draws rich text between the inputs and lets a site replace one input or the whole form", () => {
    const withText: FormEntry = {
      ...formEntry,
      fields: {
        ...formEntry.fields!,
        inputs: [
          { key: "intro", type: "formRichTextInput", fields: { text: { type: "doc", attrs: { schemaVersion: 1 }, content: [{ type: "paragraph", content: [{ type: "text", text: "Write to us.", marks: [] }] }] } } },
          ...inputs,
        ],
      },
    };
    const { container, unmount } = render(<Form value={withText} locale="en" page="/contact" />);
    const intro = container.querySelector(".aronia-form-field.aronia-form-text")!;
    expect(intro.getAttribute("data-aronia-input")).toBe("intro");
    expect(intro.textContent).toBe("Write to us.");
    expect(intro.querySelector(".aronia-form-text")).not.toBeNull();
    expect(intro.querySelector(".aronia-form-error")).toBeNull();
    unmount();

    const custom = (props: FormInputComponentProps) => <p className="my-email" data-key={props.field.key} data-error={props.field.error ?? ""}>Email: {props.field.label}</p>;
    const rendered = render(<Form value={formEntry} locale="en" page="/contact" components={{ formEmailInput: custom }} state={{ problems: { email: "Bad email." } }} />);
    expect(rendered.container.querySelector(".my-email")!.textContent).toBe("Email: Email");
    expect(rendered.container.querySelector(".my-email")!.getAttribute("data-error")).toBe("Bad email.");
    // The error text is still drawn beside the site's own markup.
    const wrapper = rendered.container.querySelector('[data-aronia-input="email"]')!;
    expect(wrapper.querySelector(".aronia-form-error")!.textContent).toBe("Bad email.");
    expect(rendered.container.querySelector('input[type="email"]')).toBeNull();
    rendered.unmount();

    let seen: ReactFormContext | null = null;
    const whole = render(
      <Form value={formEntry} locale="en" page="/contact">
        {(context) => {
          seen = context;
          return (
            <form {...context.formAttributes}>
              {context.hiddenFields.map((h) => <input key={h.name} type="hidden" name={h.name} value={h.value} />)}
              {context.honeypot}
              <div {...context.fieldAttributes("email")} data-custom="true">
                <label htmlFor={context.idOf("email")}>Custom email</label>
                <input id={context.idOf("email")} name={context.nameOf("email")} />
              </div>
              <button type="submit">{context.submitText}</button>
            </form>
          );
        }}
      </Form>,
    );
    expect(seen).not.toBeNull();
    expect(seen!.fields.length).toBe(inputs.length);
    // A whole-form site gets the honeypot ready to render.
    expect(seen!.honeypot).not.toBeNull();
    const protection = whole.container.querySelector(".aronia-form-protection")!;
    expect(protection.getAttribute("aria-hidden")).toBe("true");
    expect(protection.hasAttribute("hidden")).toBe(true);
    expect(protection.querySelector('input[name="hidden"]')!.getAttribute("tabindex")).toBe("-1");
    expect(whole.container.querySelector("[data-custom]")!.getAttribute("data-aronia-label")).toBe("Email");
    expect(whole.container.querySelector("[data-custom]")!.getAttribute("data-aronia-error-id")).toBe(`aronia-form-${FORM_ID.replaceAll("-", "")}-0-1-error`);
    expect(whole.container.querySelector('input[name="answers[email]"]')).not.toBeNull();
    expect(whole.container.querySelector(".aronia-form-field")).toBeNull();
  });

  it("draws nothing for a form that isn't live: a stub, a draft or null", () => {
    const stub: FormEntry = { id: FORM_ID, type: "form", sys: { title: "Contact us", url: null, locale: null } };
    const draft: FormEntry = { ...formEntry, sys: { ...formEntry.sys!, status: "draft" } };
    expect(render(<Form value={null} />).container.innerHTML).toBe("");
    expect(render(<Form />).container.innerHTML).toBe("");
    expect(render(<Form value={stub} />).container.innerHTML).toBe("");
    expect(render(<Form value={draft} />).container.innerHTML).toBe("");
  });

  it("draws the preview note, kept answers, problems in form order and the sent message", () => {
    const preview = render(<Form value={formEntry} locale="en" page="/contact" preview />);
    expect(preview.container.querySelector(".aronia-form-preview")!.getAttribute("role")).toBe("note");
    expect(preview.container.querySelector(".aronia-form-preview")!.textContent).toBe("Preview: nothing is sent or stored.");
    expect(preview.container.querySelector("form")).not.toBeNull();
    preview.unmount();

    const problems = render(
      <Form
        value={formEntry}
        locale="en"
        page="/contact"
        state={{
          answers: { name: "Ada", email: "bad", topic: "order", products: ["clothing"], agree: "true" },
          problems: { email: "Enter a valid email address.", topic: "Choose one of the options.", agree: "You must tick this box." },
        }}
      />,
    );
    const form = problems.container.querySelector("form")!;
    const summary = form.querySelector(".aronia-form-errors")!;
    const firstField = form.querySelector("[data-aronia-input]")!;
    expect(summary.compareDocumentPosition(firstField) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(summary.className).toBe("aronia-form-errors");
    expect(summary.getAttribute("role")).toBe("alert");
    expect(summary.getAttribute("tabindex")).toBe("-1");
    expect(document.activeElement).toBe(summary);
    expect(summary.querySelector("p")!.textContent).toBe("There are problems with your answers.");
    expect([...summary.querySelectorAll("li a")].map((a) => a.textContent)).toEqual([
      "Email: Enter a valid email address.",
      "What is it about? Choose one of the options.",
      "I agree that you may contact me by email. You must tick this box.",
    ]);
    const email = problems.container.querySelector('input[type="email"]')!;
    expect(email.getAttribute("value")).toBe("bad");
    expect(email.getAttribute("aria-invalid")).toBe("true");
    expect(email.getAttribute("aria-describedby")).toBe(`${email.id}-help ${email.id}-error`);
    expect(problems.container.querySelector(`#${email.id}-error`)!.textContent).toBe("Enter a valid email address.");
    const name = problems.container.querySelector('input[type="text"][name="answers[name]"]')!;
    expect(name.getAttribute("value")).toBe("Ada");
    expect(name.getAttribute("aria-invalid")).toBeNull();
    expect(name.getAttribute("aria-describedby")).toBeNull();
    const topic = problems.container.querySelector('[role="radiogroup"]')!;
    expect(topic.getAttribute("aria-invalid")).toBe("true");
    expect(topic.getAttribute("aria-describedby")).toBe(`${email.id.replace(/-1$/, "-5")}-help ${email.id.replace(/-1$/, "-5")}-error`);
    expect(topic.querySelector('input[value="order"]')!.hasAttribute("checked")).toBe(true);
    const agree = problems.container.querySelector('input[type="checkbox"][name="answers[agree]"]')!;
    expect(agree.getAttribute("aria-invalid")).toBe("true");
    expect(agree.hasAttribute("checked")).toBe(true);
    expect(problems.container.querySelector('input[type="checkbox"][name="answers[products]"][value="clothing"]')!.hasAttribute("checked")).toBe(true);
    problems.unmount();

    const notice = render(<Form value={formEntry} locale="en" page="/contact" state={{ notice: true, answers: { name: "Ada" } }} />);
    const alert = notice.container.querySelector(".aronia-form-notice")!;
    expect(alert.getAttribute("role")).toBe("alert");
    expect(alert.getAttribute("tabindex")).toBe("-1");
    expect(document.activeElement).toBe(alert);
    expect(alert.textContent).toBe("Something went wrong. Your answers are still here. Please try again.");
    expect(notice.container.querySelector('input[name="answers[name]"]')!.getAttribute("value")).toBe("Ada");
    notice.unmount();

    const sent = render(<Form value={formEntry} locale="en" page="/contact" state={{ sent: true }} />);
    const message = sent.container.querySelector(".aronia-form-sent")!;
    expect(message.getAttribute("role")).toBe("status");
    expect(message.getAttribute("tabindex")).toBe("-1");
    expect(document.activeElement).toBe(message);
    expect(message.textContent).toBe("Thank you for your message.");
    expect(sent.container.querySelector("form")).toBeNull();
  });

  it("writes autofocus and tabindex=-1 in the server markup for the summary, notice and sent message", () => {
    const withProblems = renderToStaticMarkup(<Form value={formEntry} locale="en" page="/contact" state={{ problems: { email: "Bad." } }} />);
    expect(withProblems).toMatch(/<div id="[^"]+-errors" class="aronia-form-errors" role="alert" tabindex="-1" autofocus="">/);
    const withNotice = renderToStaticMarkup(<Form value={formEntry} locale="en" page="/contact" state={{ notice: true }} />);
    expect(withNotice).toMatch(/<p class="aronia-form-notice" role="alert" tabindex="-1" autofocus="">/);
    const sentMarkup = renderToStaticMarkup(<Form value={formEntry} locale="en" page="/contact" state={{ sent: true }} />);
    expect(sentMarkup).toMatch(/<p class="aronia-form-sent" role="status" tabindex="-1" autofocus="">/);
  });

  it("draws the Norwegian messages for a Norwegian page, and a site's own texts", () => {
    const nb = render(<Form value={formEntry} locale="nb" page="/nb/kontakt" />);
    expect(nb.container.querySelector(".aronia-form-required")!.textContent).toBe("Må fylles ut");
    expect(nb.container.querySelector("button")!.textContent).toBe("Send");
    nb.unmount();
    const sv = render(<Form value={formEntry} locale="sv" page="/sv" messages={{ sv: { requiredIndicator: "Obligatoriskt" } }} preview />);
    expect(sv.container.querySelector(".aronia-form-required")!.textContent).toBe("Obligatoriskt");
    expect(sv.container.querySelector(".aronia-form-preview")!.textContent).toBe("Preview: nothing is sent or stored.");
  });

  it("gives each copy of a form unique ids and puts server errors on the right copy", () => {
    const { container } = render(
      <>
        <Form value={formEntry} locale="en" page="/contact" instance={0} />
        <Form value={formEntry} locale="en" page="/contact" instance={1} state={{ problems: { email: "Enter a valid email address." }, answers: { email: "second@example.com" } }} />
      </>,
    );
    const forms = [...container.querySelectorAll("form")];
    expect(forms).toHaveLength(2);
    const ids = [...container.querySelectorAll("[id]")].map((e) => e.id);
    expect(new Set(ids).size).toBe(ids.length);
    expect(forms[0]!.querySelector(".aronia-form-errors")).toBeNull();
    expect(forms[1]!.querySelector(".aronia-form-errors")).not.toBeNull();
    expect(forms[0]!.querySelector('input[type="email"]')!.getAttribute("aria-invalid")).toBeNull();
    expect(forms[1]!.querySelector('input[type="email"]')!.getAttribute("aria-invalid")).toBe("true");
  });

  it("keeps the state on its own instance when both copies get the same state", () => {
    const state = {
      instance: "1",
      answers: { name: "Second", email: "second@example.com" },
      problems: { email: "Enter a valid email address." },
    };
    const { container } = render(
      <>
        <Form value={formEntry} locale="en" page="/contact" instance={0} state={state} />
        <Form value={formEntry} locale="en" page="/contact" instance={1} state={state} />
      </>,
    );
    const [first, second] = [...container.querySelectorAll("form")];
    expect(first!.querySelector(".aronia-form-errors")).toBeNull();
    expect(first!.querySelector('input[name="answers[name]"]')!.getAttribute("value")).toBe("");
    expect(first!.querySelector('input[name="answers[email]"]')!.getAttribute("value")).toBe("");
    expect(first!.querySelector('input[type="email"]')!.getAttribute("aria-invalid")).toBeNull();
    expect(second!.querySelector(".aronia-form-errors")).not.toBeNull();
    expect(second!.querySelector('input[name="answers[name]"]')!.getAttribute("value")).toBe("Second");
    expect(second!.querySelector('input[name="answers[email]"]')!.getAttribute("value")).toBe("second@example.com");
    expect(second!.querySelector('input[type="email"]')!.getAttribute("aria-invalid")).toBe("true");
  });

  it("warns once in development when two mounted copies share an id and instance, and not when instances differ", () => {
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    const first = render(
      <>
        <Form value={formEntry} locale="en" page="/contact" />
        <Form value={formEntry} locale="en" page="/contact" />
      </>,
    );
    expect(warn).toHaveBeenCalledTimes(1);
    expect(String(warn.mock.calls[0]![0])).toContain("instance");
    first.unmount();
    warn.mockClear();
    render(
      <>
        <Form value={formEntry} locale="en" page="/contact" instance={0} />
        <Form value={formEntry} locale="en" page="/contact" instance={1} />
      </>,
    );
    expect(warn).not.toHaveBeenCalled();
  });

  it("gives no autocomplete attribute for a name it doesn't know", () => {
    expect(autocompleteFor("formShortTextInput", "reference")).toBeNull();
    expect(autocompleteFor("formShortTextInput", "name")).toBe("name");
    expect(autocompleteFor("formEmailInput", null)).toBe("email");
  });

  it("treats answer and problem keys that are Object.prototype members as ordinary keys", () => {
    const special: FormEntry = {
      ...formEntry,
      fields: {
        ...formEntry.fields!,
        inputs: [
          { key: "__proto__", type: "formShortTextInput", fields: { label: "Proto", required: true, name: null, minLength: null, maxLength: null } },
          { key: "constructor", type: "formShortTextInput", fields: { label: "Constructor", required: true, name: null, minLength: null, maxLength: null } },
          { key: "toString", type: "formShortTextInput", fields: { label: "ToString", required: true, name: null, minLength: null, maxLength: null } },
        ],
      },
    };
    const answers = Object.fromEntries([["__proto__", "proto"], ["constructor", "ctor"], ["toString", "text"]]);
    const problems = Object.fromEntries([["__proto__", "Proto problem."], ["constructor", "Constructor problem."]]);
    const { container } = render(<Form value={special} locale="en" page="/contact" state={{ answers, problems }} />);
    expect(container.querySelector('input[name="answers[__proto__]"]')!.getAttribute("value")).toBe("proto");
    expect(container.querySelector('input[name="answers[constructor]"]')!.getAttribute("value")).toBe("ctor");
    expect(container.querySelector('input[name="answers[toString]"]')!.getAttribute("value")).toBe("text");
    expect(container.querySelectorAll(".aronia-form-error")).toHaveLength(2);
    expect([...container.querySelectorAll(".aronia-form-errors li a")].map((a) => a.textContent)).toEqual([
      "Proto: Proto problem.",
      "Constructor: Constructor problem.",
    ]);
    // Without answers, inherited names are still empty, not Object.prototype members.
    const plain = render(<Form value={special} locale="en" page="/contact" />);
    expect(plain.container.querySelector('input[name="answers[toString]"]')!.getAttribute("value")).toBe("");
    expect(plain.container.querySelectorAll(".aronia-form-error")).toHaveLength(0);
  });
});

describe("sending in place", () => {
  it("sends as JSON with a submission id and puts the sent message in the form's place", async () => {
    const sent: { url: string; body: Record<string, unknown>; headers: HeadersInit }[] = [];
    vi.stubGlobal("fetch", async (url: string, init: RequestInit) => {
      sent.push({ url, body: JSON.parse(init.body as string) as Record<string, unknown>, headers: init.headers as HeadersInit });
      return Response.json({ status: "sent", successMessage: "Thank you for your message.", successPage: null });
    });
    const { container } = render(<Form value={formEntry} locale="en" page="/contact" />);
    const form = container.querySelector("form")!;
    (form.querySelector('input[name="answers[name]"]') as HTMLInputElement).value = "Ada";
    (form.querySelector('input[name="answers[email]"]') as HTMLInputElement).value = "ada@example.com";
    (form.querySelector('textarea[name="answers[message]"]') as HTMLTextAreaElement).value = "Hello.";
    fireEvent.submit(form);
    await waitFor(() => expect(container.querySelector(".aronia-form-sent")).not.toBeNull());
    expect(sent).toHaveLength(1);
    expect(sent[0]!.url).toBe("/__aronia/form");
    expect((sent[0]!.headers as Record<string, string>)["Content-Type"]).toBe("application/json");
    expect(sent[0]!.body).toMatchObject({
      form: FORM_ID,
      locale: "en",
      page: "/contact",
      instance: "0",
      answers: { name: "Ada", email: "ada@example.com", message: "Hello." },
      hidden: "",
    });
    expect(String(sent[0]!.body["id"])).toMatch(/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/);
    expect(container.querySelector(".aronia-form-sent")!.getAttribute("role")).toBe("status");
    expect(container.querySelector("form")).toBeNull();
  });

  it("shows 422 problems in place, in the form's order, and focuses the summary; a retry reuses the id", async () => {
    const sent: Record<string, unknown>[] = [];
    vi.stubGlobal("fetch", async (_url: string, init: RequestInit) => {
      sent.push(JSON.parse(init.body as string) as Record<string, unknown>);
      if (sent.length === 1) return Response.json({ status: "problems", problems: { email: "Enter a valid email address.", name: "This field is required.", topic: "Choose one of the options." } }, { status: 422 });
      return Response.json({ status: "retry", message: "Something went wrong. Your answers are still here. Please try again." }, { status: 503 });
    });
    const { container } = render(<Form value={formEntry} locale="en" page="/contact" />);
    const form = container.querySelector("form")!;
    (form.querySelector('input[name="answers[name]"]') as HTMLInputElement).value = "Ada";
    (form.querySelector('input[name="answers[email]"]') as HTMLInputElement).value = "bad";
    (form.querySelector('input[name="answers[agree]"]') as HTMLInputElement).checked = true;
    fireEvent.submit(form);
    await waitFor(() => expect(container.querySelector(".aronia-form-errors")).not.toBeNull());
    const email = container.querySelector('input[type="email"]')!;
    expect(email.getAttribute("aria-invalid")).toBe("true");
    expect(email.getAttribute("aria-describedby")).toBe(`${email.id}-help ${email.id}-error`);
    expect(container.querySelector(`#${email.id}-error`)!.textContent).toBe("Enter a valid email address.");
    const summary = container.querySelector(".aronia-form-errors")!;
    expect(summary).toBe(form.firstElementChild);
    expect([...summary.querySelectorAll("li")].map((li) => li.textContent)).toEqual([
      "Your name: This field is required.",
      "Email: Enter a valid email address.",
      "What is it about? Choose one of the options.",
    ]);
    expect(container.querySelector('[role="radiogroup"]')!.getAttribute("aria-invalid")).toBe("true");
    expect(document.activeElement).toBe(summary);
    expect((container.querySelector('input[name="answers[name]"]') as HTMLInputElement).value).toBe("Ada");
    expect((container.querySelector('input[name="answers[email]"]') as HTMLInputElement).value).toBe("bad");
    expect(container.querySelector('input[name="answers[products]"]')!.getAttribute("aria-invalid")).toBeNull();
    expect(container.querySelector('input[name="answers[agree]"]')!.getAttribute("aria-invalid")).toBe("false");

    fireEvent.submit(form);
    await waitFor(() => expect(container.querySelector(".aronia-form-notice")).not.toBeNull());
    expect(sent).toHaveLength(2);
    expect(sent[1]!["id"]).toBe(sent[0]!["id"]);
    expect(container.querySelector(".aronia-form-notice")!.textContent).toBe("Something went wrong. Your answers are still here. Please try again.");
    expect(container.querySelector(".aronia-form-errors")).toBeNull();
    expect((container.querySelector('input[name="answers[email]"]') as HTMLInputElement).value).toBe("bad");
  });

  it("follows only a same-site successPage and shows the message for any other", async () => {
    const assigned: string[] = [];
    vi.stubGlobal("location", { assign: (url: string) => assigned.push(url) });
    vi.stubGlobal("fetch", async () => Response.json({ status: "sent", successMessage: "Thanks.", successPage: "https://evil.example.net/thanks" }));
    const external = render(<Form value={formEntry} locale="en" page="/contact" />);
    fireEvent.submit(external.container.querySelector("form")!);
    await waitFor(() => expect(external.container.querySelector(".aronia-form-sent")).not.toBeNull());
    expect(assigned).toEqual([]);
    expect(external.container.querySelector(".aronia-form-sent")!.textContent).toBe("Thanks.");
    external.unmount();
    vi.stubGlobal("fetch", async () => Response.json({ status: "sent", successMessage: "Thanks.", successPage: "/thanks" }));
    const local = render(<Form value={formEntry} locale="en" page="/contact" />);
    fireEvent.submit(local.container.querySelector("form")!);
    await waitFor(() => expect(assigned).toEqual(["/thanks"]));
    expect(local.container.querySelector(".aronia-form-sent")).toBeNull();
  });

  it("says the form could not be sent after 400, 404 or 413 and asks to try again on a network failure", async () => {
    for (const status of [400, 404, 413]) {
      vi.stubGlobal("fetch", async () => Response.json({ status: "error" }, { status }));
      const { container, unmount } = render(<Form value={formEntry} locale="en" page="/contact" />);
      fireEvent.submit(container.querySelector("form")!);
      await waitFor(() => expect(container.querySelector(".aronia-form-notice")).not.toBeNull());
      expect(container.querySelector(".aronia-form-notice")!.textContent).toBe("The form could not be sent. Please check the page and try again.");
      unmount();
    }
    vi.stubGlobal("fetch", async () => {
      throw new TypeError("offline");
    });
    const offline = render(<Form value={formEntry} locale="en" page="/contact" />);
    fireEvent.submit(offline.container.querySelector("form")!);
    await waitFor(() => expect(offline.container.querySelector(".aronia-form-notice")).not.toBeNull());
    expect(offline.container.querySelector(".aronia-form-notice")!.textContent).toBe("Something went wrong. Your answers are still here. Please try again.");
  });

  it("sends answer keys that are Object.prototype members", async () => {
    const sent: Record<string, unknown>[] = [];
    vi.stubGlobal("fetch", async (_url: string, init: RequestInit) => {
      sent.push(JSON.parse(init.body as string) as Record<string, unknown>);
      return Response.json({ status: "sent", successMessage: "Thanks.", successPage: null });
    });
    const special: FormEntry = {
      ...formEntry,
      fields: {
        ...formEntry.fields!,
        inputs: [
          { key: "__proto__", type: "formShortTextInput", fields: { label: "Proto", required: false, name: null, minLength: null, maxLength: null } },
          { key: "constructor", type: "formShortTextInput", fields: { label: "Constructor", required: false, name: null, minLength: null, maxLength: null } },
          { key: "toString", type: "formShortTextInput", fields: { label: "ToString", required: false, name: null, minLength: null, maxLength: null } },
        ],
      },
    };
    const { container } = render(<Form value={special} locale="en" page="/contact" />);
    const form = container.querySelector("form")!;
    (form.querySelector('input[name="answers[__proto__]"]') as HTMLInputElement).value = "proto";
    (form.querySelector('input[name="answers[constructor]"]') as HTMLInputElement).value = "ctor";
    (form.querySelector('input[name="answers[toString]"]') as HTMLInputElement).value = "string";
    fireEvent.submit(form);
    await waitFor(() => expect(container.querySelector(".aronia-form-sent")).not.toBeNull());
    expect(Object.entries(sent[0]!["answers"] as object).sort()).toEqual([["__proto__", "proto"], ["constructor", "ctor"], ["toString", "string"]]);
  });

  it("does not show an inherited Object.prototype member as a problem in place", async () => {
    const special: FormEntry = {
      ...formEntry,
      fields: {
        ...formEntry.fields!,
        inputs: [
          { key: "constructor", type: "formShortTextInput", fields: { label: "Constructor", required: false, name: null, minLength: null, maxLength: null } },
          { key: "toString", type: "formShortTextInput", fields: { label: "ToString", required: false, name: null, minLength: null, maxLength: null } },
        ],
      },
    };
    vi.stubGlobal("fetch", async () => Response.json({ status: "problems", problems: {} }, { status: 422 }));
    const empty = render(<Form value={special} locale="en" page="/contact" />);
    fireEvent.submit(empty.container.querySelector("form")!);
    await waitFor(() => expect(empty.container.querySelector(".aronia-form-errors")).not.toBeNull());
    expect(empty.container.querySelectorAll(".aronia-form-error")).toHaveLength(0);
    expect(empty.container.querySelectorAll(".aronia-form-errors li")).toHaveLength(0);
    empty.unmount();

    // An own problem for such a key is still shown.
    vi.stubGlobal("fetch", async () => Response.json({ status: "problems", problems: { constructor: "Constructor problem." } }, { status: 422 }));
    const own = render(<Form value={special} locale="en" page="/contact" />);
    fireEvent.submit(own.container.querySelector("form")!);
    await waitFor(() => expect(own.container.querySelector(".aronia-form-errors")).not.toBeNull());
    expect([...own.container.querySelectorAll(".aronia-form-error")].map((p) => p.textContent)).toEqual(["Constructor problem."]);
    expect([...own.container.querySelectorAll(".aronia-form-errors li")].map((li) => li.textContent)).toEqual(["Constructor: Constructor problem."]);
  });

  it("does nothing when another handler prevented the submit", async () => {
    const calls: string[] = [];
    vi.stubGlobal("fetch", async (url: string) => {
      calls.push(url);
      return Response.json({ status: "sent", successMessage: "Thanks.", successPage: null });
    });
    const { container } = render(<Form value={formEntry} locale="en" page="/contact" />);
    const form = container.querySelector("form")!;
    form.addEventListener("submit", (event) => event.preventDefault());
    fireEvent.submit(form);
    await wait();
    expect(calls).toEqual([]);
  });
});

describe("React and the script on one form", () => {
  const second: FormEntry = { ...formEntry, id: "0195f0e0-0000-7000-8000-000000000002", fields: { ...formEntry.fields!, submitText: "Send the second" } };
  const posted = { instance: "0", answers: { name: "Ada", email: "bad" }, problems: { email: "Enter a valid email address." } };
  const answer = (value: unknown, status = 200) => vi.stubGlobal("fetch", async () => Response.json(value, { status }));

  it("draws the next page's form after one was sent in place", async () => {
    answer({ status: "sent", successMessage: "Thanks.", successPage: null });
    const { container, rerender } = render(<Form value={formEntry} locale="en" page="/contact" />);
    fireEvent.submit(container.querySelector("form")!);
    await waitFor(() => expect(container.querySelector(".aronia-form-sent")).not.toBeNull());
    // The same page drawn again keeps the message.
    rerender(<Form value={{ ...formEntry }} locale="en" page="/contact" />);
    expect(container.querySelector(".aronia-form-sent")!.textContent).toBe("Thanks.");
    rerender(<Form value={second} locale="en" page="/other" />);
    expect(container.querySelector(".aronia-form-sent")).toBeNull();
    expect(container.querySelector("button")!.textContent).toBe("Send the second");
  });

  it("draws a preview or a new state after the script replaced the form or removed the server's errors", async () => {
    answer({ status: "sent", successMessage: "Thanks.", successPage: null });
    const first = render(<Form value={formEntry} locale="en" page="/contact" />);
    fireEvent.submit(first.container.querySelector("form")!);
    await waitFor(() => expect(first.container.querySelector(".aronia-form-sent")).not.toBeNull());
    first.rerender(<Form value={formEntry} locale="en" page="/contact" preview />);
    expect(first.container.querySelector(".aronia-form-preview")).not.toBeNull();
    first.unmount();

    answer({ status: "retry", message: "Try again." }, 503);
    const { container, rerender } = render(<Form value={formEntry} locale="en" page="/contact" state={posted} />);
    fireEvent.submit(container.querySelector("form")!);
    await waitFor(() => expect(container.querySelector(".aronia-form-notice")).not.toBeNull());
    rerender(<Form value={formEntry} locale="en" page="/contact" state={{ instance: "0", sent: true }} />);
    expect(container.querySelector(".aronia-form-sent")).not.toBeNull();
  });

  it("keeps the posted page's errors and what is written when the loaders run again without a state", () => {
    const { container, rerender } = render(<Form value={formEntry} locale="en" page="/contact" state={posted} />);
    const message = container.querySelector<HTMLTextAreaElement>('textarea[name="answers[message]"]')!;
    message.value = "Being written";
    rerender(<Form value={{ ...formEntry, fields: { ...formEntry.fields!, submitText: "Send it" } }} locale="en" page="/contact" state={null} />);
    expect(container.querySelector("button")!.textContent).toBe("Send it");
    expect(container.querySelector<HTMLInputElement>('input[name="answers[name]"]')!.value).toBe("Ada");
    expect(container.querySelector<HTMLTextAreaElement>('textarea[name="answers[message]"]')!.value).toBe("Being written");
    expect(container.querySelector(".aronia-form-errors")).not.toBeNull();
  });

  it("shows the notice in a site's own markup that nests its inputs", async () => {
    answer({ status: "retry", message: "Try again." }, 503);
    const { container } = render(
      <Form value={formEntry} locale="en" page="/contact">
        {(context) => (
          <form {...context.formAttributes}>
            <div className="grid"><div {...context.fieldAttributes("name")}><input name={context.nameOf("name")} /></div></div>
            <button type="submit">Send</button>
          </form>
        )}
      </Form>,
    );
    fireEvent.submit(container.querySelector("form")!);
    await waitFor(() => expect(container.querySelector(".aronia-form-notice")?.textContent).toBe("Try again."));
    expect(container.querySelector(".aronia-form-notice")!.nextElementSibling!.className).toBe("grid");
  });
});

describe("accessibility", () => {
  it("has no axe violations on a fresh form, in preview, with errors and after sending", async () => {
    const fresh = render(<main><Form value={formEntry} locale="en" page="/contact" /></main>);
    expect(await axeViolations()).toEqual([]);
    fresh.unmount();
    const preview = render(<main><Form value={formEntry} locale="en" page="/contact" preview /></main>);
    expect(await axeViolations()).toEqual([]);
    preview.unmount();
    const errors = render(
      <main>
        <Form
          value={formEntry}
          locale="en"
          page="/contact"
          state={{
            answers: { name: "Ada", email: "bad" },
            problems: { name: "This field is required.", email: "Enter a valid email address.", topic: "Choose one of the options.", products: "Choose at least 1.", agree: "You must tick this box." },
          }}
        />
      </main>,
    );
    expect(await axeViolations()).toEqual([]);
    errors.unmount();
    const sent = render(<main><Form value={formEntry} locale="en" page="/contact" state={{ sent: true }} /></main>);
    expect(await axeViolations()).toEqual([]);
    sent.unmount();
    const notice = render(<main><Form value={formEntry} locale="en" page="/contact" state={{ notice: true, answers: { name: "Ada" } }} /></main>);
    expect(await axeViolations()).toEqual([]);
  });

  it("has no axe violations after the script shows errors and a notice", async () => {
    vi.stubGlobal("fetch", async () => Response.json({ status: "problems", problems: { email: "Enter a valid email address." } }, { status: 422 }));
    const { container } = render(<main><Form value={formEntry} locale="en" page="/contact" /></main>);
    fireEvent.submit(container.querySelector("form")!);
    await waitFor(() => expect(container.querySelector(".aronia-form-errors")).not.toBeNull());
    expect(await axeViolations()).toEqual([]);
  });

  it("can be filled in and sent by keyboard alone", async () => {
    const sent: Record<string, unknown>[] = [];
    vi.stubGlobal("fetch", async (_url: string, init: RequestInit) => {
      sent.push(JSON.parse(init.body as string) as Record<string, unknown>);
      return Response.json({ status: "sent", successMessage: "Thank you for your message.", successPage: null });
    });
    const user = userEvent.setup();
    const { container } = render(<Form value={formEntry} locale="en" page="/contact" />);
    const form = container.querySelector("form")!;
    const tabTo = async (test: (element: Element | null) => boolean) => {
      for (let i = 0; i < 40; i++) {
        await user.tab();
        if (test(document.activeElement)) return true;
      }
      return false;
    };
    expect(await tabTo((el) => el?.getAttribute("name") === "answers[name]")).toBe(true);
    await user.keyboard("Keyboard Ada");
    expect(await tabTo((el) => el?.getAttribute("name") === "answers[email]")).toBe(true);
    await user.keyboard("keyboard@example.com");
    expect(await tabTo((el) => el?.getAttribute("name") === "answers[topic]")).toBe(true);
    await user.keyboard(" ");
    expect(await tabTo((el) => el?.getAttribute("name") === "answers[products]")).toBe(true);
    await user.keyboard(" ");
    expect(await tabTo((el) => el?.getAttribute("name") === "answers[message]")).toBe(true);
    await user.keyboard("Typed with the keyboard.");
    expect(await tabTo((el) => el?.getAttribute("name") === "answers[agree]")).toBe(true);
    await user.keyboard(" ");
    expect(await tabTo((el) => el?.tagName === "BUTTON" && el?.getAttribute("type") === "submit")).toBe(true);
    await user.keyboard("{Enter}");
    await waitFor(() => expect(container.querySelector(".aronia-form-sent")).not.toBeNull());
    expect(sent).toHaveLength(1);
    expect(sent[0]!["answers"]).toEqual({
      name: "Keyboard Ada",
      email: "keyboard@example.com",
      phone: "",
      count: "",
      when: "",
      topic: "order",
      products: "clothing",
      message: "Typed with the keyboard.",
      agree: "true",
    });
    expect(form.isConnected).toBe(false);
  });
});
