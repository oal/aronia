// A conflict on a reference shows mine and theirs by title; when two different entries share a title, each gets its
// address (or its id when the address doesn't tell them apart), as the review screen does (#616).
import { cleanup, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { FakeAdmin, fakeHost, servicesFor, testQueryClient, type Json } from "../testing/fakeHost.js";
import { formHost, ScratchForm, type Scratch } from "../testing/editorStory.js";
import { StoryRouter } from "../testing/StoryRouter.js";

afterEach(cleanup);

const authors = [
  { id: "0195f3b0-0000-7000-8000-0000000000b1", type: "author", title: "Kari", url: "/authors/kari-nordmann" },
  { id: "0195f3b0-0000-7000-8000-0000000000b2", type: "author", title: "Kari", url: "/authors/kari-hansen" },
  { id: "0195f3b0-0000-7000-8000-0000000000b3", type: "author", title: "Per", url: "/authors/per-hansen" },
];

function ref(author: { id: string; type: string; title: string; url: string | null }): Json {
  return { id: author.id, type: author.type, sys: { title: author.title, url: author.url } };
}

function scratchOf(mine: number, theirs: number, urlMine?: string | null, urlTheirs?: string | null): Scratch {
  const one = ref({ ...authors[mine]!, ...(urlMine === undefined ? {} : { url: urlMine }) });
  const two = ref({ ...authors[theirs]!, ...(urlTheirs === undefined ? {} : { url: urlTheirs }) });
  return {
    fields: [
      { key: "title", kind: "text", label: "Title", required: true },
      { key: "speaker", kind: "ref", targets: ["author"], label: "Speaker", nullable: true },
      { key: "hosts", kind: "refs", targets: ["author"], label: "Hosts", default: [] },
    ],
    types: [{ key: "author", kind: "entry", name: "Author", label: "Author", titleField: "name", fields: [{ key: "name", kind: "text", label: "Name", required: true }] }],
    values: { title: "Garden talk in April", speaker: one, hosts: [one] },
    sys: {
      conflicts: [
        { field: "speaker", base: null, published: null, theirs: two, mine: one, at: "2026-11-29T08:00:00Z", locale: null },
        { field: "hosts", base: null, published: null, theirs: [two], mine: [one], at: "2026-11-29T08:00:00Z", locale: null },
      ],
    },
  };
}

async function marker(field: string): Promise<HTMLElement> {
  const boxes = await screen.findAllByTestId("field-marker");
  return boxes.find((box) => box.dataset["field"] === field)!;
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

describe("a conflict on a reference", () => {
  it("shows the address beside the title when two entries share one, for a reference and a reference list", async () => {
    show(scratchOf(0, 1));
    const speaker = await marker("speaker");
    expect(speaker.textContent).toContain("Kari");
    expect(speaker.textContent).toContain("(/authors/kari-nordmann)");
    expect(speaker.textContent).toContain("(/authors/kari-hansen)");
    const hosts = await marker("hosts");
    expect(hosts.textContent).toContain("(/authors/kari-nordmann)");
    expect(hosts.textContent).toContain("(/authors/kari-hansen)");
  });

  it("shows the ids instead when both entries have the same address", async () => {
    show(scratchOf(0, 1, "/authors/kari", "/authors/kari"));
    const speaker = await marker("speaker");
    expect(speaker.textContent).toContain(`(${authors[0]!.id})`);
    expect(speaker.textContent).toContain(`(${authors[1]!.id})`);
    expect(speaker.textContent).not.toContain("/authors/kari");
  });

  it("adds no address when the titles differ", async () => {
    show(scratchOf(0, 2));
    const speaker = await marker("speaker");
    expect(speaker.textContent).toContain("Kari");
    expect(speaker.textContent).toContain("Per");
    expect(speaker.textContent).not.toContain("/authors/");
  });
});
