// Choosing which languages of an entry go out (docs/spec/13-admin.md#publishing), for a type whose languages have nothing in common but
// a few shared fields: the open language alone at first, why another can't go, and the same choice in every call that follows.
import { cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { matchedHost, matchedIds, matchedWorld, type MatchedWorld } from "../testing/matchedFixtures.js";
import { axeViolations, fakeHost, problem, renderAt, sizeWindow, type Answer, type Call, type Json } from "./harness.js";

const BASE = "/api/authoring/v1";
const ID = matchedIds.checklist;
const OTHER = "0195f3b0-0000-7000-8000-0000000f0002";
const urlOf = (call: Call) => new URL(call.path, "https://cms.example.com");
const pathOf = (call: Call) => urlOf(call).pathname.slice(BASE.length);
const isDry = (call: Call) => urlOf(call).searchParams.get("dryRun") === "true";
type Fake = ReturnType<typeof fakeHost>;
type Body = { locales?: string[]; with?: string[]; parts?: string[]; [key: string]: unknown };

beforeEach(() => sizeWindow());
afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
});

const calls = (fake: Fake, path: string, dry: boolean) => fake.calls.filter((c) => c.method === "POST" && pathOf(c) === path && isDry(c) === dry).map((c) => c.body as Body);
/** The dry runs of everything ticked, without each language's own. */
const checked = (fake: Fake) => calls(fake, `/entries/${ID}/publish`, true).filter((b) => b.with !== undefined);
const published = (fake: Fake) => calls(fake, `/entries/${ID}/publish`, false);
const moved = (fake: Fake) => calls(fake, "/changesets/cs1/entries", false);

const world = (options: Parameters<typeof matchedWorld>[0] = {}) => matchedWorld({ ordinary: true, ...options });
async function open(at: MatchedWorld, { locale = "en", first, ...render }: { locale?: string; first?: (call: Call) => Answer | undefined } & Parameters<typeof renderAt>[2] = {}) {
  const fake = fakeHost(matchedHost(at, first));
  renderAt(`/admin/entries/${ID}?locale=${locale}&mode=edit`, fake, render);
  fireEvent.click(await screen.findByTestId("editor-publish"));
  const dialog = await screen.findByTestId("publish-entry");
  await within(dialog).findByTestId(/^publish-languages(-all)?$/);
  return { fake, dialog };
}
const box = (dialog: HTMLElement, locale: string) => within(within(dialog).getByTestId(`publish-language-${locale}`)).getByRole<HTMLInputElement>("checkbox");
const ticks = (dialog: HTMLElement, ...locales: string[]) => locales.map((l) => box(dialog, l).checked);
const main = (dialog: HTMLElement) => within(dialog).getByTestId<HTMLButtonElement>("publish-confirm");
async function press(dialog: HTMLElement, testId: string) {
  const button = await within(dialog).findByTestId<HTMLButtonElement>(testId);
  await waitFor(() => expect(button.disabled).toBe(false));
  fireEvent.click(button);
}

