// Undo in a field open over the page (#827): after removing an item of a matched list, Undo puts it back through the
// core, with the restoreTexts the write result named, and the surface says nothing is lost. Its write is not refused.
import { AppProvider } from "../src/app.js";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { QueryClientProvider } from "@tanstack/react-query";
import { useRef, useState } from "react";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { I18nProvider } from "../src/i18n/i18n.js";
import { FieldSurface, type SurfaceControl } from "../src/editor/surface/FieldSurface.js";
import { PreviewChannel } from "../src/editor/preview/link.js";
import { formHost, SAMPLE_ID, ScratchForm, type Scratch } from "../testing/editorStory.js";
import { ADMIN_CLIENT, fakeHost, servicesFor, testQueryClient } from "../testing/fakeHost.js";
import { EditorSession } from "../src/editor/session.js";
import { sessionOptions } from "../src/editor/useFormValue.js";
import { readForm } from "../src/model/form.js";
import { matchedHost, matchedIds, matchedManifest, matchedWorld } from "../testing/matchedFixtures.js";
import { StoryRouter } from "../testing/StoryRouter.js";
import { CreatedForm } from "../src/editor/CreatedForm.js";
import { useMatchedRemovalUndo } from "../src/editor/matchedUndo.js";
import { Toast } from "../src/components/Toast.js";

beforeEach(() => {
  (window as unknown as { happyDOM: { setViewport(v: { width: number; height: number }): void } }).happyDOM.setViewport({ width: 1200, height: 900 });
});
afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
});

const input = (key: string, label: string, name: string) => ({ key, type: "checklistItem", sys: { ref: null }, fields: { text: label, shortName: name } });

const scratch: Scratch = {
  localized: true,
  fields: [{ key: "items", kind: "components", label: "Items", localized: true, matched: true, components: ["checklistItem"], default: [] }],
  types: [
    {
      key: "checklistItem",
      kind: "component",
      name: "Item",
      label: "Item",
      fields: [
        { key: "text", kind: "text", label: "Text", required: true },
        { key: "shortName", kind: "text", label: "Short name", matchedInvariant: true, nullable: true },
      ],
    },
  ],
  values: { items: [input("a1", "Your name", "name"), input("a2", "Tickets", "email")] },
  otherLanguages: ["nb"],
  otherValues: { nb: { items: [input("a1", "Ditt navn", "name"), input("a2", "Din e-post", "email")] } },
};

function Page() {
  const [path] = useState("items");
  const [channel] = useState(() => new PreviewChannel("https://www.example.com"));
  const control = useRef<SurfaceControl>(null);
  return (
    <ScratchForm scratch={scratch}>
      {({ type, target }) => (
        <FieldSurface
          open={{ path, region: { path, locale: "en", rect: null } }}
          type={type}
          target={target}
          channel={channel}
          why={null}
          control={control}
          onWiden={() => undefined}
          onFields={() => undefined}
          onClose={() => undefined}
          onDone={() => undefined}
          problem={null}
        />
      )}
    </ScratchForm>
  );
}

function open() {
  const fake = fakeHost(formHost(scratch));
  const services = servicesFor(fake);
  render(
    <AppProvider services={services}>
      <QueryClientProvider client={testQueryClient()}>
        <I18nProvider lang="en">
          <Page />
        </I18nProvider>
      </QueryClientProvider>
    </AppProvider>,
  );
  return fake;
}

