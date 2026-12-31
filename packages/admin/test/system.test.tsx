// The System section (M18-C, docs/spec/13-admin.md#system): tabs by permission, the webhook form checked by dry runs
// with refusals under their fields, the secret shown once, redeliver, jobs with input and the step-up round trip for a
// destructive run, and the handlers' replay and confirmed skip.
import { readFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { AroniaError } from "@aronia-cms/client";
import { changesets, ids, systemHost, webhooks } from "../testing/fixtures.js";
import { saveRunIntent, takeRunIntent } from "../src/pages/system/Jobs.js";
import { createI18n } from "../src/i18n/i18n.js";
import { shortId } from "../src/pages/system/Events.js";
import { eventTypeLabel, type EventType } from "../src/model/eventLabels.js";
import { dayOf, readEventFilters, startOfDay, withinDay } from "../src/pages/system/eventFilters.js";
import { errorsByField, groupEvents, onlyEntryEvents } from "../src/pages/system/Webhooks.js";
import { axeViolations, fakeHost, renderAt, sizeWindow } from "./harness.js";

// The panel stands open beside the page.
beforeEach(() => sizeWindow());
afterEach(() => {
  cleanup();
  sessionStorage.clear();
});

const BASE = "/api/authoring/v1";
const OLA = "ola@example.com";

describe("the System section", () => {
  it("shows a tab for each permission held, and its link in the panel only with one", async () => {
    renderAt("/system/handlers", fakeHost(systemHost({ permissions: ["handlers.manage"] })));
    const tabs = await screen.findByRole("navigation", { name: /System sections/ });
    await waitFor(() => expect(within(tabs).getAllByRole("link").map((a) => a.textContent)).toEqual(["Event handlers", "Sites"]));
    expect(screen.getAllByRole("link", { name: "System" }).length).toBeGreaterThan(0);
    cleanup();
    renderAt("/", fakeHost(systemHost({ permissions: [] })));
    await screen.findByRole("tab", { name: "Today" });
    await waitFor(() => expect(screen.queryByText("Loading…")).toBeNull());
    expect(screen.queryByRole("link", { name: "System" })).toBeNull();
  });

  it("names each page once, with its place and its main action in the bar", async () => {
    renderAt(`/system/webhooks/${webhooks.search.id}`, fakeHost(systemHost()));
    await screen.findByTestId("webhook-facts");
    expect(screen.getAllByRole("heading", { level: 1 })).toHaveLength(1);
    // System's own step would lead to the same list, so it is no link.
    const bar = document.querySelector<HTMLElement>(".bar")!;
    expect(within(within(bar).getByRole("navigation", { name: "Breadcrumb" })).getAllByRole("link").map((a) => a.getAttribute("href"))).toEqual(["/admin/system/webhooks"]);
    expect(within(bar).getByTestId("webhook-test")).toBeTruthy();
    expect(within(screen.getByRole("navigation", { name: /System sections/ })).getByRole("link", { name: "Webhooks" }).getAttribute("aria-current")).toBe("page");
    cleanup();
    renderAt("/system/jobs/versions.prune", fakeHost(systemHost()));
    await screen.findByTestId("run-list");
    // It removes data.
    expect(within(document.querySelector<HTMLElement>(".bar")!).getByTestId("job-run").className).toContain("button-danger");
    expect(screen.queryByTestId("working-in")).toBeNull();
  });

  it("has the sites, for everybody, and their address from before", async () => {
    const { router } = renderAt("/settings/sites", fakeHost(systemHost({ permissions: [] })));
    expect(await screen.findByRole("heading", { level: 1, name: "Sites" })).toBeTruthy();
    expect(router.state.location.pathname).toMatch(/\/system\/sites$/);
    expect(screen.queryByRole("navigation", { name: /System sections/ })).toBeNull();
  });

  it("says so, on the page itself, when a page isn't for the person", async () => {
    renderAt("/system/jobs", fakeHost(systemHost({ permissions: ["handlers.manage"] })));
    expect((await screen.findByTestId("document-empty")).textContent).toContain("You don't have access to this part of System.");
    expect(screen.getByRole("heading", { level: 1, name: "Jobs" })).toBeTruthy();
    cleanup();
    renderAt("/system", fakeHost(systemHost({ permissions: [] })));
    expect((await screen.findByTestId("document-empty")).textContent).toContain("You can't manage");
  });

  it("lists webhooks with their state and passes axe", async () => {
    renderAt("/system/webhooks", fakeHost(systemHost()));
    const list = await screen.findByTestId("webhook-list");
    expect(within(list).getByText("search-index")).toBeTruthy();
    expect(within(list).getByText("Failing")).toBeTruthy();
    expect(within(list).getByText("Disabled")).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
  });

  it("shows a module's event type and keeps a stored type whose module is gone by its name", async () => {
    renderAt("/system/webhooks", fakeHost(systemHost()));
    fireEvent.click(await screen.findByTestId("webhook-new"));
    const newDialog = await screen.findByTestId("webhook-dialog");
    expect(await within(newDialog).findByRole("checkbox", { name: /Form submitted/ })).toBeTruthy();
    cleanup();

    renderAt(`/system/webhooks/${webhooks.legacy.id}`, fakeHost(systemHost()));
    const facts = await screen.findByTestId("webhook-facts");
    expect(within(facts).getByText("gone.submitted")).toBeTruthy();
    fireEvent.click(await screen.findByTestId("webhook-edit"));
    const editDialog = await screen.findByTestId("webhook-dialog");
    expect(await within(editDialog).findByRole("checkbox", { name: /gone\.submitted/ })).toBeTruthy();
  });

  it("offers documents only for entry events, and shows the core's refusal under the field it points at", async () => {
    const host = fakeHost(systemHost());
    renderAt("/system/webhooks", host);
    fireEvent.click(await screen.findByTestId("webhook-new"));
    const dialog = await screen.findByTestId("webhook-dialog");
    fireEvent.click(await within(dialog).findByRole("checkbox", { name: /Request created/ }));
    expect(within(dialog).queryByTestId("webhook-documents")).toBeNull();
    fireEvent.click(within(dialog).getByRole("checkbox", { name: /Request created/ }));
    fireEvent.click(within(dialog).getByRole("checkbox", { name: /Entry published/ }));
    fireEvent.click(await within(dialog).findByRole("checkbox", { name: /Send each entry/ }));
    fireEvent.change(within(dialog).getByRole("textbox", { name: /where/ }), { target: { value: '{"nosuchfield": 1}' } });
    await waitFor(() => expect(within(dialog).getByText(/No type the webhook gets has the field 'nosuchfield'/)).toBeTruthy(), { timeout: 3000 });
    const dry = host.calls.filter((c) => c.method === "POST" && c.path.startsWith(`${BASE}/webhooks?dryRun=true`));
    expect(dry.length).toBeGreaterThan(0);
    expect(dry.at(-1)?.body).toMatchObject({ include: "document", where: { nosuchfield: 1 }, events: ["entry.published"] });
    expect(await axeViolations()).toEqual([]);
  });

  it("says when the filter isn't JSON without asking the core", async () => {
    renderAt("/system/webhooks", fakeHost(systemHost()));
    fireEvent.click(await screen.findByTestId("webhook-new"));
    const dialog = await screen.findByTestId("webhook-dialog");
    fireEvent.click(await within(dialog).findByRole("checkbox", { name: /Entry published/ }));
    fireEvent.click(await within(dialog).findByRole("checkbox", { name: /Send each entry/ }));
    fireEvent.change(within(dialog).getByRole("textbox", { name: /where/ }), { target: { value: "{nope" } });
    expect(await within(dialog).findByText("This isn't valid JSON yet.")).toBeTruthy();
    expect((within(dialog).getByTestId("webhook-save") as HTMLButtonElement).disabled).toBe(true);
  });

  it("shows the secret once after creating", async () => {
    const host = fakeHost(systemHost());
    renderAt("/system/webhooks", host);
    fireEvent.click(await screen.findByTestId("webhook-new"));
    const dialog = await screen.findByTestId("webhook-dialog");
    fireEvent.change(within(dialog).getByRole("textbox", { name: "Name" }), { target: { value: "crm" } });
    fireEvent.change(within(dialog).getByRole("textbox", { name: "Address" }), { target: { value: "https://crm.example.com/in" } });
    fireEvent.click(await within(dialog).findByRole("checkbox", { name: /Entry published/ }));
    fireEvent.click(within(dialog).getByTestId("webhook-save"));
    const secret = (await screen.findByTestId("webhook-secret-value")) as HTMLInputElement;
    expect(secret.value).toBe("whsec_9f8e7d6c5b4a39281706f5e4d3c2b1a0");
    const created = host.calls.find((c) => c.method === "POST" && c.path === `${BASE}/webhooks`);
    expect(created?.body).toEqual({ name: "crm", url: "https://crm.example.com/in", kind: "events", events: ["entry.published"] });
  });

  it("lists a failed test with the answer the test showed", async () => {
    renderAt(`/system/webhooks/${webhooks.search.id}`, fakeHost(systemHost({ testFails: true })));
    await screen.findByTestId("delivery-list");
    fireEvent.click(screen.getByTestId("webhook-test"));
    expect((await screen.findByTestId("webhook-test-result")).textContent).toContain("HTTP 500");
    const row = await waitFor(() => {
      const found = within(screen.getByTestId("delivery-list")).getByText("webhook.test").closest("tr");
      expect(found).toBeTruthy();
      return found!;
    });
    expect(row.dataset["state"]).toBe("dead");
    expect(row.textContent).toContain("HTTP 500");
    expect(row.textContent).toContain("Internal Server Error");
  });

  it("asks for the headers again when the address moves to another server", async () => {
    const host = fakeHost(systemHost());
    renderAt(`/system/webhooks/${webhooks.slack.id}`, host);
    fireEvent.click(await screen.findByRole("button", { name: "Edit" }));
    const dialog = await screen.findByTestId("webhook-dialog");
    fireEvent.change(within(dialog).getByRole("textbox", { name: "Address" }), { target: { value: "https://other.example.org/hooks" } });
    await waitFor(() => expect(within(dialog).getByText(/The new address is on another server, so the values of X-Channel-Key don't go along/)).toBeTruthy(), { timeout: 3000 });
    // The headers are in the folded part, which opens to show it.
    expect(within(dialog).getByRole("textbox", { name: "Headers" }).closest("details")?.open).toBe(true);
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(dialog).getByRole("checkbox", { name: "Send no headers" }));
    await waitFor(() => expect(within(dialog).queryByText(/The new address is on another server/)).toBeNull(), { timeout: 3000 });
    fireEvent.click(within(dialog).getByTestId("webhook-save"));
    await waitFor(() => expect(host.calls.find((c) => c.method === "PATCH" && !c.path.includes("dryRun"))?.body).toMatchObject({ url: "https://other.example.org/hooks", headers: {} }));
  });

  it("redelivers a delivery from a webhook's page", async () => {
    const host = fakeHost(systemHost());
    renderAt(`/system/webhooks/${webhooks.search.id}`, host);
    const table = await screen.findByTestId("delivery-list");
    fireEvent.click(within(table).getAllByTestId("delivery-redeliver")[2]!);
    expect(await screen.findByTestId("document-said")).toBeTruthy();
    expect(host.calls.some((c) => c.path === `${BASE}/webhooks/deliveries/0195f3a2-1111-7000-8000-000000000003/redeliver`)).toBe(true);
    expect(await axeViolations()).toEqual([]);
  });
});

describe("jobs", () => {
  it("runs a job with input after the core's dry run accepts it", async () => {
    const host = fakeHost(systemHost());
    renderAt("/system/jobs", host);
    const row = (await screen.findByTestId("job-list")).querySelector('[data-job="demo.report"]') as HTMLElement;
    fireEvent.click(within(row).getByTestId("job-run"));
    const dialog = await screen.findByTestId("job-dialog");
    const input = within(dialog).getByRole("textbox", { name: "Input" });
    fireEvent.change(input, { target: { value: '{"count": 2}' } });
    await waitFor(() => expect(within(dialog).getByText("/title is required")).toBeTruthy(), { timeout: 3000 });
    fireEvent.change(input, { target: { value: '{"title": "Weekly"}' } });
    await waitFor(() => expect(within(dialog).queryByText("/title is required")).toBeNull(), { timeout: 3000 });
    fireEvent.click(within(dialog).getByTestId("job-run-confirm"));
    expect(await screen.findByTestId("job-queued")).toBeTruthy();
    expect(host.calls.find((c) => c.method === "POST" && c.path === `${BASE}/jobs/demo.report/run`)?.body).toEqual({ input: { title: "Weekly" } });
    expect(await axeViolations()).toEqual([]);
  });

  it("sends a destructive run to the step-up page and runs it once on the way back", async () => {
    const host = fakeHost(systemHost({ needsStepUp: true }));
    renderAt("/system/jobs", host);
    const row = (await screen.findByTestId("job-list")).querySelector('[data-job="versions.prune"]') as HTMLElement;
    fireEvent.click(within(row).getByTestId("job-run"));
    const dialog = await screen.findByTestId("job-dialog");
    expect(within(dialog).getByTestId("job-destructive")).toBeTruthy();
    fireEvent.click(within(dialog).getByTestId("job-run-confirm"));
    await waitFor(() => expect(host.navigated.length).toBe(1));
    const target = new URL(host.navigated[0]!, "https://cms.example.com");
    expect(target.pathname).toBe("/auth/step-up");
    const back = target.searchParams.get("return") ?? "";
    expect(back).toMatch(/^\/admin\/system\/jobs\?resume=[0-9a-f]{32}$/);
    cleanup();

    const stepped = fakeHost(systemHost());
    renderAt(back.replace("/admin", ""), stepped);
    expect(await screen.findByText(/Identity verified\. versions\.prune is queued/)).toBeTruthy();
    expect(stepped.calls.filter((c) => c.path === `${BASE}/jobs/versions.prune/run`).map((c) => c.body)).toEqual([{ allowDestructive: true }]);
  });

  it("runs nothing for somebody else who signed in on the tab, and keeps it for nobody", async () => {
    const intent = saveRunIntent(OLA, "versions.prune", "");
    const host = fakeHost(systemHost(), { user: { id: "kari@example.com", name: "Kari Nordmann", email: "kari@example.com" } });
    const { router } = renderAt(`/system/jobs?resume=${intent.nonce}`, host);
    await screen.findByTestId("job-list");
    await waitFor(() => expect(router.state.location.search).toEqual({}));
    expect(sessionStorage.getItem("aronia:job-intent")).toBeNull();
    await new Promise((r) => setTimeout(r, 50));
    expect(host.calls.filter((c) => c.path.endsWith("/run"))).toEqual([]);
    expect(screen.queryByTestId("job-queued")).toBeNull();
  });

  it("says that nothing was run when what it kept is too old", async () => {
    const intent = saveRunIntent(OLA, "versions.prune", "", Date.now() - 16 * 60_000);
    const host = fakeHost(systemHost());
    renderAt(`/system/jobs?resume=${intent.nonce}`, host);
    expect((await screen.findByTestId("toast")).textContent).toContain("Nothing was done. Start again.");
    expect(host.calls.filter((c) => c.path.endsWith("/run"))).toEqual([]);
  });

  it("waits for a session that loads late, then runs it for its own person", async () => {
    const intent = saveRunIntent(OLA, "versions.prune", "");
    let signIn = () => {};
    const host = fakeHost(systemHost(), { signedIn: new Promise<void>((resolve) => (signIn = resolve)) });
    renderAt(`/system/jobs?resume=${intent.nonce}`, host);
    await new Promise((r) => setTimeout(r, 50));
    expect(sessionStorage.getItem("aronia:job-intent")).not.toBeNull();
    signIn();
    expect(await screen.findByText(/Identity verified. versions.prune is queued/)).toBeTruthy();
    expect(host.calls.filter((c) => c.path.endsWith("/run"))).toHaveLength(1);
  });

  it("keeps an intent for one use, for its own nonce, while recent", () => {
    const intent = saveRunIntent(OLA, "versions.prune", "", 1_000);
    expect(takeRunIntent(OLA, "other", 1_000)).toBeNull();
    const again = saveRunIntent(OLA, "versions.prune", "", 1_000);
    expect(takeRunIntent(OLA, again.nonce, 1_000 + 16 * 60_000)).toBeNull();
    const fresh = saveRunIntent(OLA, "versions.prune", '{"a":1}', 1_000);
    expect(takeRunIntent(OLA, fresh.nonce, 2_000)).toMatchObject({ job: "versions.prune", input: '{"a":1}' });
    expect(takeRunIntent(OLA, fresh.nonce, 2_000)).toBeNull();
    expect(intent.nonce).not.toBe(fresh.nonce);
  });

  it("says a restored database holds jobs back", async () => {
    renderAt("/system/jobs", fakeHost(systemHost({ restored: true })));
    expect(await screen.findByTestId("jobs-restored")).toBeTruthy();
  });
});

describe("event handlers", () => {
  it("replays a parked event and skips a waiting one with the dry run's confirm token", async () => {
    const host = fakeHost(systemHost());
    renderAt("/system/handlers", host);
    const list = await screen.findByTestId("handler-list");
    const mirror = list.querySelector('[data-handler="search.mirror"]') as HTMLElement;
    await waitFor(() => expect(within(mirror).getAllByTestId("handler-replay").length).toBe(2));
    fireEvent.click(within(mirror).getAllByTestId("handler-replay")[0]!);
    expect(await screen.findByTestId("document-said")).toBeTruthy();
    expect(host.calls.find((c) => c.path === `${BASE}/handlers/search.mirror/replay`)?.body).toEqual({ event: "0195f3a2-3333-7000-8000-000000000001" });

    const ledger = list.querySelector('[data-handler="audit.ledger"]') as HTMLElement;
    fireEvent.click(within(ledger).getByTestId("handler-skip"));
    const dialog = await screen.findByTestId("handler-dialog");
    expect(await within(dialog).findByText(/It failed on this changeset.published event 6 times/)).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(dialog).getByTestId("handler-confirm"));
    await waitFor(() => expect(host.calls.filter((c) => c.path.startsWith(`${BASE}/handlers/audit.ledger/skip`)).map((c) => c.confirmToken)).toEqual([null, "ct_skip"]));
  });

  it("forgets an undeclared handler without carrying an unused confirmation token", async () => {
    const base = systemHost();
    const host = fakeHost(async (call) => {
      const answer = await base(call);
      if (call.method === "POST" && call.path === `${BASE}/handlers/chat.articles/forget?dryRun=true` && answer && "status" in answer) {
        return { ...answer, headers: { ...("headers" in answer ? answer.headers : {}), "aronia-confirm-token": "ct_ignored" } };
      }
      return answer;
    });
    renderAt("/system/handlers", host);
    const card = (await screen.findByTestId("handler-list")).querySelector('[data-handler="chat.articles"]') as HTMLElement;
    fireEvent.click(within(card).getByTestId("handler-forget"));
    const dialog = await screen.findByTestId("handler-dialog");
    await waitFor(() => expect((within(dialog).getByTestId("handler-confirm") as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(within(dialog).getByTestId("handler-confirm"));
    await waitFor(() => expect(host.calls.filter((c) => c.path.startsWith(`${BASE}/handlers/chat.articles/forget`)).map((c) => [c.path, c.confirmToken])).toEqual([
      [`${BASE}/handlers/chat.articles/forget?dryRun=true`, null],
      [`${BASE}/handlers/chat.articles/forget`, null],
    ]));
  });
});

describe("an event handler that waits for another operation", () => {
  it("says it waits, never that it failed, unless it did", async () => {
    renderAt("/system/handlers", fakeHost(systemHost({ waiting: true })));
    const list = await screen.findByTestId("handler-list");
    const ledger = list.querySelector('[data-handler="audit.ledger"]') as HTMLElement;
    expect(within(ledger).getByText("Waiting for another operation")).toBeTruthy();
    expect(within(ledger).getByTestId("handler-waiting").textContent).toContain("Waited for another operation");
    expect(ledger.textContent).not.toContain("0 attempts");
    expect(ledger.textContent).not.toContain("failing");
    const mirror = list.querySelector('[data-handler="search.mirror"]') as HTMLElement;
    await waitFor(() => expect(within(mirror).getByText(/Waited for another operation · failed 5 times/)).toBeTruthy());
    fireEvent.click(within(ledger).getByTestId("handler-skip"));
    const dialog = await screen.findByTestId("handler-dialog");
    expect(await within(dialog).findByText("Handling this changeset.published event waits for another operation.")).toBeTruthy();
  });
});

describe("the event log", () => {
  it("shows the Events tab only with audit.read, and no access without it", async () => {
    renderAt("/system/events", fakeHost(systemHost({ permissions: ["audit.read"] })));
    const tabs = await screen.findByRole("navigation", { name: /System sections/ });
    await waitFor(() => expect(within(tabs).getAllByRole("link").map((a) => a.textContent)).toEqual(["Events", "Sites"]));
    expect(await screen.findByTestId("event-list")).toBeTruthy();
    cleanup();

    renderAt("/system/events", fakeHost(systemHost({ permissions: ["webhooks.manage"] })));
    expect(await screen.findByText("You don't have access to this part of System.")).toBeTruthy();
    expect(screen.queryByTestId("event-list")).toBeNull();
  });

  it("lists a person, an agent, a service, a refusal and an unknown type, with a payload on demand and axe clean", async () => {
    renderAt("/system/events", fakeHost(systemHost()));
    const list = await screen.findByTestId("event-list");
    expect(within(list).getAllByTestId("event-item")).toHaveLength(20);
    expect(within(list).getAllByText("Entry published").length).toBeGreaterThan(0);
    expect(within(list).getAllByText(/Ola Nordmann/).length).toBeGreaterThan(0);
    expect(within(list).getAllByText(/Kari Nilsen \(Claude\)/).length).toBeGreaterThan(0);
    expect(within(list).getAllByText(/Search index/).length).toBeGreaterThan(0);
    expect(within(list).getAllByRole("button", { name: "operation.refused" }).length).toBeGreaterThan(0);
    expect(within(list).getAllByText("gone.submitted").length).toBeGreaterThan(0);

    // Closed, a row is what, who, when and the ids; a press opens its type's own name, its retention and the payload.
    const row = within(list).getAllByTestId("event-item")[0]!;
    const what = within(row).getByRole("button", { name: "Entry published", expanded: false });
    expect(within(row).queryByTestId("event-payload")).toBeNull();
    expect(row.textContent).not.toContain("entry.published");
    fireEvent.click(what);
    expect(what.getAttribute("aria-expanded")).toBe("true");
    expect(within(row).getByTestId("event-more").textContent).toContain("entry.published");
    expect(within(row).getByText("Audit")).toBeTruthy();
    expect(within(row).getByRole("group", { name: "Payload" }).textContent).toContain("landingPage");
    expect(await axeViolations()).toEqual([]);
  });

  it("links by the distinct last 8 characters, with the kind and full id in the accessible name", async () => {
    expect(shortId("0195f3b0-0000-7000-8000-000000000003")).toBe("00000003");
    renderAt("/system/events", fakeHost(systemHost()));
    const list = await screen.findByTestId("event-list");
    const entry = within(list).getAllByRole("link", { name: `Entry ${ids.hours.slice(-8)} (${ids.hours})` })[0]!;
    expect(entry.textContent).toBe(ids.hours.slice(-8));
    const changeset = within(list).getAllByRole("link", { name: `Request ${changesets.april.slice(-8)} (${changesets.april})` })[0]!;
    expect(changeset.textContent).toBe(changesets.april.slice(-8));
    expect(entry.textContent).not.toBe(changeset.textContent);
    // One link text per distinct target, and two entries never share a short id.
    const byHref = new Map(within(list).getAllByRole("link").map((link) => [link.getAttribute("href"), link.textContent]));
    expect(byHref.size).toBe(4);
    expect(new Set(byHref.values()).size).toBe(byHref.size);
    expect([...byHref.values()].sort()).toEqual([ids.hours, ids.about, changesets.april, changesets.claude].map((id) => id.slice(-8)).sort());
  });

  it("keeps filters in the address and asks events.list with them", async () => {
    const host = fakeHost(systemHost());
    const { router } = renderAt("/system/events?type=entry.published", host);
    const list = await screen.findByTestId("event-list");
    expect(within(list).getAllByTestId("event-item")).toHaveLength(1);
    expect(within(list).getByText("Entry published")).toBeTruthy();
    expect(host.calls.some((c) => c.method === "GET" && c.path.startsWith(`${BASE}/events?`) && c.path.includes("type=entry.published"))).toBe(true);

    fireEvent.change(screen.getByRole("textbox", { name: "Who" }), { target: { value: "ola@example.com" } });
    fireEvent.click(screen.getByTestId("events-apply"));
    await waitFor(() => expect(router.state.location.search).toMatchObject({ type: "entry.published", actor: "ola@example.com" }));
    await waitFor(() => expect(host.calls.some((c) => c.method === "GET" && c.path.includes("actor=ola%40example.com"))).toBe(true));
  });

  it("keeps a typed actor when the type changes, and offers each prefix and each type", async () => {
    const host = fakeHost(systemHost());
    const { router } = renderAt("/system/events", host);
    await screen.findByTestId("event-list");
    fireEvent.change(screen.getByRole("textbox", { name: "Who" }), { target: { value: "ola@example.com" } });
    fireEvent.click(screen.getByRole("button", { name: /Type/ }));
    const listbox = await screen.findByRole("listbox");
    expect(within(listbox).getByRole("option", { name: "Entries: entry.*" })).toBeTruthy();
    expect(within(listbox).getByRole("option", { name: "Entry published" })).toBeTruthy();
    fireEvent.click(within(listbox).getByRole("option", { name: "Entry published" }));
    await waitFor(() => expect(router.state.location.search).toMatchObject({ actor: "ola@example.com", type: "entry.published" }));
    await waitFor(() => expect(host.calls.some((c) => c.method === "GET" && c.path.includes("actor=ola%40example.com") && c.path.includes("type=entry.published"))).toBe(true));
    expect(await axeViolations()).toEqual([]);
  });

  it("takes a day to start from, and keeps the instant it begins in the address", async () => {
    const host = fakeHost(systemHost());
    const { router } = renderAt("/system/events", host);
    await screen.findByTestId("event-list");
    const from = startOfDay("2026-12-05")!;
    fireEvent.change(screen.getByLabelText("From"), { target: { value: "2026-12-05" } });
    fireEvent.click(screen.getByTestId("events-apply"));
    await waitFor(() => expect(router.state.location.search).toMatchObject({ since: from }));
    await waitFor(() => expect(host.calls.some((c) => c.path.includes(`since=${encodeURIComponent(from)}`))).toBe(true));
    expect(screen.getByLabelText<HTMLInputElement>("From").value).toBe("2026-12-05");

    fireEvent.change(screen.getByLabelText("From"), { target: { value: "" } });
    fireEvent.click(screen.getByTestId("events-apply"));
    await waitFor(() => expect(router.state.location.search).toEqual({}));
  });

  it("says when the From date can't be read, and clears it once a day is chosen", async () => {
    const host = fakeHost(systemHost());
    renderAt("/system/events", host);
    await screen.findByTestId("event-list");
    const input = screen.getByLabelText<HTMLInputElement>("From");
    Object.defineProperty(input, "validity", { configurable: true, value: { badInput: true } });
    fireEvent.input(input);
    fireEvent.keyUp(input);
    expect(screen.queryByRole("alert")).toBeNull();
    fireEvent.blur(input);
    const alert = screen.getByRole("alert");
    expect(alert.textContent).toBe("Enter a date that exists, with day, month and year.");
    expect(input.getAttribute("aria-invalid")).toBe("true");
    expect(input.getAttribute("aria-describedby")).toBe(alert.id);
    expect(await axeViolations()).toEqual([]);
    fireEvent.change(input, { target: { value: "2026-12-05" } });
    expect(screen.queryByRole("alert")).toBeNull();
    expect(input.getAttribute("aria-invalid")).toBeNull();
  });

  it("says a time within the day from a link, and keeps it when another filter is set", async () => {
    const since = new Date(2026, 11, 5, 14, 30).toISOString();
    const { router } = renderAt(`/system/events?since=${encodeURIComponent(since)}`, fakeHost(systemHost({ empty: true })));
    const field = await screen.findByLabelText<HTMLInputElement>("From");
    expect(field.value).toBe("2026-12-05");
    expect(document.getElementById(field.getAttribute("aria-describedby")!)!.textContent).toMatch(/^From .*30.*not the start of the day/);
    fireEvent.change(screen.getByRole("textbox", { name: "Who" }), { target: { value: "me" } });
    fireEvent.click(screen.getByTestId("events-apply"));
    await waitFor(() => expect(router.state.location.search).toEqual({ since, actor: "me" }));
  });

  it("names an unknown type from the address in the type picker", async () => {
    renderAt("/system/events?type=gone.submitted", fakeHost(systemHost()));
    await screen.findByTestId("event-list");
    fireEvent.click(screen.getByRole("button", { name: /Type/ }));
    const listbox = await screen.findByRole("listbox");
    expect(within(listbox).getByRole("option", { name: "gone.submitted" })).toBeTruthy();
  });

  it("shows the filtered empty text only when there are filters", async () => {
    renderAt("/system/events", fakeHost(systemHost({ empty: true })));
    expect(await screen.findByText("No events")).toBeTruthy();
    expect(screen.queryByText("Nothing matches these filters.")).toBeNull();
    cleanup();

    renderAt("/system/events?type=entry.published", fakeHost(systemHost({ empty: true })));
    expect(await screen.findByText("No events match these filters")).toBeTruthy();
    expect(screen.getByText("Nothing matches these filters.")).toBeTruthy();
  });

  it("loads the next page of events, the button keeping the focus while it loads", async () => {
    let go = () => {};
    const waits = new Promise<void>((resolve) => (go = resolve));
    const inner = systemHost();
    renderAt("/system/events", fakeHost(async (call) => {
      if (call.path.startsWith(`${BASE}/events?`) && call.path.includes("cursor=")) await waits;
      return inner(call);
    }));
    const list = await screen.findByTestId("event-list");
    expect(within(list).getAllByTestId("event-item")).toHaveLength(20);
    fireEvent.click(await screen.findByTestId("events-more"));
    await waitFor(() => expect(screen.getByTestId("events-more").textContent).toBe("Loading…"));
    // A disabled button would drop it.
    expect(screen.getByTestId<HTMLButtonElement>("events-more").disabled).toBe(false);
    go();
    await waitFor(() => expect(within(screen.getByTestId("event-list")).getAllByTestId("event-item")).toHaveLength(22));
    expect(screen.queryByTestId("events-more")).toBeNull();
  });

  it("shows the event labels and tabs in Norwegian", async () => {
    renderAt("/system/events?type=entry.published", fakeHost(systemHost()), { browserLanguages: ["nb-NO"] });
    const list = await screen.findByTestId("event-list");
    expect(within(list).getAllByText("Oppføring publisert").length).toBeGreaterThan(0);
    fireEvent.click(within(list).getAllByRole("button", { name: "Oppføring publisert" })[0]!);
    expect(within(list).getByText("Revisjon")).toBeTruthy();
    expect(screen.getByRole("heading", { level: 1, name: "Hendelser" })).toBeTruthy();
  });

  it("reads only text filters from the address", () => {
    expect(readEventFilters({ type: "gone.submitted", actor: " me ", limit: "10", entry: 5, client: "", since: "2026-01-01T00:00:00Z" }))
      .toEqual({ type: "gone.submitted", actor: "me", since: "2026-01-01T00:00:00Z" });
  });
});

describe("the event picker's rules", () => {
  const types = [
    { name: "entry.published", retention: "", document: "published", entry: true, label: { en: "", nb: "" } },
    { name: "changeset.entryAdded", retention: "", document: "draft", entry: true, label: { en: "", nb: "" } },
    { name: "changeset.created", retention: "", document: "none", entry: false, label: { en: "", nb: "" } },
    { name: "webhook.test", retention: "", document: "none", entry: false, label: { en: "", nb: "" } },
  ] as unknown as EventType[];

  it("allows documents only when every chosen pattern matches entry events alone", () => {
    expect(onlyEntryEvents(["entry.published"], types)).toBe(true);
    expect(onlyEntryEvents(["entry.*", "changeset.entryAdded"], types)).toBe(true);
    expect(onlyEntryEvents(["changeset.*"], types)).toBe(false);
    expect(onlyEntryEvents(["*"], types)).toBe(false);
    expect(onlyEntryEvents([], types)).toBe(false);
  });

  it("groups events by their first word, the rest under Other", () => {
    expect(groupEvents(types).map((g) => [g.id, g.items.map((e) => e.name)])).toEqual([
      ["entries", ["entry.published"]],
      ["changesets", ["changeset.entryAdded", "changeset.created"]],
      ["other", ["webhook.test"]],
    ]);
  });
});

describe("the webhook form's field errors", () => {
  const problem = (detail: string, errors: { pointer: string; code: string; message: string }[]) =>
    new AroniaError({ title: "Invalid input", status: 400, code: "usage", reason: "badInput", detail, hint: null, fix: null, errors });

  it("shows each error's own message under its field when a problem names several", () => {
    const found = errorsByField(problem("The webhook's filters don't fit the model.", [
      { pointer: "/where/nosuchfield", code: "badInput", message: "No type the webhook gets has the field 'nosuchfield'." },
      { pointer: "/select", code: "badInput", message: "There is no field 'nope' to select." },
      { pointer: "/where/other", code: "badInput", message: "A second one under where." },
    ]));
    expect(found).toEqual({ where: "No type the webhook gets has the field 'nosuchfield'.", select: "There is no field 'nope' to select." });
  });

  it("shows the problem's detail when it is about its one error", () => {
    expect(errorsByField(problem("An events webhook needs the event types it gets.", [{ pointer: "/events", code: "required", message: "missing" }])))
      .toEqual({ events: "An events webhook needs the event types it gets." });
    expect(errorsByField(new Error("no"))).toEqual({});
  });
});

describe("the day an event filter starts from", () => {
  it("goes to an instant and back, also for the years typed on the way to one", () => {
    for (const day of ["2026-12-05", "2026-07-01", "0002-01-01", "0202-12-31"]) {
      expect(dayOf(startOfDay(day))).toBe(day);
      expect(withinDay(startOfDay(day))).toBe(false);
    }
    expect(startOfDay("2026-12-05")).toMatch(/^2026-12-0[45]T\d\d:\d\d:00Z$/);
    expect(startOfDay("")).toBeUndefined();
    expect([dayOf(undefined), dayOf("yesterday")]).toEqual(["", ""]);
    expect([withinDay(undefined), withinDay("yesterday")]).toEqual([false, false]);
  });
});

describe("an event type's label", () => {
  it("calls a changeset a request, for every type whose label in the core names one", () => {
    const catalog = readFileSync(resolve(dirname(fileURLToPath(import.meta.url)), "../../../src/Aronia.Core/Events/EventCatalog.cs"), "utf8");
    const rows = [...catalog.matchAll(/\["([\w.]+)"\] = \([^"]*"([^"]+)", "([^"]+)"\)/g)].map(([, name, en, nb]): EventType => ({ name: name!, retention: "audit", document: "none", entry: false, label: { en: en!, nb: nb! } }));
    expect(rows.length).toBeGreaterThan(50);
    for (const lang of ["en", "nb"] as const) {
      const labels = rows.map((row) => eventTypeLabel(row.name, row, createI18n(lang)));
      expect(labels.filter((label) => /changeset|endringssett/i.test(label))).toEqual([]);
    }
    expect(eventTypeLabel("gone.submitted", undefined, createI18n("en"))).toBe("gone.submitted");
  });
});
