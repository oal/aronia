// @vitest-environment happy-dom
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { afterEach, expect, it, vi } from "vitest";

// The script the .NET package embeds, as it is served: the build, not the source.
const script = readFileSync(join(import.meta.dirname, "../dist/forms.js"), "utf8");

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

function addForm(instance: string, extra = ""): HTMLFormElement {
  const wrapper = document.createElement("div");
  wrapper.className = "aronia-form";
  wrapper.innerHTML = `<form method="post" action="/__aronia/form" class="aronia-form-form" novalidate
      data-aronia-form data-aronia-endpoint="/__aronia/form" data-aronia-try-again="Try again."
      data-aronia-cannot-send="Cannot send." data-aronia-summary="Check these answers:" data-aronia-summary-id="summary-${instance}">
      <input type="hidden" name="form" value="0195f0e0-0000-7000-8000-000000000001" />
      <input type="hidden" name="locale" value="en" />
      <input type="hidden" name="page" value="/en/contact" />
      <input type="hidden" name="instance" value="${instance}" />
      <div hidden aria-hidden="true"><input type="text" name="hidden" value="" /></div>
      <div class="aronia-form-field" data-aronia-input="name" data-aronia-label="Your name" data-aronia-error-id="name-${instance}-error">
        <label for="name-${instance}">Your name</label>
        <input type="text" id="name-${instance}" name="answers[name]" value="Ada" />
      </div>
      <div class="aronia-form-field" data-aronia-input="email" data-aronia-label="Email" data-aronia-error-id="email-${instance}-error">
        <label for="email-${instance}">Email</label>
        <p id="email-${instance}-help">We answer by email.</p>
        <input type="email" id="email-${instance}" name="answers[email]" value="ada@example.com" aria-describedby="email-${instance}-help" />
      </div>
      <div class="aronia-form-field" data-aronia-input="agree" data-aronia-label="I agree" data-aronia-error-id="agree-${instance}-error">
        <label for="agree-${instance}">I agree</label>
        <input type="checkbox" id="agree-${instance}" name="answers[agree]" value="true" required aria-invalid="false" />
      </div>
      ${extra}
      <button type="submit">Send</button>
    </form>`;
  document.body.append(wrapper);
  return wrapper.querySelector("form")!;
}

let loads = 0;

async function load() {
  loads++;
  await import(/* @vite-ignore */ `data:text/javascript;base64,${Buffer.from(script).toString("base64")}#${loads}`);
}

const wait = () => new Promise((resolve) => setTimeout(resolve, 0));

async function submit(form: HTMLFormElement) {
  form.dispatchEvent(new Event("submit", { bubbles: true, cancelable: true }));
  await wait();
  await wait();
}

it("sends the answers as JSON and puts the message in the form's place", async () => {
  const sent: { url: string; body: Record<string, unknown>; headers: HeadersInit }[] = [];
  vi.stubGlobal("fetch", async (url: string, init: RequestInit) => {
    sent.push({ url, body: JSON.parse(init.body as string), headers: init.headers as HeadersInit });
    return new Response(JSON.stringify({ status: "sent", successMessage: "Thank you for your message.", successPage: null }), { status: 200 });
  });
  const form = addForm("0");
  await load();
  await submit(form);
  expect(sent).toHaveLength(1);
  expect(sent[0]!.url).toBe("/__aronia/form");
  expect(sent[0]!.body).toMatchObject({
    form: "0195f0e0-0000-7000-8000-000000000001",
    locale: "en",
    page: "/en/contact",
    instance: "0",
    answers: { name: "Ada", email: "ada@example.com" },
    hidden: "",
  });
  expect(String(sent[0]!.body["id"])).toMatch(/^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/);
  expect(document.querySelector(".aronia-form-sent")?.textContent).toBe("Thank you for your message.");
  expect(document.querySelector("form")).toBeNull();
});