describe("Undo of a removed matched-list item", () => {
  it("asks before the removal, puts the item back with the other language's text, without a refused write", async () => {
    const fake = open();
    const remove = await screen.findByRole("button", { name: /Remove Item: Tickets/ });
    fireEvent.click(remove);
    const question = await screen.findByRole("alertdialog");
    expect(question.textContent).toContain("Norwegian Bokmål");
    fireEvent.click(screen.getByRole("button", { name: "Remove from all languages" }));
    await waitFor(() => expect(screen.queryByRole("button", { name: /Remove Item: Tickets/ })).toBeNull());
    await waitFor(() => expect(fake.calls.some((c) => c.method === "PATCH")).toBe(true));
    // Nothing is refused or waiting.
    expect(screen.queryByTestId("field-refused")).toBeNull();
    // Undo changes is offered once the write is saved.
    const undo = await screen.findByTestId<HTMLButtonElement>("field-surface-undo");
    await waitFor(() => expect(undo.disabled).toBe(false));
    fireEvent.click(undo);
    await waitFor(() => expect(screen.getByDisplayValue("Tickets")).toBeTruthy());
    expect(screen.queryByTestId("matched-undo-texts")).toBeNull();
    expect(screen.queryByTestId("field-refused")).toBeNull();
    // The undo write inserted the item back, with the version the removal's result named for Norwegian.
    const patches = fake.calls.filter((c) => c.method === "PATCH").map((c) => c.body as { ops?: { op: string; path: string }[]; otherLocales?: unknown; restoreTexts?: { nb?: string | null } });
    expect(patches.at(-1)?.ops).toContainEqual(expect.objectContaining({ op: "insert", path: "items" }));
    expect(patches.at(-1)?.otherLocales).toBeUndefined();
    expect(typeof patches.at(-1)?.restoreTexts?.nb).toBe("string");
  });
  it("sends the original undoneRevision even when a later write makes the undo's baseRevision newer", async () => {
    const fake = open();
    fireEvent.click(await screen.findByRole("button", { name: /Remove Item: Tickets/ }));
    fireEvent.click(within(await screen.findByRole("alertdialog")).getByRole("button", { name: "Remove from all languages" }));
    await waitFor(() => expect(fake.calls.some((c) => c.method === "PATCH")).toBe(true));
    await waitFor(() => expect(screen.queryByRole("button", { name: /Remove Item: Tickets/ })).toBeNull());
    // Another write moves the form's revision on before Undo is clicked.
    const first = screen.getByDisplayValue("Your name");
    fireEvent.change(first, { target: { value: "Your name later" } });
    fireEvent.blur(first);
    await waitFor(() => expect(fake.calls.filter((c) => c.method === "PATCH").length).toBeGreaterThan(1));
    const undo = await screen.findByTestId<HTMLButtonElement>("field-surface-undo");
    await waitFor(() => expect(undo.disabled).toBe(false));
    fireEvent.click(undo);
    await waitFor(() => expect(screen.getByDisplayValue("Tickets")).toBeTruthy());
    const patches = fake.calls.filter((c) => c.method === "PATCH")
      .map((c) => c.body as { baseRevision?: number; undoneRevision?: number; ops?: { op: string; path: string }[] });
    const undoPatch = patches.at(-1)!;
    expect(undoPatch.ops).toContainEqual(expect.objectContaining({ op: "insert", path: "items" }));
    expect(undoPatch.undoneRevision).toBe(2);
    expect(undoPatch.baseRevision).toBe(3);
    expect(undoPatch.baseRevision).toBeGreaterThan(undoPatch.undoneRevision!);
  });

  it("keeps text typed in another item after the removal when Undo runs", async () => {
    const fake = open();
    fireEvent.click(await screen.findByRole("button", { name: /Remove Item: Tickets/ }));
    fireEvent.click(within(await screen.findByRole("alertdialog")).getByRole("button", { name: "Remove from all languages" }));
    await waitFor(() => expect(fake.calls.some((c) => c.method === "PATCH")).toBe(true));
    await waitFor(() => expect(screen.queryByRole("button", { name: /Remove Item: Tickets/ })).toBeNull());
    const first = screen.getByDisplayValue("Your name");
    fireEvent.change(first, { target: { value: "Your name later" } });
    fireEvent.blur(first);
    await waitFor(() => expect(fake.calls.filter((c) => c.method === "PATCH").length).toBeGreaterThan(1));
    const undo = await screen.findByTestId<HTMLButtonElement>("field-surface-undo");
    await waitFor(() => expect(undo.disabled).toBe(false));
    fireEvent.click(undo);
    await waitFor(() => expect(screen.getByDisplayValue("Tickets")).toBeTruthy());
    expect(screen.getByDisplayValue("Your name later")).toBeTruthy();
    const patches = fake.calls.filter((c) => c.method === "PATCH").map((c) => c.body as { restoreTexts?: { nb?: string | null } });
    expect(typeof patches.at(-1)?.restoreTexts?.nb).toBe("string");
  });
});


