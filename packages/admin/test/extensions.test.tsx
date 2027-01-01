// Admin extensions in a form (ADR 0047, docs/spec/13-admin.md#extensions): the extension's editor is chosen for a
// field that names it, loaded once, and replaced by the built-in editor, with a hint, when it cannot be used.
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { useEffect, useState, type ReactNode } from "react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { AdminExtension, EditorProps } from "@aronia-cms/admin-extensions";
import type { AdminExtensionConfig } from "../src/config.js";
import { FormSections } from "../src/editor/Form.js";
import { WriteDocument } from "../src/editor/write/WriteDocument.js";
import { builtInEditors } from "../src/editor/builtins.js";
import { onPageFields } from "../src/editor/preview/pageFields.js";
import { readForm } from "../src/model/form.js";
import { en } from "../src/i18n/en.js";
import { nb } from "../src/i18n/nb.js";
import { da } from "../src/i18n/da.js";
import { sv } from "../src/i18n/sv.js";
import { de } from "../src/i18n/de.js";
import { fr } from "../src/i18n/fr.js";
import { rememberHeight, resetExtensionHeightsForTests } from "../src/extensions/heights.js";
import { ExtensionFieldEditor, resetExtensionEditorsForTests, resetExtensionReportsForTests } from "../src/extensions/ExtensionFieldEditor.js";
import { EXTENSION_LOAD_TIMEOUT_MS, extensionLoader, resetExtensionsForTests } from "../src/extensions/loader.js";
import {
  Button,
  CheckboxField,
  FieldProblems,
  Notice,
  SelectField,
  TextInputField,
  TimeField,
  useAdminLanguage,
  useAuthoring,
  useMessages,
} from "../src/extensions/runtime.js";
import { FakeAdmin, fakeHost, servicesFor, testQueryClient, type Json, type RenderOptions } from "../testing/fakeHost.js";
import { formHost, ScratchForm, type Scratch, type ScratchView } from "../testing/editorStory.js";
import { StoryRouter } from "../testing/StoryRouter.js";

const WEEK: AdminExtensionConfig = {
  name: "week",
  api: 1,
  base: "/admin/static/ext/week/",
  script: "index-abc123.js",
  styles: [],
  editors: ["week"],
};

const originalImportScript = extensionLoader.importScript;

beforeEach(() => {
  resetExtensionsForTests();
  resetExtensionEditorsForTests();
  resetExtensionReportsForTests();
  extensionLoader.importScript = originalImportScript;
});

afterEach(() => {
  cleanup();
  resetExtensionsForTests();
  resetExtensionEditorsForTests();
  resetExtensionReportsForTests();
  extensionLoader.importScript = originalImportScript;
  vi.useRealTimers();
  vi.restoreAllMocks();
  sessionStorage.clear();
  localStorage.clear();
  resetExtensionHeightsForTests();
});

interface Shown {
  result: ReturnType<typeof render>;
  host: ReturnType<typeof fakeHost>;
  view: () => ScratchView;
}

function show(
  scratch: Scratch,
  extensions: readonly AdminExtensionConfig[] = [WEEK],
  options: Pick<RenderOptions, "browserLanguages" | "languages"> = {},
): Shown {
  const host = fakeHost(formHost(scratch));
  let view: ScratchView | undefined;
  const result = render(
    <FakeAdmin services={servicesFor(host, { extensions, ...options })} queries={testQueryClient()}>
      <StoryRouter path="/entries/sample">
        <ScratchForm scratch={scratch}>
          {(v) => {
            view = v;
            return (
              <form className="editor-form" aria-label="Sample" onSubmit={(event) => event.preventDefault()}>
                {scratch.writeMode ? <WriteDocument type={v.type} /> : <FormSections fields={v.type.fields} owner={{ type: "sample" }} />}
              </form>
            );
          }}
        </ScratchForm>
      </StoryRouter>
    </FakeAdmin>,
  );
  return { result, host, view: () => view! };
}

function serves(module: AdminExtension | unknown, requested?: string[]): void {
  extensionLoader.importScript = async (url: string) => {
    requested?.push(url);
    return { default: module };
  };
}

function editorWith(component: (props: EditorProps) => ReactNode, labelling?: "input" | "group"): AdminExtension {
  return { editors: { week: { component, ...(labelling ? { labelling } : {}) } } };
}

const field = (extra: { [key: string]: Json } = {}): Json => ({ key: "week", kind: "text", label: "Week", editor: "week/week", nullable: true, ...extra });