it("shows problems in the form, focuses the summary, and keeps the answers", async () => {
  const sent: Record<string, unknown>[] = [];
  vi.stubGlobal("fetch", async (_url: string, init: RequestInit) => {
    sent.push(JSON.parse(init.body as string));
    return sent.length === 1
      ? new Response(JSON.stringify({ status: "problems", problems: { email: "Enter a valid email address." } }), { status: 422 })
      : new Response(JSON.stringify({ status: "retry", message: "Try again." }), { status: 503 });
  });
  const form = addForm("0");
  await load();
  await submit(form);
  const email = form.querySelector<HTMLInputElement>("#email-0")!;
  expect(email.getAttribute("aria-invalid")).toBe("true");
  expect(email.getAttribute("aria-describedby")).toBe("email-0-help email-0-error");
  expect(form.querySelector("#email-0-error")?.textContent).toBe("Enter a valid email address.");
  const summary = form.querySelector<HTMLElement>(".aronia-form-errors")!;
  expect(summary.getAttribute("role")).toBe("alert");
  expect(summary.querySelector("a")?.getAttribute("href")).toBe("#email-0");
  expect(summary.querySelector("a")?.textContent).toBe("Email: Enter a valid email address.");
  expect(document.activeElement).toBe(summary);
  expect((form.querySelector<HTMLInputElement>("#email-0")!).value).toBe("ada@example.com");
  expect((form.querySelector<HTMLInputElement>("#name-0")!).getAttribute("aria-invalid")).toBeNull();
  expect((form.querySelector<HTMLInputElement>("#agree-0")!).getAttribute("aria-invalid")).toBe("false");

  // A retry after a 503 uses the same submission id and keeps the answers.
  await submit(form);
  expect(sent).toHaveLength(2);
  expect(sent[1]!["id"]).toBe(sent[0]!["id"]);
  expect(form.querySelector(".aronia-form-notice")?.textContent).toBe("Try again.");
  expect((form.querySelector<HTMLInputElement>("#email-0")!).value).toBe("ada@example.com");
});

it("a network failure asks to try again, reuses the id, and leaves the answers in place", async () => {
  const sent: Record<string, unknown>[] = [];
  vi.stubGlobal("fetch", async (_url: string, init: RequestInit) => {
    sent.push(JSON.parse(init.body as string));
    throw new TypeError("offline");
  });
  const form = addForm("0");
  await load();
  await submit(form);
  await submit(form);
  expect(sent).toHaveLength(2);
  expect(sent[1]!["id"]).toBe(sent[0]!["id"]);
  expect(form.querySelector(".aronia-form-notice")?.textContent).toBe("Try again.");
  expect((form.querySelector<HTMLInputElement>("#name-0")!).value).toBe("Ada");
});

it("two forms on one page keep their own errors and summary", async () => {
  vi.stubGlobal("fetch", async () =>
    new Response(JSON.stringify({ status: "problems", problems: { email: "Enter a valid email address." } }), { status: 422 }));
  const first = addForm("0");
  const second = addForm("1");
  await load();
  await submit(second);
  expect(first.querySelector(".aronia-form-errors")).toBeNull();
  expect(second.querySelector(".aronia-form-errors")).not.toBeNull();
  expect(first.querySelector("#email-0")!.getAttribute("aria-invalid")).toBeNull();
  expect(second.querySelector("#email-1")!.getAttribute("aria-invalid")).toBe("true");
});

it("a form added after the script runs is handled too", async () => {
  const sent: string[] = [];
  vi.stubGlobal("fetch", async (url: string) => {
    sent.push(url);
    return new Response(JSON.stringify({ status: "sent", successMessage: "Thanks.", successPage: null }), { status: 200 });
  });
  await load();
  const form = addForm("0");
  await submit(form);
  expect(sent).toEqual(["/__aronia/form"]);
  expect(document.querySelector(".aronia-form-sent")?.textContent).toBe("Thanks.");
});

it("keeps the button disabled and the id while leaving the page, and resets both on a persisted pageshow", async () => {
  const ids: string[] = [];
  const assigned: string[] = [];
  vi.stubGlobal("location", { assign: (url: string) => assigned.push(url) });
  vi.stubGlobal("fetch", async (_url: string, init: RequestInit) => {
    ids.push(String((JSON.parse(init.body as string) as Record<string, unknown>)["id"]));
    return new Response(JSON.stringify({ status: "sent", successMessage: "Thanks.", successPage: "/thanks" }), { status: 200 });
  });
  const form = addForm("0");
  await load();
  await submit(form);
  expect(assigned).toEqual(["/thanks"]);
  const button = form.querySelector<HTMLButtonElement>("button[type=submit]")!;
  expect(form.dataset["aroniaSubmissionId"]).toBeDefined();
  expect(button.disabled).toBe(true);
  // A double click while leaving does nothing.
  await submit(form);
  expect(ids).toHaveLength(1);
  // Going back (a persisted pageshow) resets the button and the id, so the next send is a new submission.
  const event = new Event("pageshow");
  Object.defineProperty(event, "persisted", { value: true });
  window.dispatchEvent(event);
  expect(form.dataset["aroniaSubmissionId"]).toBeUndefined();
  expect(button.disabled).toBe(false);
  await submit(form);
  expect(ids).toHaveLength(2);
  expect(ids[1]).not.toBe(ids[0]);
});