describe("Undo in the form the picker creates", () => {
  it("offers the shared toast Undo after a matched-list removal", async () => {
    const world = matchedWorld();
    const scratch: Scratch = {
      localized: true,
      fields: [
        { key: "title", kind: "text", label: "Title", localized: true, required: true, nullable: false },
        { key: "items", kind: "components", label: "Items", localized: true, matched: true, components: ["checklistItem"], default: [] },
      ],
      types: [
        {
          key: "checklistItem",
          kind: "component",
          name: "Item",
          label: "Item",
          fields: [{ key: "text", kind: "text", label: "Text", required: true, nullable: true }],
        },
      ],
      values: JSON.parse(JSON.stringify(world.fields["en"]!)) as { [key: string]: never },
      otherLanguages: ["nb"],
      otherValues: { nb: JSON.parse(JSON.stringify(world.fields["nb"]!)) },
    };
    const fake = fakeHost(formHost(scratch));
    const entry = {
      id: SAMPLE_ID,
      type: "sample",
      locale: "en",
      sys: {
        site: "main",
        version: null,
        revision: 1,
        status: "changed",
        title: "Packing list",
        url: null,
        locales: ["en", "nb"],
        createdAt: "2026-11-01T08:00:00Z",
        updatedAt: "2026-11-29T09:00:00Z",
        publishedAt: "2026-11-02T08:00:00Z",
        firstPublishedAt: "2026-11-02T08:00:00Z",
        parent: null,
        leases: [],
      },
      fields: scratch.values,
    };
    render(
      <AppProvider services={servicesFor(fake)}>
        <QueryClientProvider client={testQueryClient()}>
          <I18nProvider lang="en">
            <StoryRouter path="/">
              <ScratchForm scratch={scratch}>
                {({ model }) => <CreatedForm entry={entry as unknown as Parameters<typeof CreatedForm>[0]["entry"]} type={model.types.get("sample")!} changeset={null} onDone={() => undefined} />}
              </ScratchForm>
            </StoryRouter>
          </I18nProvider>
        </QueryClientProvider>
      </AppProvider>,
    );
    const form = await screen.findByTestId("create-form");
    const remove = await within(form).findByRole("button", { name: /Remove Item: Tickets/ });
    fireEvent.click(remove);
    const question = screen.queryByRole("alertdialog");
    if (question !== null) fireEvent.click(within(question).getByRole("button", { name: "Remove from all languages" }));
    const toast = await screen.findByTestId("toast");
    expect(toast.textContent).toContain("Removed Item: Tickets.");
    await waitFor(() => expect(fake.calls.some((call) => call.method === "PATCH")).toBe(true));
    fireEvent.click(within(toast).getByRole("button", { name: "Undo" }));
    await waitFor(() => expect(within(form).getByDisplayValue("Tickets")).toBeTruthy());
    const patches = fake.calls.filter((c) => c.method === "PATCH").map((c) => c.body as { restoreTexts?: { nb?: string | null } });
    expect(typeof patches.at(-1)?.restoreTexts?.nb).toBe("string");
  });
});

function RemovalToastHarness({ session }: { session: EditorSession }) {
  const matched = useMatchedRemovalUndo(session);
  return (
    <div>
      <button
        type="button"
        onClick={() => {
          const items = session.values["items"] as { key?: string }[];
          const item = items.find((one) => one.key === "a2")!;
          session.trackRemoval("items[k:a2]", item as unknown as Parameters<EditorSession["trackRemoval"]>[1], "items", "a2");
          matched.onMatchedRemoved("Tickets");
        }}
      >
        remove
      </button>
      <button type="button" onClick={() => session.trackUndo(["items"])}>open field</button>
      <Toast message={matched.message} onClose={matched.onClose} />
    </div>
  );
}

describe("The removal toast follows its tracked removal", () => {
  it("closes when opening a field ends the tracked removal", async () => {
    const world = matchedWorld();
    const services = servicesFor(fakeHost(matchedHost(world)));
    const model = readForm(matchedManifest as Parameters<typeof readForm>[0], "en");
    const type = model.types.get("checklist")!;
    const entry = await services.api.call("entries.get", { entry: matchedIds.checklist, locale: "en" });
    const session = new EditorSession(services.api, { entry: matchedIds.checklist, locale: "en", changeset: null }, entry, { ...sessionOptions(model, type), delay: 1e9 });
    render(
      <AppProvider services={services}>
        <QueryClientProvider client={testQueryClient()}>
          <I18nProvider lang="en">
            <StoryRouter path="/">
              <RemovalToastHarness session={session} />
            </StoryRouter>
          </I18nProvider>
        </QueryClientProvider>
      </AppProvider>,
    );
    fireEvent.click(await screen.findByRole("button", { name: "remove" }));
    expect((await screen.findByTestId("toast")).textContent).toContain("Removed Tickets.");
    fireEvent.click(screen.getByRole("button", { name: "open field" }));
    await waitFor(() => expect(screen.queryByTestId("toast")).toBeNull());
    session.dispose();
  });
});

