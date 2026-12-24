// A conflict on a reference tells apart two entries with one title by address, or by id when addresses don't tell
// them apart, using the stubs markers carry (the host expands their references as it does an entry's fields).
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { FakeAdmin, fakeHost, servicesFor, testQueryClient, type Json } from "../testing/fakeHost.js";
import { formHost, SAMPLE_ID, ScratchForm, type Scratch } from "../testing/editorStory.js";
import { StoryRouter } from "../testing/StoryRouter.js";

afterEach(cleanup);

const BASE = "/api/authoring/v1";
const authors = [
  { id: "0195f3b0-0000-7000-8000-0000000000b1", type: "author", title: "Kari", url: "/authors/kari-nordmann" },
  { id: "0195f3b0-0000-7000-8000-0000000000b2", type: "author", title: "Kari", url: "/authors/kari-hansen" },
  { id: "0195f3b0-0000-7000-8000-0000000000b3", type: "author", title: "Per", url: "/authors/per-hansen" },
];
const authorType: Json = { key: "author", kind: "entry", name: "Author", label: "Author", titleField: "name", fields: [{ key: "name", kind: "text", label: "Name", required: true }] };

/** A reference as the host sends it in an entry's fields: a stub with its title and address. */
function ref(author: (typeof authors)[number], url = author.url): Json {
  return { id: author.id, type: author.type, sys: { title: author.title, url } };
}

/** A reference as a conflict marker carries it: the same stub as an entry's fields. */
function markerRef(author: (typeof authors)[number]): Json {
  return ref(author);
}

function scratchOf(fields: Json[], values: Json): Scratch {
  return {
    fields: [{ key: "title", kind: "text", label: "Title", required: true }, ...fields],
    types: [authorType],
    values: { title: "Garden talk in April", ...(values as { [key: string]: Json }) },
  };
}

function markerScratch(mine: number, theirs: number, urlMine?: string): Scratch {
  const scratch = scratchOf(
    [
      { key: "speaker", kind: "ref", targets: ["author"], label: "Speaker", nullable: true },
      { key: "hosts", kind: "refs", targets: ["author"], label: "Hosts", default: [] },
    ],
    { speaker: ref(authors[mine]!, urlMine ?? authors[mine]!.url), hosts: [ref(authors[mine]!, urlMine ?? authors[mine]!.url)] },
  );
  scratch.sys = {
    conflicts: [
      { field: "speaker", base: null, published: null, theirs: markerRef(authors[theirs]!), mine: markerRef(authors[mine]!), at: "2026-11-29T08:00:00Z", locale: null },
      { field: "hosts", base: null, published: null, theirs: [markerRef(authors[theirs]!)], mine: [markerRef(authors[mine]!)], at: "2026-11-29T08:00:00Z", locale: null },
    ],
  };
  return scratch;
}

function entryBody(fields: Json): Json {
  return {
    id: SAMPLE_ID,
    type: "sample",
    locale: null,
    sys: {
      site: "main",
      version: null,
      revision: 9,
      status: "changed",
      title: "Garden talk in April",
      url: null,
      locales: [],
      createdAt: "2026-11-01T08:00:00Z",
      updatedAt: "2026-11-29T09:00:00Z",
      publishedAt: "2026-11-02T08:00:00Z",
      firstPublishedAt: "2026-11-02T08:00:00Z",
      parent: null,
      leases: [],
      conflicts: [],
    },
    fields,
  };
}

function show(scratch: Scratch) {
  return render(
    <FakeAdmin services={servicesFor(fakeHost(formHost(scratch)))} queries={testQueryClient()}>
      <StoryRouter path="/entries/sample">
        <ScratchForm scratch={scratch} />
      </StoryRouter>
    </FakeAdmin>,
  );
}

/** The form whose first save conflicts, then reads the draft the other writer saved. */
function showWithSavedConflict(scratch: Scratch, savedFields: Json) {
  let patches = 0;
  const handler = formHost(scratch, (call) => {
    const path = new URL(call.path, "https://cms.example.com").pathname;
    if (path === `${BASE}/entries` && call.method === "GET") {
      return {
        status: 200,
        body: {
          items: [{ id: authors[1]!.id, type: "author", locale: null, title: "Kari", status: "published", site: null, url: authors[1]!.url, locales: [], parent: null, updatedAt: "2026-11-29T09:00:00Z" }],
          next: null,
        },
      };
    }
    if (path === `${BASE}/entries/${SAMPLE_ID}` && call.method === "GET") return { status: 200, body: entryBody(savedFields) };
    if (path === `${BASE}/entries/${SAMPLE_ID}` && call.method === "PATCH" && patches++ === 0) {
      return { status: 409, body: { type: "about:blank", title: "Conflict", status: 409, code: "conflict", reason: "fieldConflict", detail: "A field changed.", errors: [] } };
    }
    return undefined;
  });
  render(
    <FakeAdmin services={servicesFor(fakeHost(handler))} queries={testQueryClient()}>
      <StoryRouter path="/entries/sample">
        <ScratchForm scratch={scratch} />
      </StoryRouter>
    </FakeAdmin>,
  );
}

async function pickKariFrom(row: HTMLElement) {
  fireEvent.click(within(row).getByRole("button", { name: /Choose/ }));
  const picker = await screen.findByTestId("entry-picker");
  fireEvent.click(await within(picker).findByRole("button", { name: /Kari/ }));
  await waitFor(() => expect(screen.queryByTestId("entry-picker")).toBeNull());
}