describe("choosing and loading an extension's editor", () => {
  it("shows the extension's editor with the field's props and gives back the value", async () => {
    let latest: EditorProps | undefined;
    serves(
      editorWith((props) => {
        latest = props;
        return (
          <div data-testid="week-editor">
            <button type="button" onClick={() => props.onChange?.("2026-W02")}>next week</button>
          </div>
        );
      }),
    );
    const shown = show({
      fields: [field({ placeholder: "Pick a week" })],
      values: { week: "2026-W01" },
    });
    await screen.findByTestId("week-editor");
    expect(screen.queryByRole("textbox", { name: "Week" })).toBeNull();
    expect(latest).toBeDefined();
    expect(latest!.label).toBe("Week");
    expect(latest!.value).toBe("2026-W01");
    expect(latest!.readOnly).toBe(false);
    expect(latest!.invalid).toBe(false);
    expect(latest!.placeholder).toBe("Pick a week");
    expect(latest!.problems).toEqual([]);
    expect(latest!.field).toEqual({ key: "week", kind: "text", required: false });
    expect(latest!.id.length).toBeGreaterThan(0);
    expect(latest!.describedBy).toBeUndefined();

    fireEvent.click(screen.getByRole("button", { name: "next week" }));
    expect(shown.view().session.valueAt("week")).toBe("2026-W02");
    await act(async () => {
      await shown.view().session.flush();
    });
    const writes = shown.host.calls.filter((call) => call.method === "PATCH");
    expect(writes).toHaveLength(1);
    expect((writes[0]!.body as { set?: { [path: string]: Json } }).set).toEqual({ week: "2026-W02" });
  });

  it("imports the extension once for several fields, and shows the loading indicator with nothing typeable until it loads", async () => {
    let releaseScript: (value: unknown) => void = () => undefined;
    const requested: string[] = [];
    extensionLoader.importScript = (url: string) => {
      requested.push(url);
      return new Promise((resolve) => {
        releaseScript = resolve;
      });
    };
    // happy-dom refuses external stylesheets at once; hold the link unconnected so the test decides when it loads.
    const links: HTMLLinkElement[] = [];
    const appendChild = document.head.appendChild.bind(document.head);
    vi.spyOn(document.head, "appendChild").mockImplementation(<T extends Node>(node: T): T => {
      if (node instanceof HTMLLinkElement && node.rel === "stylesheet") {
        links.push(node);
        return node;
      }
      return appendChild(node);
    });
    const shown = show(
      {
        fields: [field({ key: "week", label: "Week" }), field({ key: "nextWeek", label: "Next week" })],
        values: { week: "2026-W01", nextWeek: "2026-W02" },
      },
      [{ ...WEEK, styles: ["index-9b1c.css"] }],
    );
    await waitFor(() => expect(requested).toEqual(["/admin/static/ext/week/index-abc123.js"]));
    await waitFor(() => expect(screen.getAllByRole("status").map((node) => node.textContent)).toEqual(["Loading…", "Loading…"]));
    expect(screen.queryAllByRole("textbox")).toHaveLength(0);
    expect(screen.queryByTestId("ext-editor")).toBeNull();

    await waitFor(() => expect(links).toHaveLength(1));
    const link = links[0]!;
    expect(link.rel).toBe("stylesheet");
    expect(link.getAttribute("data-aronia-extension-style")).toBe("/admin/static/ext/week/index-9b1c.css");
    // The script is ready, but the stylesheet is still loading: the editor waits for both.
    await act(async () => {
      releaseScript({ default: editorWith(() => <div data-testid="ext-editor">week editor</div>) });
    });
    expect(screen.getAllByRole("status")).toHaveLength(2);
    fireEvent.load(link);
    await waitFor(() => expect(screen.getAllByTestId("ext-editor")).toHaveLength(2));
    expect(requested).toEqual(["/admin/static/ext/week/index-abc123.js"]);
    expect(shown.view().session.valueAt("nextWeek")).toBe("2026-W02");
  });

  it("keeps a place as high as the editor was last time while it loads", async () => {
    extensionLoader.importScript = () => new Promise(() => undefined);
    rememberHeight("week/week", 312);
    show({ fields: [field(), field({ key: "nextWeek", label: "Next week" })], values: { week: "2026-W01" } });
    const boxes = await screen.findAllByTestId("extension-loading");
    // The one without a value hasn't been seen: one control's height.
    expect(boxes.map((box) => box.style.getPropertyValue("--extension-height"))).toEqual(["312px", "40px"]);
  });

  it("keeps the built-in editor, silently, when no extension of the field's name is registered", async () => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    const requested: string[] = [];
    serves(editorWith(() => <div data-testid="ext-editor">week editor</div>), requested);
    show({ fields: [field()], values: { week: "2026-W01" } }, []);
    const input = await screen.findByRole<HTMLInputElement>("textbox", { name: "Week" });
    expect(input.value).toBe("2026-W01");
    expect(screen.queryByTestId("ext-editor")).toBeNull();
    expect(screen.queryByTestId("extension-fallback")).toBeNull();
    expect(requested).toEqual([]);
    expect(errors).not.toHaveBeenCalled();
  });

  it("uses the built-in editor of the field's kind and format when the extension has another name", async () => {
    const requested: string[] = [];
    serves(editorWith(() => <div data-testid="ext-editor">week editor</div>), requested);
    show(
      { fields: [{ key: "week", kind: "text", format: "email", label: "Week", editor: "other/week", nullable: true }], values: { week: "a@example.com" } },
      [WEEK],
    );
    const input = await screen.findByRole<HTMLInputElement>("textbox", { name: "Week" });
    expect(input.value).toBe("a@example.com");
    expect(requested).toEqual([]);
  });

  it("renders in a nested plain object, a list item and write mode", async () => {
    const paths: string[] = [];
    serves(
      editorWith((props) => {
        paths.push(props.id);
        return <div data-testid={`ext-${props.id}`}>{String(props.value ?? "")}</div>;
      }),
    );
    const scratch: Scratch = {
      writeMode: true,
      fields: [
        { key: "meta", kind: "object", object: "WeekMeta", label: "Meta" },
        { key: "items", kind: "components", components: ["item"], label: "Items", default: [] },
      ],
      objects: [{ name: "WeekMeta", fields: [field({ key: "week", label: "Meta week" })] }],
      types: [{ key: "item", kind: "component", name: "Item", fields: [field({ key: "week", label: "Item week" })] }],
      values: {
        meta: { week: "2026-W01" },
        items: [{ key: "i1", type: "item", sys: { ref: null }, fields: { week: "2026-W02" } }],
      },
    };
    show(scratch);
    const meta = await screen.findByTestId("ext-f-meta-week");
    expect(meta.textContent).toBe("2026-W01");
    expect(await screen.findByTestId("ext-f-items-k-i1-week")).toBeTruthy();
    expect(screen.getByTestId("ext-f-items-k-i1-week").textContent).toBe("2026-W02");
    expect(document.querySelector('[data-path="meta.week"]')).toBeTruthy();
    expect(document.querySelector('[data-testid="write-document"]')).toBeTruthy();
    expect(new Set(paths)).toEqual(new Set(["f-meta-week", "f-items-k-i1-week"]));
  });

  it("tells the extension the field's problems with paths relative to the field", async () => {
    let latest: EditorProps | undefined;
    serves(
      editorWith((props) => {
        latest = props;
        return <div data-testid="week-editor">editor</div>;
      }),
    );
    show(
      {
        fields: [field({ key: "schedule", kind: "object", object: "Schedule", label: "Schedule" })],
        objects: [{ name: "Schedule", fields: [{ key: "monday", kind: "text", label: "Monday" }] }],
        values: { schedule: { monday: "09:00" } },
        checked: [{ field: "schedule.monday", message: "Pick another time" }],
      },
      [{ ...WEEK, editors: ["week"] }],
    );
    await screen.findByTestId("week-editor");
    expect(latest!.invalid).toBe(true);
    expect(latest!.problems).toEqual([{ path: "monday", code: "invalid", message: "Pick another time" }]);
  });
});