function ClaimedRemovalHarness({ session }: { session: EditorSession }) {
  const matched = useMatchedRemovalUndo(session);
  const claim = {
    actor: { kind: "user" as const, id: "kari@example.com", client: ADMIN_CLIENT },
    name: "Kari Nordmann",
    locale: "en",
    layer: null,
    field: "items",
    since: "2026-11-29T09:00:00Z",
    expiresAt: "2099-12-01T10:00:00Z",
  };
  return (
    <div>
      <button
        type="button"
        onClick={() => {
          const item = session.valueAt("items[k:a2]")!;
          session.trackRemoval("items[k:a2]", item, "items", "a2");
          session.op({ op: "remove", path: "items", key: "a2" });
          matched.onMatchedRemoved("Tickets");
        }}
      >
        remove
      </button>
      <button type="button" onClick={() => session.setClaimed(new Map([["items", claim]]), null)}>claim</button>
      <button type="button" onClick={() => session.setClaimed(new Map(), null)}>free</button>
      <Toast message={matched.message} onClose={matched.onClose} />
    </div>
  );
}

describe("Undo beside a field claim", () => {
  it("says it couldn't undo the removal and keeps the toast open while the field is claimed, then restores once", async () => {
    const world = matchedWorld();
    const fake = fakeHost(matchedHost(world));
    const services = servicesFor(fake);
    const model = readForm(matchedManifest as Parameters<typeof readForm>[0], "en");
    const type = model.types.get("checklist")!;
    const entry = await services.api.call("entries.get", { entry: matchedIds.checklist, locale: "en" });
    const session = new EditorSession(services.api, { entry: matchedIds.checklist, locale: "en", changeset: null }, entry, { ...sessionOptions(model, type), delay: 1e9 });
    render(
      <AppProvider services={services}>
        <QueryClientProvider client={testQueryClient()}>
          <I18nProvider lang="en">
            <StoryRouter path="/">
              <ClaimedRemovalHarness session={session} />
            </StoryRouter>
          </I18nProvider>
        </QueryClientProvider>
      </AppProvider>,
    );
    fireEvent.click(await screen.findByRole("button", { name: "remove" }));
    await session.flush();
    await waitFor(() => expect(fake.calls.some((c) => c.method === "PATCH")).toBe(true));
    await waitFor(() => expect(world.fields["en"]!["items"]).toHaveLength(1));
    fireEvent.click(screen.getByRole("button", { name: "claim" }));
    const toast = await screen.findByTestId("toast");
    fireEvent.click(within(toast).getByRole("button", { name: "Undo" }));
    await waitFor(() => expect(screen.getByTestId("toast").textContent).toContain("Couldn't undo the removal. Try again."));
    expect(within(screen.getByTestId("toast")).getByRole("button", { name: "Undo" })).toBeTruthy();
    expect((session.valueAt("items[k:a2]") as { fields?: { text?: string } } | undefined)?.fields?.text).toBe("Tickets");
    expect(world.fields["nb"]!["items"]).toHaveLength(1);

    fireEvent.click(screen.getByRole("button", { name: "free" }));
    await session.reread();
    await session.flush();
    const nb = world.fields["nb"]!["items"] as { key: string; fields: { text?: string } }[];
    expect(nb.find((item) => item.key === "a2")?.fields.text).toBe("Billetter");
    const restoreWrites = fake.calls.filter((c) => c.method === "PATCH" && c.body !== null && typeof c.body === "object" && "restoreTexts" in c.body);
    expect(restoreWrites).toHaveLength(1);
    session.dispose();
  });
});