async function marker(field: string): Promise<HTMLElement> {
  const boxes = await screen.findAllByTestId("field-marker");
  return boxes.find((box) => box.dataset["field"] === field)!;
}

describe("a conflict on a reference", () => {
  it("shows both sides of a conflict marker by title, with their addresses where two titles share one", async () => {
    show(markerScratch(0, 1));
    const speaker = await marker("speaker");
    expect(speaker.textContent).toContain("Kari (/authors/kari-nordmann)");
    expect(speaker.textContent).toContain("Kari (/authors/kari-hansen)");
    expect(speaker.textContent).not.toContain(authors[1]!.id);
    const hosts = await marker("hosts");
    expect(hosts.textContent).toContain("Kari (/authors/kari-nordmann)");
    expect(hosts.textContent).toContain("Kari (/authors/kari-hansen)");
    expect(hosts.textContent).not.toContain(authors[1]!.id);
  });

  it("shows a marker's reference by title alone when no other entry has that title", async () => {
    show(markerScratch(0, 2));
    const speaker = await marker("speaker");
    expect(speaker.textContent).toContain("Kari");
    expect(speaker.textContent).toContain("Per");
    expect(speaker.textContent).not.toContain("/authors/");
    expect(speaker.textContent).not.toContain(authors[2]!.id);
  });

  it("keeps a marker's reference titles after saving another field", async () => {
    const scratch = markerScratch(0, 1);
    const conflicts = scratch.sys!["conflicts"] as Json[];
    let fields = { ...scratch.values } as { [key: string]: Json };
    let revision = 1;
    let patches = 0;
    const handler = formHost(scratch, (call) => {
      const path = new URL(call.path, "https://cms.example.com").pathname;
      const body = call.body as { set?: { [key: string]: Json } } | null;
      if (path === `${BASE}/entries/${SAMPLE_ID}` && call.method === "PATCH") {
        patches++;
        fields = { ...fields, ...(body?.set ?? {}) };
        revision++;
        const entry = entryBody(fields) as { [key: string]: Json };
        return {
          status: 200,
          body: {
            entry: { ...entry, sys: { ...(entry["sys"] as { [key: string]: Json }), revision, conflicts } },
            draft: { revision, changedFields: Object.keys(body?.set ?? {}), conflicts },
            warnings: [],
          },
        };
      }
      if (path === `${BASE}/entries/${SAMPLE_ID}` && call.method === "GET") {
        const entry = entryBody(fields) as { [key: string]: Json };
        return { status: 200, body: { ...entry, sys: { ...(entry["sys"] as { [key: string]: Json }), revision, conflicts } } };
      }
      return undefined;
    });
    render(
      <FakeAdmin services={servicesFor(fakeHost(handler))} queries={testQueryClient()}>
        <StoryRouter path="/entries/sample">
          <ScratchForm scratch={scratch} />
        </StoryRouter>
      </FakeAdmin>,
    );
    const title = await screen.findByRole("textbox", { name: /^Title/ });
    fireEvent.change(title, { target: { value: "A new title" } });
    fireEvent.blur(title);
    await waitFor(() => expect(patches).toBe(1), { timeout: 3000 });
    const speaker = await marker("speaker");
    expect(speaker.textContent).toContain("Kari (/authors/kari-nordmann)");
    expect(speaker.textContent).toContain("Kari (/authors/kari-hansen)");
    expect(speaker.textContent).not.toContain(authors[1]!.id);
    const hosts = await marker("hosts");
    expect(hosts.textContent).toContain("Kari (/authors/kari-nordmann)");
    expect(hosts.textContent).toContain("Kari (/authors/kari-hansen)");
  });

  it("tells apart two entries with one title in an autosave conflict on a reference, where the saved side has its title", async () => {
    const scratch = scratchOf([{ key: "speaker", kind: "ref", targets: ["author"], label: "Speaker", nullable: true }], { speaker: null });
    showWithSavedConflict(scratch, { title: "Garden talk in April", speaker: ref(authors[0]!) });
    const row = (await screen.findByText("Speaker")).closest("[data-path]") as HTMLElement;
    await pickKariFrom(row);
    const box = await screen.findByTestId("field-conflict");
    expect(box.textContent).toContain("(/authors/kari-nordmann)");
    expect(box.textContent).toContain("(/authors/kari-hansen)");
  });

  it("tells apart two entries with one title in an autosave conflict on an internal link", async () => {
    const scratch = scratchOf([{ key: "more", kind: "link", targets: ["author"], label: "Read more", nullable: true }], { more: null });
    showWithSavedConflict(scratch, {
      title: "Garden talk in April",
      more: { kind: "internal", ref: ref(authors[0]!), anchor: null, query: null, url: authors[0]!.url },
    });
    let row = (await screen.findByText("Read more")).closest("[data-path]") as HTMLElement;
    fireEvent.click(within(row).getByRole("radio", { name: "A page or entry" }));
    row = screen.getByText("Read more").closest("[data-path]") as HTMLElement;
    await pickKariFrom(row);
    const box = await screen.findByTestId("field-conflict");
    expect(box.textContent).toContain("(/authors/kari-nordmann)");
    expect(box.textContent).toContain("(/authors/kari-hansen)");
  });

});