describe("the languages of an ordinary type", () => {
  it("ticks only the open language, says who edited the other, and sends the same languages in both calls", async () => {
    const { fake, dialog } = await open(world());
    expect(ticks(dialog, "en", "nb")).toEqual([true, false]);
    expect(box(dialog, "nb").disabled).toBe(false);
    expect(within(dialog).getByTestId("publish-language-about-nb").textContent).toMatch(/^Kari Nordmann, .+/);
    expect(within(dialog).queryByTestId("publish-language-about-en")).toBeNull();
    expect(dialog.textContent).toContain("Only the languages you tick are published. The others stay as drafts.");
    expect(main(dialog).textContent).toBe("Publish English");
    expect(await axeViolations()).toEqual([]);
    await press(dialog, "publish-confirm");
    await waitFor(() => expect(published(fake)).toEqual([{ with: [], locales: ["en"] }]));
    expect(checked(fake)).toEqual([{ with: [], locales: ["en"] }]);
    expect((await screen.findByTestId("toast")).textContent).toContain("English is published. Norwegian Bokmål is still a draft.");
  });

  it("ticks the language that is open, whichever it is", async () => {
    const { dialog } = await open(world(), { locale: "nb" });
    expect(ticks(dialog, "en", "nb")).toEqual([false, true]);
    expect(main(dialog).textContent).toBe("Publish Norwegian Bokmål");
  });

  it("ticks all the ready ones with one button, and says how many go", async () => {
    const { fake, dialog } = await open(world({ locales: ["en", "nb", "sv"], missing: ["sv"] }));
    await press(dialog, "publish-languages-ready");
    await waitFor(() => expect(ticks(dialog, "en", "nb", "sv")).toEqual([true, true, false]));
    await waitFor(() => expect(main(dialog).textContent).toBe("Publish 2 languages"));
    expect(within(dialog).getByTestId<HTMLButtonElement>("publish-languages-ready").disabled).toBe(true);
    await press(dialog, "publish-confirm");
    await waitFor(() => expect(published(fake)).toEqual([{ with: [], locales: ["en", "nb"] }]));
    expect((await screen.findByTestId("toast")).textContent).toContain("English and Norwegian Bokmål are published. Swedish is still a draft.");
  });

  it("offers no such button with one ready language", async () => {
    const { dialog } = await open(world({ missing: ["nb"] }));
    expect(within(dialog).queryByTestId("publish-languages-ready")).toBeNull();
    expect(within(dialog).getByTestId("publish-language-left-out-nb").textContent).toBe("1 text is missing");
  });

  it("says it in Norwegian", async () => {
    const { dialog } = await open(world({ neverLive: ["nb"], leased: ["nb"], shared: true }), { languages: ["nb"] });
    expect(main(dialog).textContent).toBe("Publiser engelsk");
    for (const text of ["Bare språkene du krysser av, blir publisert. De andre blir liggende som utkast.", "Kryss av alle språk som er klare", "Ikke på nettstedet ennå", "Kari Nordmann redigerer dette nå", "Felles felt endres også på nettstedet på engelsk."]) expect(dialog.textContent).toContain(text);
    await press(dialog, "publish-languages-ready");
    await waitFor(() => expect(main(dialog).textContent).toBe("Publiser 2 språk"));
  });

  it("says that a language was never on the site and that somebody is in it, and lets it go all the same", async () => {
    const { fake, dialog } = await open(world({ neverLive: ["nb"], leased: ["nb"] }));
    expect(within(dialog).getByTestId("publish-language-about-nb").textContent).toContain("Not on the site yet");
    expect(within(dialog).getByTestId("publish-language-lease-nb").textContent).toBe("Kari Nordmann is editing this now");
    expect(within(dialog).queryByTestId("publish-language-lease-en")).toBeNull();
    fireEvent.click(box(dialog, "nb"));
    await waitFor(() => expect(checked(fake).at(-1)).toEqual({ with: [], locales: ["en", "nb"] }));
    expect(await axeViolations()).toEqual([]);
  });

  it("can't tick one with changes to choose between, and links to the field", async () => {
    const { dialog } = await open(world({ conflicts: ["nb"] }));
    expect(box(dialog, "nb").disabled).toBe(true);
    const why = within(dialog).getByTestId("publish-language-left-out-nb");
    expect(why.textContent).toBe("Has changes to choose between");
    expect(within(why).getByRole("link").getAttribute("href")).toBe(`/admin/entries/${ID}?locale=nb&field=title&mode=edit`);
  });

  it("asks nothing about a language without changes, which can't be ticked", async () => {
    const { fake, dialog } = await open(world({ drafted: ["en"] }));
    expect(within(dialog).getByTestId("publish-language-left-out-nb").textContent).toBe("No changes");
    expect(box(dialog, "nb").disabled).toBe(true);
    expect(calls(fake, `/entries/${ID}/publish`, true).map((b) => b.locales)).toEqual([["en"], ["en"]]);
    await press(dialog, "publish-confirm");
    expect((await screen.findByTestId("toast")).textContent).toMatch(/English is published\.(?!.*draft)/);
  });

  it("sends nothing while no language is ticked", async () => {
    const { fake, dialog } = await open(world());
    fireEvent.click(box(dialog, "en"));
    const note = await within(dialog).findByTestId("publish-languages-unchosen");
    for (const id of ["publish-confirm", "publish-ask", "publish-schedule"]) expect(within(dialog).getByTestId<HTMLButtonElement>(id).disabled).toBe(true);
    expect(main(dialog).getAttribute("aria-describedby")).toBe(note.id);
    expect(checked(fake).map((b) => b.locales)).toEqual([["en"]]);
  });

  it("opened in a language without changes, ticks none of the others for the person and says why nothing can be published", async () => {
    const { dialog } = await open(world({ drafted: ["nb"], shared: false }), { locale: "en" });
    expect(ticks(dialog, "en", "nb")).toEqual([false, false]);
    await within(dialog).findByTestId("publish-languages-unchosen");
    expect(main(dialog).disabled).toBe(true);
    fireEvent.click(box(dialog, "nb"));
    expect(ticks(dialog, "en", "nb")).toEqual([false, true]);
    await waitFor(() => expect(main(dialog).disabled).toBe(false));
  });

  it("can't publish once the only ticked language is unticked", async () => {
    const { dialog } = await open(world({ drafted: ["nb"], shared: false }), { locale: "nb" });
    expect(ticks(dialog, "en", "nb")).toEqual([false, true]);
    fireEvent.click(box(dialog, "nb"));
    await within(dialog).findByTestId("publish-languages-unchosen");
    expect(main(dialog).disabled).toBe(true);
  });
});