describe("Undo of a removed matched single component", () => {
  const pickScratch: Scratch = {
    localized: true,
    fields: [{ key: "items", kind: "components", label: "Items", localized: true, matched: true, components: ["item"], default: [] }],
    types: [
      {
        key: "item",
        kind: "component",
        name: "Item",
        label: "Item",
        fields: [
          { key: "text", kind: "text", label: "Text", nullable: true },
          { key: "pick", kind: "component", label: "Pick", components: ["extra"], nullable: true },
        ],
      },
      {
        key: "extra",
        kind: "component",
        name: "Extra",
        label: "Extra",
        fields: [{ key: "note", kind: "text", label: "Note", nullable: true }],
      },
    ],
    values: {
      items: [{ key: "a1", type: "item", sys: { ref: null }, fields: { text: "Item", pick: { key: "p1", type: "extra", sys: { ref: null }, fields: { note: "Valg" } } } }],
    },
    otherLanguages: ["nb"],
    otherValues: {
      nb: {
        items: [{ key: "a1", type: "item", sys: { ref: null }, fields: { text: "Element", pick: { key: "p1", type: "extra", sys: { ref: null }, fields: { note: "Norsk valg" } } } }],
      },
    },
  };

  function PickPage() {
    const [channel] = useState(() => new PreviewChannel("https://www.example.com"));
    const control = useRef<SurfaceControl>(null);
    return (
      <ScratchForm scratch={pickScratch}>
        {({ type, target }) => (
          <FieldSurface
            open={{ path: "items[k:a1]", region: { path: "items[k:a1]", locale: "en", rect: null } }}
            type={type}
            target={target}
            channel={channel}
            why={null}
            control={control}
            onWiden={() => undefined}
            onFields={() => undefined}
            onClose={() => undefined}
            onDone={() => undefined}
            problem={null}
          />
        )}
      </ScratchForm>
    );
  }

  it("writes what Norwegian had back with the undo, without a refused write", async () => {
    const fake = fakeHost(formHost(pickScratch));
    const services = servicesFor(fake);
    render(
      <AppProvider services={services}>
        <QueryClientProvider client={testQueryClient()}>
          <I18nProvider lang="en">
            <PickPage />
          </I18nProvider>
        </QueryClientProvider>
      </AppProvider>,
    );
    fireEvent.click(await screen.findByRole("button", { name: "Remove" }));
    const question = await screen.findByRole("alertdialog");
    expect(question.textContent).toContain("Norwegian Bokmål");
    fireEvent.click(screen.getByRole("button", { name: "Remove from all languages" }));
    await waitFor(() => expect(screen.queryByRole("button", { name: "Remove" })).toBeNull());
    const undo = await screen.findByTestId<HTMLButtonElement>("field-surface-undo");
    await waitFor(() => expect(undo.disabled).toBe(false));
    fireEvent.click(undo);
    await waitFor(() => expect(screen.getByDisplayValue("Valg")).toBeTruthy());
    expect(screen.queryByTestId("field-refused")).toBeNull();
    const patches = fake.calls.filter((c) => c.method === "PATCH").map((c) => c.body as { otherLocales?: unknown; restoreTexts?: { nb?: string | null } });
    expect(patches.at(-1)?.otherLocales).toBeUndefined();
    expect(typeof patches.at(-1)?.restoreTexts?.nb).toBe("string");
  });
});

describe("a write outside the buffer", () => {
  it("reports otherLocales after the session has its new revision, at the session's current target", async () => {
    const world = matchedWorld();
    const services = servicesFor(fakeHost(matchedHost(world)));
    const model = readForm(matchedManifest as Parameters<typeof readForm>[0], "en");
    const type = model.types.get("checklist")!;
    const entry = await services.api.call("entries.get", { entry: matchedIds.checklist, locale: "en" });
    const seen: { locales: readonly string[]; target: string | null; revision: number }[] = [];
    let session: EditorSession;
    session = new EditorSession(services.api, { entry: matchedIds.checklist, locale: "en", changeset: null }, entry, {
      ...sessionOptions(model, type),
      delay: 1e9,
      onWritten: (locales) => seen.push({ locales, target: session.target.changeset, revision: session.sys.revision }),
    });
    await session.moveTo("cs1", entry);
    world.revision = 9;
    await session.serverWrite(async () => ({ otherLocales: [{ locale: "nb", revision: 9, changedFields: ["items"] }] }));
    expect(seen).toEqual([{ locales: ["nb"], target: "cs1", revision: 9 }]);
    session.dispose();
  });
});