describe("when an extension cannot be used", () => {
  const expectFallback = async (value = "2026-W01") => {
    const input = await screen.findByRole<HTMLInputElement>("textbox", { name: "Week" });
    expect(input.value).toBe(value);
    expect(await screen.findByTestId("extension-fallback")).toBeTruthy();
    expect(screen.getByTestId("extension-fallback").textContent).toBe("The usual editor isn't available now, so here is a simpler one. It saves as usual.");
    expect(screen.queryByTestId("ext-editor")).toBeNull();
  };

  it("falls back to the built-in editor when the extension was built for another API version, without loading it", async () => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    const requested: string[] = [];
    serves(editorWith(() => <div data-testid="ext-editor">week editor</div>), requested);
    show({ fields: [field()], values: { week: "2026-W01" } }, [{ ...WEEK, api: 2 }]);
    await expectFallback();
    expect(requested).toEqual([]);
    expect(errors.mock.calls.flat().join(" ")).toContain("API 2");
    expect(errors.mock.calls.flat().join(" ")).toContain("API 1");
  });

  it("falls back to the built-in editor when the import fails", async () => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    extensionLoader.importScript = async () => {
      throw new Error("network down");
    };
    show({ fields: [field()], values: { week: "2026-W01" } });
    await expectFallback();
    const said = errors.mock.calls.flat().map((part) => (part instanceof Error ? part.message : String(part))).join(" ");
    expect(said).toContain("network down");
    expect(said).toContain("week");
  });

  it("tries again in the next form after a failed load, and not in the form that fell back", async () => {
    vi.spyOn(console, "error").mockImplementation(() => undefined);
    let asked = 0;
    extensionLoader.importScript = async () => {
      asked++;
      if (asked === 1) throw new Error("network down");
      return { default: editorWith(() => <div data-testid="ext-editor">week editor</div>) };
    };
    const first = show({ fields: [field()], values: { week: "2026-W01" } });
    await expectFallback();
    act(() => first.view().session.set("week", "2026-W02"));
    expect(screen.getByTestId("extension-fallback")).toBeTruthy();
    expect(asked).toBe(1);
    first.result.unmount();

    show({ fields: [field()], values: { week: "2026-W01" } });
    expect(await screen.findByTestId("ext-editor")).toBeTruthy();
    expect(asked).toBe(2);
  });

  it("falls back to the built-in editor when the module exports no such editor", async () => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    serves({ editors: { other: { component: () => <div data-testid="ext-editor">other</div> } } });
    show({ fields: [field()], values: { week: "2026-W01" } });
    await expectFallback();
    expect(errors.mock.calls.flat().join(" ")).toContain("exports no editor named 'week'");
  });

  it("falls back to the built-in editor when the module has no default export", async () => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    extensionLoader.importScript = async () => ({ named: true });
    show({ fields: [field()], values: { week: "2026-W01" } });
    await expectFallback();
    expect(errors.mock.calls.flat().join(" ")).toContain("no default export");
  });

  it("falls back after 10 seconds, and stays there when the import arrives later, showing the form's latest value", async () => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    let release: (value: unknown) => void = () => undefined;
    extensionLoader.importScript = () =>
      new Promise((resolve) => {
        release = resolve;
      });
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const shown = show({ fields: [field()], values: { week: "2026-W01" } });
    await waitFor(() => expect(screen.getByRole("status").textContent).toBe("Loading…"));
    expect(screen.queryByRole("textbox")).toBeNull();
    await act(async () => {
      await vi.advanceTimersByTimeAsync(EXTENSION_LOAD_TIMEOUT_MS);
    });
    expect(await screen.findByTestId("extension-fallback")).toBeTruthy();
    expect(screen.getByRole<HTMLInputElement>("textbox", { name: "Week" }).value).toBe("2026-W01");
    expect(errors.mock.calls.flat().join(" ")).toContain("10 seconds");

    act(() => shown.view().session.set("week", "2026-W09"));
    expect(screen.getByRole<HTMLInputElement>("textbox", { name: "Week" }).value).toBe("2026-W09");

    await act(async () => {
      release({ default: editorWith(() => <div data-testid="ext-editor">late editor</div>) });
      await Promise.resolve();
    });
    expect(screen.queryByTestId("ext-editor")).toBeNull();
    expect(screen.getByTestId("extension-fallback")).toBeTruthy();
    expect(screen.getByRole<HTMLInputElement>("textbox", { name: "Week" }).value).toBe("2026-W09");
  });

  it("falls back to the built-in editor when the editor throws while rendering, and keeps the form's latest value", async () => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    serves(
      editorWith(() => {
        throw new Error("render broke");
      }),
    );
    const shown = show({ fields: [field()], values: { week: "2026-W01" } });
    await expectFallback();
    expect(errors.mock.calls.flat().map((part) => (part instanceof Error ? part.message : String(part))).join(" ")).toContain("render broke");
    act(() => shown.view().session.set("week", "2026-W05"));
    expect(screen.getByRole<HTMLInputElement>("textbox", { name: "Week" }).value).toBe("2026-W05");
    expect(screen.getByTestId("extension-fallback")).toBeTruthy();
  });

  it("falls back to the built-in editor when the editor throws in an effect, and keeps the form's value", async () => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    serves(
      editorWith(() => {
        useEffect(() => {
          throw new Error("effect broke");
        }, []);
        return <div data-testid="ext-editor">editor</div>;
      }),
    );
    show({ fields: [field()], values: { week: "2026-W01" } });
    await expectFallback("2026-W01");
    expect(errors.mock.calls.flat().map((part) => (part instanceof Error ? part.message : String(part))).join(" ")).toContain("effect broke");
  });

  it("keeps a name on the built-in editor when the extension labels its own as a group", async () => {
    vi.spyOn(console, "error").mockImplementation(() => undefined);
    serves(
      editorWith(() => {
        throw new Error("render broke");
      }, "group"),
    );
    show({ fields: [field()], values: { week: "2026-W01" } });
    await expectFallback();
    expect(document.querySelector('label[for="f-week"]')?.textContent).toBe("Week");
  });

  it("keeps a group around built-in controls when the extension labels its own as one input", async () => {
    vi.spyOn(console, "error").mockImplementation(() => undefined);
    serves(
      editorWith(() => {
        throw new Error("render broke");
      }, "input"),
    );
    show({
      fields: [field({ key: "schedule", kind: "object", object: "Schedule", label: "Schedule" })],
      objects: [{ name: "Schedule", fields: [{ key: "monday", kind: "text", label: "Monday" }] }],
      values: { schedule: { monday: "09:00" } },
    });
    await screen.findByTestId("extension-fallback");
    expect(screen.getByRole("group", { name: "Schedule" }).contains(screen.getByRole("textbox", { name: "Monday" }))).toBe(true);
  });

  it("says nothing about saving when the field can't be changed", async () => {
    vi.spyOn(console, "error").mockImplementation(() => undefined);
    show({ fields: [field()], values: { week: "2026-W01" }, readOnly: true }, [{ ...WEEK, api: 2 }]);
    expect((await screen.findByTestId("extension-fallback")).textContent).toBe("The usual editor isn't available now, so here is a simpler one.");
  });

  it("mounts the built-in editor once when the extension's editor throws", async () => {
    vi.spyOn(console, "error").mockImplementation(() => undefined);
    let broken = false;
    let again: () => void = () => undefined;
    serves(
      editorWith(() => {
        const [, draw] = useState(0);
        again = () => draw((n) => n + 1);
        if (broken) throw new Error("render broke");
        return <div data-testid="ext-editor">editor</div>;
      }),
    );
    show({ fields: [field()], values: { week: "2026-W01" } });
    await screen.findByTestId("ext-editor");
    const seen = new Set<Node>();
    const observer = new MutationObserver((records) => {
      for (const record of records) for (const node of record.addedNodes) if (node instanceof Element && (node.matches(".extension-fallback") || node.querySelector(".extension-fallback"))) seen.add(node);
    });
    observer.observe(document.body, { childList: true, subtree: true });
    broken = true;
    act(() => again());
    await expectFallback();
    await act(async () => Promise.resolve());
    observer.disconnect();
    expect(seen.size).toBe(1);
  });

  it("does not lose the value when an event handler in the editor throws", async () => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    serves(
      editorWith((props) => (
        <button
          data-testid="ext-editor"
          type="button"
          onClick={() => {
            props.onChange?.("2026-W03");
            throw new Error("click broke");
          }}
        >
          change
        </button>
      )),
    );
    const shown = show({ fields: [field()], values: { week: "2026-W01" } });
    await screen.findByTestId("ext-editor");
    fireEvent.click(screen.getByTestId("ext-editor"));
    expect(shown.view().session.valueAt("week")).toBe("2026-W03");
    await act(async () => {
      await shown.view().session.flush();
    });
    const writes = shown.host.calls.filter((call) => call.method === "PATCH");
    expect((writes[0]!.body as { set?: { [path: string]: Json } }).set).toEqual({ week: "2026-W03" });
    expect(errors).toHaveBeenCalled();
  });

  it("does nothing when the editor calls onChange while read-only or after it unmounts", async () => {
    let captured: EditorProps | undefined;
    serves(
      editorWith((props) => {
        captured = props;
        return <div data-testid="ext-editor">editor</div>;
      }),
    );
    const readOnly = show({ fields: [field()], values: { week: "2026-W01" }, readOnly: true });
    await screen.findByTestId("ext-editor");
    expect(captured!.readOnly).toBe(true);
    act(() => captured!.onChange?.("2026-W09"));
    expect(readOnly.view().session.valueAt("week")).toBe("2026-W01");
    cleanup();
    resetExtensionsForTests();
    resetExtensionEditorsForTests();

    const writable = show({ fields: [field()], values: { week: "2026-W01" } });
    await screen.findByTestId("ext-editor");
    act(() => captured!.onChange?.("2026-W08"));
    expect(writable.view().session.valueAt("week")).toBe("2026-W08");
    writable.result.unmount();
    captured!.onChange?.("2026-W07");
    expect(writable.view().session.valueAt("week")).toBe("2026-W08");
  });

  it("gives null, never undefined, for an empty field and accepts null to clear it", async () => {
    let latest: EditorProps | undefined;
    serves(
      editorWith((props) => {
        latest = props;
        return <button type="button" data-testid="clear" onClick={() => props.onChange?.(null)}>clear</button>;
      }),
    );
    const shown = show({ fields: [field({ nullable: true })], values: { week: "2026-W01" } });
    const clear = await screen.findByTestId("clear");
    expect(latest!.value).toBe("2026-W01");
    fireEvent.click(clear);
    await waitFor(() => expect(shown.view().session.valueAt("week")).toBeNull());
    cleanup();
    resetExtensionsForTests();
    resetExtensionEditorsForTests();
    resetExtensionReportsForTests();
    serves(
      editorWith((props) => {
        latest = props;
        return <div data-testid="ext-empty">empty</div>;
      }),
    );
    show({ fields: [field({ nullable: true })], values: {} });
    await screen.findByTestId("ext-empty");
    expect(latest!.value).toBeNull();
  });

  it("turns an undefined value from outside into null", async () => {
    let latest: EditorProps | undefined;
    serves(
      editorWith((props) => {
        latest = props;
        return <div data-testid="ext-direct">direct</div>;
      }),
    );
    const scratch: Scratch = { fields: [field({ nullable: true })], values: {} };
    const host = fakeHost(formHost(scratch));
    render(
      <FakeAdmin services={servicesFor(host, { extensions: [WEEK] })} queries={testQueryClient()}>
        <StoryRouter path="/entries/sample">
          <ScratchForm scratch={scratch}>
            {(view) => {
              const def = view.type.fields[0]!;
              return (
                <ExtensionFieldEditor
                  config={WEEK}
                  editorName="week"
                  fallback={builtInEditors().find(def)!}
                  field={def}
                  owner={{ type: "sample" }}
                  path={def.key}
                  value={undefined}
                  id="direct"
                  describedBy={undefined}
                  label="Week"
                  readOnly={false}
                  invalid={false}
                  onChange={() => undefined}
                  onBlur={() => undefined}
                />
              );
            }}
          </ScratchForm>
        </StoryRouter>
      </FakeAdmin>,
    );
    await screen.findByTestId("ext-direct");
    expect(latest!.value).toBeNull();
  });

  it("keeps a whole object value and its nested problems, and leaves the form's other fields alone", async () => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    let captured: EditorProps | undefined;
    serves(
      editorWith((props) => {
        captured = props;
        return <button type="button" data-testid="set" onClick={() => props.onChange?.({ monday: "08:00" })}>set</button>;
      }),
    );
    const shown = show({
      fields: [field({ key: "schedule", kind: "object", object: "Schedule", label: "Schedule" }), { key: "other", kind: "text", label: "Other", nullable: true }],
      objects: [{ name: "Schedule", fields: [{ key: "monday", kind: "text", label: "Monday" }, { key: "tuesday", kind: "text", label: "Tuesday" }] }],
      values: { schedule: { monday: "09:00", tuesday: "10:00" }, other: "unchanged" },
    });
    await screen.findByTestId("set");
    expect(captured!.value).toEqual({ monday: "09:00", tuesday: "10:00" });
    fireEvent.click(screen.getByTestId("set"));
    expect(shown.view().session.valueAt("schedule")).toEqual({ monday: "08:00" });
    expect(shown.view().session.valueAt("other")).toBe("unchanged");
    expect(errors).not.toHaveBeenCalled();
  });
});