describe("the fields all languages share", () => {
  it("names the languages on the site that get them", async () => {
    const { dialog } = await open(world({ locales: ["en", "nb", "sv"], shared: true, neverLive: ["sv"] }));
    expect(within(dialog).getByTestId("publish-languages-shared-fields").textContent).toBe("Shared fields also change on the site in English and Norwegian Bokmål.");
  });

  it("says nothing of them where no language is on the site", async () => {
    const { dialog } = await open(world({ shared: true, neverLive: ["en", "nb"] }));
    expect(within(dialog).queryByTestId("publish-languages-shared-fields")).toBeNull();
    // Nor do they go alone.
    fireEvent.click(box(dialog, "en"));
    await within(dialog).findByTestId("publish-languages-unchosen");
    expect(main(dialog).disabled).toBe(true);
  });

  it("go with the open language when nothing else changed", async () => {
    const { fake, dialog } = await open(world({ shared: true, drafted: [] }));
    expect(ticks(dialog, "en", "nb")).toEqual([false, false]);
    expect(main(dialog).textContent).toBe("Publish");
    await press(dialog, "publish-confirm");
    await waitFor(() => expect(published(fake)).toEqual([{ with: [], locales: ["en"] }]));
    expect((await screen.findByTestId("toast")).textContent).toContain("The shared fields are published.");
  });

  it("go alone when the person unticks every language, and move alone", async () => {
    const { fake, dialog } = await open(world({ shared: true, revisions: { invariant: 4, en: 9, nb: 7 } }));
    fireEvent.click(box(dialog, "en"));
    await within(dialog).findByTestId("publish-languages-shared");
    await waitFor(() => expect(checked(fake).at(-1)).toEqual({ with: [], locales: [] }));
    await press(dialog, "publish-ask");
    await press(dialog, "publish-request-confirm");
    await waitFor(() => expect(moved(fake)).toEqual([{ entry: ID, parts: ["invariant"], move: true, baseRevision: 4 }]));
  });
});

