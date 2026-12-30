// Undo in a field open over the page (#827): after removing an item of a matched list, Undo puts it back in this
// language through the core; the other language gets the item back with empty text, and the surface says which
// languages lost their text and that it is in History. Its write is not refused.
import { AppProvider } from "../src/app.js";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { QueryClientProvider } from "@tanstack/react-query";
import { useRef, useState } from "react";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { I18nProvider } from "../src/i18n/i18n.js";
import { FieldSurface, type SurfaceControl } from "../src/editor/surface/FieldSurface.js";
import { PreviewChannel } from "../src/editor/preview/link.js";
import { formHost, ScratchForm, type Scratch } from "../testing/editorStory.js";
import { fakeHost, servicesFor, testQueryClient } from "../testing/fakeHost.js";

beforeEach(() => {
  (window as unknown as { happyDOM: { setViewport(v: { width: number; height: number }): void } }).happyDOM.setViewport({ width: 1200, height: 900 });
});
afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
});

const input = (key: string, label: string, name: string) => ({ key, type: "input", sys: { ref: null }, fields: { label, name } });

const scratch: Scratch = {
  localized: true,
  fields: [{ key: "inputs", kind: "components", label: "Inputs", localized: true, matched: true, components: ["input"], default: [] }],
  types: [
    {
      key: "input",
      kind: "component",
      name: "Input",
      label: "Input",
      fields: [
        { key: "label", kind: "text", label: "Label", required: true },
        { key: "name", kind: "text", label: "Name", matchedInvariant: true, nullable: true },
      ],
    },
  ],
  values: { inputs: [input("a1", "Your name", "name"), input("a2", "Your email", "email")] },
  otherLanguages: ["nb"],
  otherValues: { nb: { inputs: [input("a1", "Ditt navn", "name"), input("a2", "Din e-post", "email")] } },
};

function Page() {
  const [path] = useState("inputs");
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
  it("asks before the removal, puts the item back, and says which language's text is now empty and in History, without a refused write", async () => {
    const fake = open();
    const remove = await screen.findByRole("button", { name: /Remove Input: Your email/ });
    fireEvent.click(remove);
    const question = await screen.findByRole("alertdialog");
    expect(question.textContent).toContain("Norwegian Bokmål");
    fireEvent.click(screen.getByRole("button", { name: "Remove from every language" }));
    await waitFor(() => expect(screen.queryByRole("button", { name: /Remove Input: Your email/ })).toBeNull());
    await waitFor(() => expect(fake.calls.some((c) => c.method === "PATCH")).toBe(true));
    // Nothing is refused or waiting.
    expect(screen.queryByTestId("field-refused")).toBeNull();
    // Undo changes is offered once the write is saved.
    const undo = await screen.findByTestId<HTMLButtonElement>("field-surface-undo");
    await waitFor(() => expect(undo.disabled).toBe(false));
    fireEvent.click(undo);
    await waitFor(() => expect(screen.getByDisplayValue("Your email")).toBeTruthy());
    const message = await screen.findByTestId("matched-undo-texts");
    expect(message.textContent).toBe("The item is back with empty text in Norwegian Bokmål. The text is in History and can be brought back.");
    expect(screen.queryByTestId("field-refused")).toBeNull();
    // The undo write inserted the item back, as an ordinary update.
    const patches = fake.calls.filter((c) => c.method === "PATCH").map((c) => c.body as { ops?: { op: string; path: string }[] });
    expect(patches.at(-1)?.ops).toContainEqual(expect.objectContaining({ op: "insert", path: "inputs" }));
  });
});