describe("the admin's extension runtime", () => {
  it("gives the admin's language and messages with English fallback, the Authoring client and the admin's components", async () => {
    let language = "";
    let greeting = "";
    let english = "";
    let authoring: unknown;
    serves(
      editorWith((props) => {
        const lang = useAdminLanguage();
        const t = useMessages({
          en: { greeting: "Hello {name}, {count} weeks", onlyEnglish: "English only" },
          nb: { greeting: "Hei {name}, {count} uker" },
        });
        language = lang;
        greeting = t("greeting", { name: "Ola", count: 2 });
        english = t("onlyEnglish");
        authoring = useAuthoring();
        return (
          <div data-testid="ext-editor">
            <Notice tone="info" title="Notice">Something to know</Notice>
            <TextInputField label="Text" value={String(props.value ?? "")} onChange={() => undefined} />
            <SelectField label="Choice" value="a" onChange={() => undefined} options={[{ id: "a", label: "A" }]} />
            <CheckboxField isSelected onChange={() => undefined}>Checked</CheckboxField>
            <TimeField label="Opens" value="09:30:00" onChange={() => undefined} />
            <FieldProblems id="p" problems={[{ path: "", code: "invalid", message: "Pick another week" }]} />
            <Button onPress={() => undefined} aria-expanded={false} aria-controls="p">Press</Button>
          </div>
        );
      }),
    );
    show({ fields: [field()], values: { week: "2026-W01" } }, [WEEK], { browserLanguages: ["nb-NO"] });
    await screen.findByTestId("ext-editor");
    expect(language).toBe("nb");
    expect(greeting).toBe("Hei Ola, 2 uker");
    expect(english).toBe("English only");
    expect(typeof (authoring as { call?: unknown }).call).toBe("function");
    expect(screen.getByText("Something to know")).toBeTruthy();
    expect(screen.getByRole("textbox", { name: "Text" })).toBeTruthy();
    expect(screen.getByRole("button", { name: /Choice/ })).toBeTruthy();
    expect(screen.getByRole("checkbox")).toBeTruthy();
    expect(screen.getByRole("group", { name: "Opens" }).textContent).toContain("09:30");
    expect(document.querySelector('#p [data-code="invalid"]')?.textContent).toBe("Pick another week");
    expect(screen.getByRole("button", { name: "Press" }).getAttribute("aria-expanded")).toBe("false");
  });

  it("has the fallback hint in all six UI languages", () => {
    for (const catalog of [en, nb, da, sv, de, fr]) {
      expect(catalog["form.extensionFallback"].length).toBeGreaterThan(0);
      expect(catalog["form.extensionFallback.saved"].length).toBeGreaterThan(0);
    }
  });

  it("re-reads a field's labelling when the extension loads", async () => {
    let release: (value: unknown) => void = () => undefined;
    extensionLoader.importScript = () =>
      new Promise((resolve) => {
        release = resolve;
      });
    show({ fields: [field()], values: { week: "2026-W01" } });
    expect((await screen.findByText("Week")).tagName).toBe("LABEL");
    await act(async () => {
      release({
        default: editorWith((props) => <input id={props.id} aria-label={props.label} value={String(props.value ?? "")} onChange={() => undefined} />, "group"),
      });
    });
    await waitFor(() => expect(screen.getByText("Week").tagName).toBe("SPAN"));
    expect(screen.getByRole("textbox", { name: "Week" })).toBeTruthy();
  });

  it("lets an input editor draw one labelled control with TextInputField, SelectField and TimeField", async () => {
    serves(
      editorWith((props) => {
        const describedBy = `hint-${props.field.key}`;
        if (props.field.key === "title") {
          return (
            <>
              <TextInputField id={props.id} label={props.label} hideLabel describedBy={describedBy} isReadOnly={false} isInvalid={false} value={String(props.value ?? "")} onChange={(next) => props.onChange(next)} />
              <span id={describedBy}>Title help</span>
            </>
          );
        }
        if (props.field.key === "size") {
          return (
            <>
              <SelectField id={props.id} label={props.label} hideLabel describedBy={describedBy} isReadOnly={false} isInvalid={false} value={String(props.value ?? "s")} onChange={(next) => props.onChange(next)} options={[{ id: "s", label: "Small" }, { id: "m", label: "Medium" }]} />
              <span id={describedBy}>Size help</span>
            </>
          );
        }
        return (
          <>
            <TimeField id={props.id} label={props.label} hideLabel describedBy={describedBy} isReadOnly={false} isInvalid={false} value={typeof props.value === "string" ? props.value : null} onChange={(next) => props.onChange(next)} />
            <span id={describedBy}>Opens help</span>
          </>
        );
      }, "input"),
    );
    show({
      fields: [
        field({ key: "title", label: "Title" }),
        field({ key: "size", label: "Size" }),
        field({ key: "opens", label: "Opens" }),
      ],
      values: { title: "Hello", size: "s", opens: "09:00:00" },
    });
    const title = await screen.findByRole("textbox", { name: "Title" });
    expect(title.getAttribute("aria-describedby")).toContain("hint-title");
    expect((document.querySelector('[data-path="title"] .form-field-head label') as HTMLLabelElement).htmlFor).toBe(title.id);
    const size = screen.getByRole("button", { name: /Size/ });
    expect(size.getAttribute("aria-describedby")).toContain("hint-size");
    expect((document.querySelector('[data-path="size"] .form-field-head label') as HTMLLabelElement).htmlFor).toBe(size.id);
    const opens = screen.getByRole("group", { name: "Opens" });
    expect(opens.getAttribute("aria-describedby")).toContain("hint-opens");
    expect((document.querySelector('[data-path="opens"] .form-field-head label') as HTMLLabelElement).htmlFor).toBe(opens.id);
  });

  it("keeps independent state for each field in the same extension", async () => {
    serves(
      editorWith((props) => {
        const [count, setCount] = useState(0);
        return (
          <button type="button" onClick={() => { setCount(count + 1); props.onChange?.(String(count + 1)); }}>
            {count}
          </button>
        );
      }),
    );
    show({ fields: [field({ key: "week", label: "Week" }), field({ key: "nextWeek", label: "Next week" })], values: { week: "0", nextWeek: "0" } });
    const buttons = await screen.findAllByRole("button");
    expect(buttons.map((button) => button.textContent)).toEqual(["0", "0"]);
    fireEvent.click(buttons[0]!);
    await waitFor(() => expect(screen.getAllByRole("button").map((button) => button.textContent)).toEqual(["1", "0"]));
  });
});