it("does nothing when another handler prevented the submit", async () => {
  const calls: string[] = [];
  vi.stubGlobal("fetch", async (url: string) => {
    calls.push(url);
    return new Response(JSON.stringify({ status: "sent", successMessage: "Thanks.", successPage: null }), { status: 200 });
  });
  await load();
  const form = addForm("0");
  form.addEventListener("submit", (event) => event.preventDefault());
  await submit(form);
  expect(calls).toEqual([]);
});

it("writes the error summary in the form's order", async () => {
  vi.stubGlobal("fetch", async () =>
    new Response(JSON.stringify({ status: "problems", problems: { email: "Email is wrong.", name: "Name is wrong." } }), { status: 422 }));
  const form = addForm("0");
  await load();
  await submit(form);
  expect([...form.querySelectorAll(".aronia-form-errors li")].map((li) => li.textContent)).toEqual([
    "Your name: Name is wrong.",
    "Email: Email is wrong.",
  ]);
  expect(form.firstElementChild).toBe(form.querySelector(".aronia-form-errors"));
});

it("lists a problem whose field has no element too, and puts the summary first in the form", async () => {
  vi.stubGlobal("fetch", async () =>
    new Response(JSON.stringify({ status: "problems", problems: { gone: "No input is here for this one." } }), { status: 422 }));
  const form = addForm("0");
  await load();
  await submit(form);
  const summary = form.querySelector(".aronia-form-errors")!;
  expect(form.firstElementChild).toBe(summary);
  expect([...summary.querySelectorAll("li")].map((li) => li.textContent)).toEqual(["No input is here for this one."]);
});

it("says the form could not be sent after 400, 404 or 413", async () => {
  for (const status of [400, 404, 413]) {
    vi.stubGlobal("fetch", async () => new Response(JSON.stringify({ status: "error" }), { status }));
    document.body.innerHTML = "";
    const form = addForm("0");
    await load();
    await submit(form);
    expect(form.querySelector(".aronia-form-notice")?.textContent).toBe("Cannot send.");
  }
});

it("leaves out the colon in the summary when a label ends in punctuation", async () => {
  vi.stubGlobal("fetch", async () =>
    new Response(JSON.stringify({ status: "problems", problems: { question: "Choose one of the options." } }), { status: 422 }));
  const question = `<div class="aronia-form-field" data-aronia-input="question" data-aronia-label="What is it about?" data-aronia-error-id="question-0-error">
      <label for="question-0">What is it about?</label>
      <input type="text" id="question-0" name="answers[question]" />
    </div>`;
  const form = addForm("0", question);
  await load();
  await submit(form);
  expect([...form.querySelectorAll(".aronia-form-errors li")].map((li) => li.textContent)).toEqual([
    "What is it about? Choose one of the options.",
  ]);
});

it("follows only a same-site successPage and shows the message for any other", async () => {
  const assigned: string[] = [];
  vi.stubGlobal("location", { assign: (url: string) => assigned.push(url) });
  vi.stubGlobal("fetch", async () =>
    new Response(JSON.stringify({ status: "sent", successMessage: "Thanks.", successPage: "https://evil.example.net/thanks" }), { status: 200 }));
  const form = addForm("0");
  await load();
  await submit(form);
  expect(assigned).toEqual([]);
  expect(document.querySelector(".aronia-form-sent")?.textContent).toBe("Thanks.");
});

it("a choice group's fieldset carries the help and error text, not each radio", async () => {
  vi.stubGlobal("fetch", async () =>
    new Response(JSON.stringify({ status: "problems", problems: { topic: "Choose one of the options." } }), { status: 422 }));
  const group = `<div class="aronia-form-field" data-aronia-input="topic" data-aronia-label="Topic" data-aronia-error-id="topic-0-error">
      <fieldset class="aronia-form-choices" id="topic-0-group" aria-describedby="topic-0-help">
        <legend>Topic</legend>
        <p id="topic-0-help">Choose a topic.</p>
        <input type="radio" id="topic-0" name="answers[topic]" value="general" />
      </fieldset>
    </div>`;
  const form = addForm("0", group);
  await load();
  await submit(form);
  const fieldset = form.querySelector("fieldset")!;
  expect(fieldset.getAttribute("aria-invalid")).toBe("true");
  expect(fieldset.getAttribute("aria-describedby")).toBe("topic-0-help topic-0-error");
  expect(form.querySelector("#topic-0-error")?.textContent).toBe("Choose one of the options.");
  const radio = form.querySelector<HTMLInputElement>("#topic-0")!;
  expect(radio.getAttribute("aria-describedby")).toBeNull();
  expect(radio.getAttribute("aria-invalid")).toBeNull();
});