describe("asking for approval and scheduling", () => {
  it("moves the ticked languages and the shared fields, with the newest of their revisions", async () => {
    const { fake, dialog } = await open(world({ shared: true, revisions: { invariant: 4, en: 6, nb: 9 } }));
    await press(dialog, "publish-ask");
    expect(within(dialog).queryByTestId("publish-languages-all")).toBeNull();
    expect(within(dialog).getByTestId("publish-names").textContent).toBe("Packing list (English)");
    expect(within(dialog).getByTestId("publish-languages-shared-fields")).toBeTruthy();
    await press(dialog, "publish-request-confirm");
    await waitFor(() => expect(moved(fake)).toEqual([{ entry: ID, parts: ["en", "invariant"], move: true, baseRevision: 6 }]));
  });

  it("schedules the ticked language alone", async () => {
    const { fake, dialog } = await open(world({ revisions: { en: 6, nb: 9 } }));
    await press(dialog, "publish-schedule");
    await press(dialog, "publish-schedule-confirm");
    await waitFor(() => expect(moved(fake)).toEqual([{ entry: ID, parts: ["en"], move: true, baseRevision: 6 }]));
  });

  it("a matched list names every language that goes along, and moves them all with the newest of their revisions", async () => {
    const { fake, dialog } = await open(matchedWorld({ revisions: { en: 6, nb: 9 } }));
    await press(dialog, "publish-ask");
    expect(within(dialog).getByTestId("publish-languages-all").textContent).toBe("Every language with a draft goes along: English and Norwegian Bokmål.");
    await press(dialog, "publish-request-confirm");
    await waitFor(() => expect(moved(fake)).toEqual([{ entry: ID, parts: ["en", "nb"], move: true, baseRevision: 9 }]));
  });

  it("a matched list leaves out a language without a draft", async () => {
    const { fake, dialog } = await open(matchedWorld({ locales: ["en", "nb", "sv"], drafted: ["en", "sv"], revisions: { en: 6, sv: 7 } }));
    await press(dialog, "publish-ask");
    expect(within(dialog).getByTestId("publish-languages-all").textContent).toBe("Every language with a draft goes along: English and Swedish.");
    await press(dialog, "publish-request-confirm");
    await waitFor(() => expect(moved(fake)).toEqual([{ entry: ID, parts: ["en", "sv"], move: true, baseRevision: 7 }]));
  });

  it.each(["publish-ask", "publish-schedule"])("a matched list names the language that goes along incomplete, and what is missing in it (%s)", async (view) => {
    const { dialog } = await open(matchedWorld({ missing: ["nb"] }));
    await press(dialog, view);
    const unready = within(dialog).getByTestId("publish-language-unready-nb");
    expect(unready.textContent).toBe("Norwegian Bokmål isn't ready yet. 1 text is missing");
    expect(within(unready).getByRole("link").getAttribute("href")).toContain(`/admin/entries/${ID}?locale=nb&field=items`);
    expect(within(dialog).queryByTestId("publish-language-unready-en")).toBeNull();
    expect(within(dialog).getByTestId("publish-languages-all").textContent).toContain("can be completed in the request or taken out of it");
    expect(await axeViolations()).toEqual([]);
  });

  it("a matched list names a language that goes along and needs an entry that isn't live", async () => {
    const needs = problem(422, "validation", "requiredRefNotLive", "The entry can't be published", "Publish it first.", { errors: [{ pointer: "/fields/items", code: "requiredRefNotLive", message: "It isn't live.", entry: ID, locale: "nb", target: OTHER }] });
    const { dialog } = await open(matchedWorld(), { first: (call) => (pathOf(call) === `/entries/${ID}/publish` && (call.body as Body).locales?.includes("nb") ? needs : undefined) });
    await press(dialog, "publish-ask");
    expect(within(dialog).getByTestId("publish-language-unready-nb").textContent).toBe("Norwegian Bokmål isn't ready yet. It refers to an entry that isn't live yet.");
  });

  it("a matched list whose other language was saved since the check stops before anything moves, and then takes the new one", async () => {
    const at = matchedWorld({ revisions: { en: 6, nb: 9 } });
    const { fake, dialog } = await open(at);
    await press(dialog, "publish-ask");
    at.revisions = { en: 6, nb: 10 };
    await press(dialog, "publish-request-confirm");
    expect((await within(dialog).findByTestId("publish-changed")).textContent).toContain("Packing list changed after you ticked it");
    expect(calls(fake, "/changesets", false)).toEqual([]);
    expect(moved(fake)).toEqual([]);
    await press(dialog, "publish-ask");
    await press(dialog, "publish-request-confirm");
    await waitFor(() => expect(moved(fake)).toEqual([{ entry: ID, parts: ["en", "nb"], move: true, baseRevision: 10 }]));
  });

  it("a matched list published alone in one language isn't stopped by a save in another", async () => {
    const at = matchedWorld({ revisions: { en: 3, nb: 3 } });
    let left = 1;
    const { fake, dialog } = await open(at, {
      first: (call) => {
        if (pathOf(call) !== `/entries/${ID}/publish` || isDry(call) || left-- <= 0) return undefined;
        at.revisions = { en: 3, nb: 4 };
        return problem(409, "conflict", "badConfirmToken", "What was confirmed isn't what it is now.", "Run the dry run again.");
      },
    });
    await press(dialog, "publish-confirm");
    expect((await screen.findByTestId("toast")).textContent).toContain("English is published.");
    expect(published(fake)).toHaveLength(2);
  });

  it("where the site needs an approval, still asks which languages", async () => {
    const approval = problem(403, "refused", "approvalRequired", "Someone has to approve it.", "Ask.");
    const { fake, dialog } = await open(world(), { first: (call) => (pathOf(call) === `/entries/${ID}/publish` ? approval : undefined) });
    await within(dialog).findByTestId("publish-needs-approval");
    expect(ticks(dialog, "en", "nb")).toEqual([true, false]);
    await press(dialog, "publish-request-confirm");
    await waitFor(() => expect(moved(fake)).toEqual([{ entry: ID, parts: ["en"], move: true, baseRevision: 3 }]));
  });

  describe("by someone who may write and not publish", () => {
    const denied = problem(403, "forbidden", "missingPermission", "You may not publish this.", "Ask for the right.");
    const invalid = (locale: string): Answer => ({ status: 200, body: { valid: false, problem: null, problems: [{ entry: ID, problem: { code: "validation", reason: "requiredMissing", title: "No", detail: "No.", errors: [{ pointer: "/fields/title", code: "requiredMissing", message: "Title is required.", entry: ID, locale }] } }], problemCount: 1, warnings: [] } });

    it("asks validation about only the chosen languages and the shared fields that go", async () => {
      const { fake } = await open(world({ shared: true }), { first: (call) => (pathOf(call) === `/entries/${ID}/publish` ? denied : undefined) });
      const bodies = () => fake.calls.filter((c) => pathOf(c) === `/entries/${ID}/validate`).map((c) => c.body);
      await waitFor(() => expect(bodies()).toContainEqual({ locales: ["en"], invariant: true }));
      expect(bodies()).toContainEqual({ locales: ["en"] });
      expect(bodies()).not.toContainEqual({ locales: ["en"], invariant: false });
    });

    const unreadable = problem(403, "forbidden", "missingPermission", "You may not read the drafts.", "Ask for the right.");
    const refusing = (call: Call) => (pathOf(call) === `/entries/${ID}/publish` ? denied : pathOf(call) === `/entries/${ID}/drafts` ? unreadable : undefined);

    it("takes the shared fields along when the drafts can't be read, and says so", async () => {
      const { fake, dialog } = await open(world({ shared: true }), { first: refusing });
      expect((await within(dialog).findByTestId("publish-languages-shared-unknown")).textContent).toBe("The shared fields couldn't be checked. If they have changes, those go along too.");
      expect(fake.calls.filter((c) => pathOf(c) === `/entries/${ID}/validate`).map((c) => c.body)).toContainEqual({ locales: ["en"], invariant: true });
      await press(dialog, "publish-request-confirm");
      await waitFor(() => expect(moved(fake)).toEqual([{ entry: ID, parts: ["en", "invariant"], move: true }]));
    });

    it("of a matched list, takes the shared fields along too, and leaves the other languages to the core", async () => {
      const { fake, dialog } = await open(matchedWorld({ missing: ["nb"] }), { first: refusing });
      await within(dialog).findByTestId("publish-languages-shared-unknown");
      expect(within(dialog).getByTestId("publish-languages-all").textContent).toContain("Every language with a draft goes along.");
      expect(within(dialog).getByTestId("publish-language-unready-nb").textContent).toContain("1 text is missing");
      await press(dialog, "publish-request-confirm");
      await waitFor(() => expect(moved(fake)).toEqual([{ entry: ID, parts: ["en", "invariant"], move: true }]));
    });

    it("of a matched list, names the incomplete language that goes along", async () => {
      const { fake, dialog } = await open(matchedWorld({ missing: ["nb"] }), { first: (call) => (pathOf(call) === `/entries/${ID}/publish` ? denied : undefined) });
      expect((await within(dialog).findByTestId("publish-language-unready-nb")).textContent).toContain("Norwegian Bokmål isn't ready yet. 1 text is missing");
      await press(dialog, "publish-request-confirm");
      await waitFor(() => expect(moved(fake)).toEqual([{ entry: ID, parts: ["en", "nb"], move: true, baseRevision: 3 }]));
    });

    it("asks for the open language, past what is missing in another", async () => {
      const { fake, dialog } = await open(world(), { first: (call) => (pathOf(call) === `/entries/${ID}/publish` ? denied : pathOf(call) === `/entries/${ID}/validate` ? invalid("nb") : undefined) });
      await within(dialog).findByTestId("publish-needs-approval");
      expect(ticks(dialog, "en", "nb")).toEqual([true, false]);
      expect(within(dialog).getByTestId("publish-language-left-out-nb").textContent).toBe("1 text is missing");
      await press(dialog, "publish-request-confirm");
      await waitFor(() => expect(moved(fake).map((b) => b.parts)).toEqual([["en"]]));
    });

    it("where only some languages may be published, leaves the others out and says so", async () => {
      const { dialog } = await open(world(), { first: (call) => (pathOf(call) === `/entries/${ID}/publish` && (call.body as Body).locales?.includes("nb") ? denied : undefined) });
      expect(box(dialog, "nb").disabled).toBe(true);
      expect(within(dialog).getByTestId("publish-language-left-out-nb").textContent).toBe("You don't have permission to publish it.");
    });
  });
});