describe("extension fields in translation mode", () => {
  const objects = [
    {
      name: "WeekMeta",
      fields: [
        { key: "title", kind: "text", label: "Title" },
        { key: "note", kind: "text", label: "Note" },
      ],
    },
  ];
  const metaField = field({ key: "meta", kind: "object", object: "WeekMeta", label: "Meta", localized: true });
  const scratch: Scratch = {
    fields: [metaField],
    objects,
    values: { meta: { title: "Hei", note: "Notat" } },
    translation: { locale: "nb", fields: { meta: { title: "Title in Norwegian", note: "Note in Norwegian" } } },
  };

  it("shows the other language's object with its labels and Copy when an extension draws it", async () => {
    serves(editorWith(() => <div data-testid="week-editor">editor</div>, "group"));
    const shown = show(scratch);
    await screen.findByTestId("week-editor");
    const aside = await waitFor(() => {
      const found = screen.getAllByTestId("translation-aside").find((a) => a.dataset["path"] === "meta");
      expect(found).toBeDefined();
      return found!;
    });
    expect(aside.getAttribute("lang")).toBe("nb");
    expect(within(aside).getByText("Title")).toBeTruthy();
    expect(within(aside).getByText("Title in Norwegian")).toBeTruthy();
    expect(within(aside).getByText("Note")).toBeTruthy();
    expect(within(aside).getByText("Note in Norwegian")).toBeTruthy();
    expect(aside.querySelector(".json")).toBeNull();
    fireEvent.click(within(aside).getByRole("button", { name: /Copy/ }));
    await waitFor(() => expect(shown.view().session.valueAt("meta")).toEqual({ title: "Title in Norwegian", note: "Note in Norwegian" }));
  });

  it("hides the object row's aside when the built-in fallback draws its inner rows", async () => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    serves(editorWith(() => <div data-testid="week-editor">editor</div>, "group"));
    show(scratch, [{ ...WEEK, api: 2 }]);
    await screen.findByTestId("extension-fallback");
    await waitFor(() => expect(screen.getAllByTestId("translation-aside").some((a) => a.dataset["path"] === "meta.title")).toBe(true));
    const paths = screen.getAllByTestId("translation-aside").map((a) => a.dataset["path"]);
    expect(paths).not.toContain("meta");
    expect(paths).toContain("meta.title");
    expect(paths).toContain("meta.note");
    expect(errors).toHaveBeenCalled();
  });

  it("hides the object row's aside when the extension throws and the built-in fallback draws its inner rows", async () => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    serves(
      editorWith(() => {
        throw new Error("boom");
      }, "group"),
    );
    show(scratch);
    await screen.findByTestId("extension-fallback");
    await waitFor(() => expect(screen.getAllByTestId("translation-aside").some((a) => a.dataset["path"] === "meta.title")).toBe(true));
    expect(screen.getAllByTestId("translation-aside").map((a) => a.dataset["path"])).not.toContain("meta");
    expect(errors).toHaveBeenCalled();
  });

  it("mounts the extension once when its aside appears", async () => {
    const mounts = vi.fn();
    serves(
      editorWith(() => {
        useEffect(() => mounts(), []);
        return <div data-testid="week-editor">editor</div>;
      }, "group"),
    );
    show(scratch);
    await waitFor(() => expect(screen.getAllByTestId("translation-aside").some((a) => a.dataset["path"] === "meta")).toBe(true));
    expect(mounts).toHaveBeenCalledTimes(1);
  });

  it("keeps the built-in editor after the extension throws in an effect, without trying again", async () => {
    vi.spyOn(console, "error").mockImplementation(() => undefined);
    const mounts = vi.fn();
    serves(
      editorWith(() => {
        useEffect(() => {
          mounts();
          // Stops a remounting loop, so the test fails rather than hangs.
          if (mounts.mock.calls.length < 5) throw new Error("boom");
        }, []);
        return <div data-testid="week-editor">editor</div>;
      }, "group"),
    );
    show(scratch);
    await screen.findByTestId("extension-fallback");
    await waitFor(() => expect(screen.getAllByTestId("translation-aside").some((a) => a.dataset["path"] === "meta.title")).toBe(true));
    expect(mounts).toHaveBeenCalledTimes(1);
    expect(screen.queryByTestId("week-editor")).toBeNull();
  });

  it("keeps the built-in editor after the extension throws on a click", async () => {
    vi.spyOn(console, "error").mockImplementation(() => undefined);
    serves(
      editorWith(() => {
        const [broken, setBroken] = useState(false);
        if (broken) throw new Error("boom");
        return <button type="button" data-testid="week-editor" onClick={() => setBroken(true)}>break</button>;
      }, "group"),
    );
    show(scratch);
    await waitFor(() => expect(screen.getAllByTestId("translation-aside").some((a) => a.dataset["path"] === "meta")).toBe(true));
    fireEvent.click(screen.getByTestId("week-editor"));
    await waitFor(() => expect(screen.getAllByTestId("translation-aside").some((a) => a.dataset["path"] === "meta.title")).toBe(true));
    expect(screen.getByTestId("extension-fallback")).toBeTruthy();
    expect(screen.queryByTestId("week-editor")).toBeNull();
  });

  it("keeps the built-in editor when Translate is turned on after the extension threw", async () => {
    vi.spyOn(console, "error").mockImplementation(() => undefined);
    const mounts = vi.fn();
    serves(
      editorWith(() => {
        useEffect(() => mounts(), []);
        const [broken, setBroken] = useState(false);
        if (broken) throw new Error("boom");
        return <button type="button" data-testid="week-editor" onClick={() => setBroken(true)}>break</button>;
      }),
    );
    const text: Scratch = { fields: [field({ localized: true })], values: { week: "2026-W01" } };
    const translating: Scratch = { ...text, translation: { locale: "nb", fields: { week: "2026-W02" } } };
    const host = fakeHost(formHost(text));
    const services = servicesFor(host, { extensions: [WEEK] });
    const queries = testQueryClient();
    const form = (scratch: Scratch): ReactNode => (
      <FakeAdmin services={services} queries={queries}>
        <StoryRouter path="/entries/sample">
          <ScratchForm scratch={scratch}>{(v) => <FormSections fields={v.type.fields} owner={{ type: "sample" }} />}</ScratchForm>
        </StoryRouter>
      </FakeAdmin>
    );
    const result = render(form(text));
    fireEvent.click(await screen.findByTestId("week-editor"));
    await screen.findByTestId("extension-fallback");
    result.rerender(form(translating));
    await screen.findByTestId("translation-aside");
    expect(screen.getByTestId("extension-fallback")).toBeTruthy();
    expect(mounts).toHaveBeenCalledTimes(1);
  });
});