describe("a colleague who saves meanwhile", () => {
  const stale = problem(409, "conflict", "badConfirmToken", "What was confirmed isn't what it is now.", "Run the dry run again.");
  /** Refuses the first publish, after `change` happened. */
  const saving = (at: MatchedWorld, change: { [locale: string]: number }) => {
    let left = 1;
    return (call: Call): Answer | undefined => {
      if (pathOf(call) !== `/entries/${ID}/publish` || isDry(call) || left-- <= 0) return undefined;
      at.revisions = { ...at.revisions, ...change };
      return stale;
    };
  };

  it("in a language that stays a draft: checks again and publishes, without a warning", async () => {
    const at = world({ revisions: { en: 3, nb: 3 } });
    const { fake, dialog } = await open(at, { first: saving(at, { nb: 4 }) });
    await press(dialog, "publish-confirm");
    expect((await screen.findByTestId("toast")).textContent).toContain("English is published.");
    expect(checked(fake)).toHaveLength(2);
    expect(published(fake)).toEqual([{ with: [], locales: ["en"] }, { with: [], locales: ["en"] }]);
  });

  it("in a language that goes out: stops and says so", async () => {
    const at = world({ revisions: { en: 3, nb: 3 } });
    const { fake, dialog } = await open(at, { first: saving(at, { en: 4 }) });
    await press(dialog, "publish-confirm");
    expect((await within(dialog).findByTestId("publish-changed")).textContent).toContain("Packing list changed after you ticked it");
    expect(published(fake)).toHaveLength(1);
  });
});

it("names the languages that stay behind when several entries go out", async () => {
  const { fake, dialog } = await open(world({ others: [{ id: OTHER, title: "Second checklist" }] }));
  fireEvent.click(await within(dialog).findByRole("checkbox", { name: "Second checklist" }));
  await waitFor(() => expect(main(dialog).textContent).toBe("Publish 2 entries"));
  await press(dialog, "publish-confirm");
  await waitFor(() => expect(published(fake)).toEqual([{ with: [OTHER], locales: ["en"] } satisfies Json]));
  expect((await screen.findByTestId("toast")).textContent).toContain("2 entries are published. Packing list still has drafts in Norwegian Bokmål.");
});