describe("an extension's controls", () => {
  it("shows an error message also where the field itself is not invalid", () => {
    render(<TextInputField label="Week" value="" onChange={() => undefined} isInvalid={false} errorMessage="Pick a week" />);
    expect(screen.getByText("Pick a week")).toBeTruthy();
  });
});

describe("extension fields in the form", () => {
  it("never patches an extension field onto the page, while a plain text field still is", async () => {
    const patchPage = vi.fn();
    serves(
      editorWith((props) => (
        <button type="button" data-testid="ext-editor" onClick={() => props.onChange?.("2026-W02")}>
          set
        </button>
      )),
    );
    show(
      {
        fields: [field(), { key: "note", kind: "text", label: "Note", nullable: true }],
        values: { week: "2026-W01", note: "before" },
        patchPage,
      },
    );
    fireEvent.click(await screen.findByTestId("ext-editor"));
    expect(patchPage).not.toHaveBeenCalled();
    fireEvent.change(screen.getByRole("textbox", { name: "Note" }), { target: { value: "after" } });
    expect(patchPage).toHaveBeenCalledWith("note", "before", "after");
  });

  it("gives the editor readOnly and ignores its changes while someone else has the field", async () => {
    let captured: EditorProps | undefined;
    serves(
      editorWith((props) => {
        captured = props;
        return <div data-testid="ext-editor">editor</div>;
      }),
    );
    const claims = new Map([
      [
        "week",
        {
          status: "other" as const,
          holder: {
            actor: { kind: "user" as const, id: "anna@example.com", client: "aronia-admin" },
            name: "Anna",
            locale: null,
            layer: null,
            field: "week",
            since: "2026-11-29T09:00:00Z",
            expiresAt: "2099-12-01T10:00:00Z",
          },
        },
      ],
    ]);
    const shown = show({ fields: [field()], values: { week: "2026-W01" }, claims });
    await screen.findByTestId("ext-editor");
    await waitFor(() => expect(captured!.readOnly).toBe(true));
    act(() => captured!.onChange?.("2026-W09"));
    expect(shown.view().session.valueAt("week")).toBe("2026-W01");
  });

  it("never offers an extension field, or anything inside one, for editing in place", () => {
    const model = readForm(
      {
        types: [
          {
            key: "page",
            kind: "entry",
            name: "Page",
            label: "Page",
            fields: [
              { key: "heading", kind: "text", label: "Heading", editor: "week/week" },
              { key: "seo", kind: "object", object: "Seo", label: "SEO" },
              { key: "plain", kind: "text", label: "Plain" },
            ],
          },
        ],
        objects: [
          {
            name: "Seo",
            fields: [
              { key: "title", kind: "text", label: "Title", editor: "week/week" },
              { key: "description", kind: "text", label: "Description" },
            ],
          },
        ],
      },
      "en",
    );
    const type = model.types.get("page")!;
    const values = { heading: "Hello", seo: { title: "Title", description: "Description" }, plain: "Plain" };
    const fields = onPageFields(model, type, values, builtInEditors(), { readOnly: false, readOnlyFields: new Set(), label: (_owner, f) => f.label ?? f.key });
    expect(fields.map((f) => f.path)).toEqual(["seo.description", "plain"]);
  });
});
