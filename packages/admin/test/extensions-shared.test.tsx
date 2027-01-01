// The public components and hooks of an admin extension's section (docs/plans/admin-sections.md, steps 3 and 4):
// dialogs and drawers and their focus, tabs, the admin's components, formats, actors, confirmation and the place it is
// touched, and plurals in the admin's language.
import { AroniaError } from "@aronia-cms/client";
import { createAuthoringClient } from "@aronia-cms/client/authoring";
import type { Translate } from "@aronia-cms/admin-extensions";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { useRef, useState, type ReactNode } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import {
  Badge,
  Button,
  Dialog,
  DocumentPage,
  DocumentPart,
  Drawer,
  EmptyDocument,
  EntryLink,
  Icon,
  Loading,
  Notice,
  NotFound,
  ProblemNotice,
  SectionLink,
  SectionTabs,
  SelectField,
  SiteName,
  TextAreaField,
  Toast,
  confirmed,
  dryRun,
  dryRunOutdated,
  isAroniaError,
  isSignInRequired,
  useActorName,
  useAuthoring,
  useFormats,
  useMe,
  useMessages,
} from "../src/extensions/runtime.js";
import { ConfirmDialog } from "../src/components/ui.js";
import { Frame } from "../src/components/Shell.js";
import { Session, SignInRequired } from "../src/session.js";
import type { AdminExtensionConfig } from "../src/config.js";
import { SectionNameContext } from "../src/extensions/sections/context.js";
import { useOverlayFocus } from "../src/extensions/shared/focus.js";
import { StoryRouter } from "../testing/StoryRouter.js";
import { libraryHost } from "../testing/fixtures.js";
import { FakeAdmin, fakeHost, problem, servicesFor, testQueryClient, type Handler, type RenderOptions } from "../testing/fakeHost.js";

const BASE = "/api/authoring/v1";

afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
});

function renderIn(ui: ReactNode, handler: Handler = () => undefined, options: RenderOptions = {}) {
  const host = fakeHost(handler);
  return render(
    <FakeAdmin services={servicesFor(host, options)} queries={testQueryClient()}>
      {ui}
    </FakeAdmin>,
  );
}

const FORMS: AdminExtensionConfig = {
  name: "forms",
  api: 1,
  base: "/admin/static/ext/forms/",
  script: "index-abc123.js",
  styles: [],
  editors: [],
  section: { titles: { en: "Forms", nb: "Skjemaer" }, icon: "inbox", operations: ["entries.find"] },
};

function renderSection(ui: ReactNode, path = "/forms", options: RenderOptions = {}) {
  const host = fakeHost(() => undefined);
  return render(
    <FakeAdmin services={servicesFor(host, { extensions: [FORMS], ...options })} queries={testQueryClient()}>
      <StoryRouter path={path}>
        <SectionNameContext.Provider value="forms">{ui}</SectionNameContext.Provider>
      </StoryRouter>
    </FakeAdmin>,
  );
}

function OpenDialog({ onClose, onOpen }: { onClose?: () => void; onOpen?: () => void }) {
  const [open, setOpen] = useState(false);
  const [disappears, setDisappears] = useState(false);
  const [disabled, setDisabled] = useState(false);
  return (
    <>
      <button
        type="button"
        onClick={() => {
          onOpen?.();
          setOpen(true);
        }}
      >
        Open
      </button>
      {open ? (
        <Dialog
          title="Delete form"
          onClose={() => {
            onClose?.();
            setOpen(false);
          }}
          actions={
            <>
              <Button
                testId="disappearing"
                onPress={() => {
                  setDisappears(true);
                }}
              >
                Remove me
              </Button>
              <Button
                testId="disabling"
                isDisabled={disabled}
                onPress={() => {
                  setDisabled(true);
                }}
              >
                Disable me
              </Button>
              <Button
                testId="close"
                onPress={() => {
                  onClose?.();
                  setOpen(false);
                }}
              >
                Close
              </Button>
            </>
          }
        >
          <p>It goes to the deleted pages.</p>
          {disappears ? null : (
            <button
              type="button"
              data-testid="gone-control"
              onClick={() => {
                setDisappears(true);
              }}
            >
              Gone
            </button>
          )}
        </Dialog>
      ) : null}
    </>
  );
}

function OpenDrawer({ onClose, onOpen }: { onClose?: () => void; onOpen?: () => void }) {
  const [open, setOpen] = useState(false);
  const [disappears, setDisappears] = useState(false);
  return (
    <>
      <button
        type="button"
        onClick={() => {
          onOpen?.();
          setOpen(true);
        }}
      >
        Open drawer
      </button>
      {open ? (
        <Drawer
          labelledBy="drawer-title"
          testId="drawer"
          onClose={() => {
            onClose?.();
            setOpen(false);
          }}
        >
          <h2 id="drawer-title">One submission</h2>
          {disappears ? null : (
            <button
              type="button"
              data-testid="drawer-gone"
              onClick={() => {
                setDisappears(true);
              }}
            >
              Remove me
            </button>
          )}
          <button
            type="button"
            onClick={() => {
              onClose?.();
              setOpen(false);
            }}
          >
            Close drawer
          </button>
        </Drawer>
      ) : null}
    </>
  );
}

describe("Dialog", () => {
  it("moves focus into the dialog, keeps it there, closes with Escape, returns focus to what opened it, and passes axe", async () => {
    let closed = 0;
    renderIn(<OpenDialog onClose={() => (closed += 1)} />);
    const opener = screen.getByRole("button", { name: "Open" });
    opener.focus();
    fireEvent.click(opener);
    const dialog = await screen.findByRole("dialog", { name: "Delete form" });
    await waitFor(() => expect(dialog.contains(document.activeElement)).toBe(true));
    expect(document.body.contains(document.activeElement)).toBe(true);
    const axe = await import("axe-core");
    const results = await axe.default.run(document.body, { iframes: false, rules: { "color-contrast": { enabled: false } }, resultTypes: ["violations"] });
    expect(results.violations.map((v) => v.id)).toEqual([]);

    fireEvent.keyDown(document.activeElement ?? document.body, { key: "Escape" });
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
    expect(closed).toBe(1);
    await waitFor(() => expect(document.activeElement).toBe(opener));
  });

  it("brings focus back into the dialog when it leaves", async () => {
    renderIn(
      <>
        <button type="button" data-testid="outside">
          Outside
        </button>
        <Dialog title="Kept" onClose={() => undefined}>
          <button type="button">Inside</button>
        </Dialog>
      </>,
    );
    const dialog = await screen.findByRole("dialog", { name: "Kept" });
    await waitFor(() => expect(dialog.contains(document.activeElement)).toBe(true));
    screen.getByTestId("outside").focus();
    await waitFor(() => expect(dialog.contains(document.activeElement)).toBe(true));
  });

  it("takes the focus when the focused control is removed, and Escape still closes it", async () => {
    let closed = 0;
    renderIn(<OpenDialog onClose={() => (closed += 1)} />);
    fireEvent.click(screen.getByRole("button", { name: "Open" }));
    const dialog = await screen.findByRole("dialog", { name: "Delete form" });
    const control = inside(dialog, "gone-control");
    control.focus();
    expect(document.activeElement).toBe(control);
    fireEvent.click(control);
    await waitFor(() => expect(document.activeElement).toBe(dialog));
    expect(document.activeElement).not.toBe(document.body);
    fireEvent.keyDown(dialog, { key: "Escape" });
    await waitFor(() => expect(closed).toBe(1));
  });

  it("takes the focus when the focused control is disabled, and Escape still closes it", async () => {
    let closed = 0;
    renderIn(<OpenDialog onClose={() => (closed += 1)} />);
    fireEvent.click(screen.getByRole("button", { name: "Open" }));
    const dialog = await screen.findByRole("dialog", { name: "Delete form" });
    const control = inside(dialog, "disabling") as HTMLButtonElement;
    control.focus();
    expect(document.activeElement).toBe(control);
    fireEvent.click(control);
    await waitFor(() => expect(control.disabled).toBe(true));
    await waitFor(() => expect(document.activeElement).toBe(dialog));
    fireEvent.keyDown(dialog, { key: "Escape" });
    await waitFor(() => expect(closed).toBe(1));
  });

  it("closes the topmost of stacked dialogs first on Escape", async () => {
    const closed: string[] = [];
    function Stack() {
      const [first, setFirst] = useState(true);
      const [second, setSecond] = useState(false);
      return (
        <>
          {first ? (
            <Dialog
              title="First"
              onClose={() => {
                closed.push("first");
                setFirst(false);
              }}
              actions={
                <button type="button" onClick={() => setSecond(true)}>
                  Open second
                </button>
              }
            >
              <p>First body</p>
            </Dialog>
          ) : null}
          {second ? (
            <Dialog
              title="Second"
              onClose={() => {
                closed.push("second");
                setSecond(false);
              }}
            >
              <p>Second body</p>
            </Dialog>
          ) : null}
        </>
      );
    }
    renderIn(<Stack />);
    await screen.findByRole("dialog", { name: "First" });
    fireEvent.click(screen.getByRole("button", { name: "Open second" }));
    const second = await screen.findByRole("dialog", { name: "Second" });
    await waitFor(() => expect(second.contains(document.activeElement)).toBe(true));
    fireEvent.keyDown(document.activeElement ?? document.body, { key: "Escape" });
    await waitFor(() => expect(screen.queryByRole("dialog", { name: "Second" })).toBeNull());
    expect(closed).toEqual(["second"]);
    expect(screen.getByRole("dialog", { name: "First" })).toBeTruthy();
    fireEvent.keyDown(document.activeElement ?? document.body, { key: "Escape" });
    await waitFor(() => expect(screen.queryByRole("dialog", { name: "First" })).toBeNull());
    expect(closed).toEqual(["second", "first"]);
  });

  it("does not close on Escape when it is not dismissable", async () => {
    let closed = 0;
    renderIn(
      <Dialog title="Stuck" isDismissable={false} onClose={() => (closed += 1)}>
        <p>Wait</p>
      </Dialog>,
    );
    const dialog = await screen.findByRole("dialog", { name: "Stuck" });
    await waitFor(() => expect(dialog.contains(document.activeElement)).toBe(true));
    fireEvent.keyDown(document.activeElement ?? dialog, { key: "Escape" });
    expect(closed).toBe(0);
    expect(screen.getByRole("dialog", { name: "Stuck" })).toBeTruthy();
  });
});

describe("Drawer", () => {
  it("moves focus into the drawer, returns it to what opened it, and passes axe", async () => {
    renderIn(<OpenDrawer />);
    const opener = screen.getByRole("button", { name: "Open drawer" });
    opener.focus();
    fireEvent.click(opener);
    const drawer = await screen.findByRole("dialog", { name: "One submission" });
    await waitFor(() => expect(drawer.contains(document.activeElement)).toBe(true));
    const axe = await import("axe-core");
    const results = await axe.default.run(document.body, { iframes: false, rules: { "color-contrast": { enabled: false } }, resultTypes: ["violations"] });
    expect(results.violations.map((v) => v.id)).toEqual([]);
    fireEvent.keyDown(document.activeElement ?? drawer, { key: "Escape" });
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
    await waitFor(() => expect(document.activeElement).toBe(opener));
  });

  it("takes the focus when its focused control disappears, and Escape still closes it", async () => {
    let closed = 0;
    renderIn(<OpenDrawer onClose={() => (closed += 1)} />);
    fireEvent.click(screen.getByRole("button", { name: "Open drawer" }));
    const drawer = await screen.findByRole("dialog", { name: "One submission" });
    const control = inside(drawer, "drawer-gone");
    control.focus();
    fireEvent.click(control);
    await waitFor(() => expect(document.activeElement).toBe(drawer));
    fireEvent.keyDown(drawer, { key: "Escape" });
    await waitFor(() => expect(closed).toBe(1));
  });

  it("closes a dialog opened over a drawer first on Escape", async () => {
    const closed: string[] = [];
    function Stack() {
      const [drawer, setDrawer] = useState(true);
      const [dialog, setDialog] = useState(false);
      return (
        <>
          {drawer ? (
            <Drawer
              labelledBy="stack-drawer-title"
              onClose={() => {
                closed.push("drawer");
                setDrawer(false);
              }}
            >
              <h2 id="stack-drawer-title">Drawer</h2>
              <button type="button" onClick={() => setDialog(true)}>
                Open dialog
              </button>
            </Drawer>
          ) : null}
          {dialog ? (
            <Dialog
              title="Over the drawer"
              onClose={() => {
                closed.push("dialog");
                setDialog(false);
              }}
            >
              <p>Dialog body</p>
            </Dialog>
          ) : null}
        </>
      );
    }
    renderIn(<Stack />);
    const drawer = await screen.findByRole("dialog", { name: "Drawer" });
    await waitFor(() => expect(drawer.contains(document.activeElement)).toBe(true));
    fireEvent.click(screen.getByRole("button", { name: "Open dialog" }));
    const dialog = await screen.findByRole("dialog", { name: "Over the drawer" });
    await waitFor(() => expect(dialog.contains(document.activeElement)).toBe(true));
    fireEvent.keyDown(document.activeElement ?? document.body, { key: "Escape" });
    await waitFor(() => expect(screen.queryByRole("dialog", { name: "Over the drawer" })).toBeNull());
    expect(closed).toEqual(["dialog"]);
    expect(screen.getByRole("dialog", { name: "Drawer" })).toBeTruthy();
    fireEvent.keyDown(document.activeElement ?? document.body, { key: "Escape" });
    await waitFor(() => expect(screen.queryByRole("dialog", { name: "Drawer" })).toBeNull());
    expect(closed).toEqual(["dialog", "drawer"]);
  });
});

describe("Focus while a Dialog or Drawer is open", () => {
  /** Longer than the guard waits before it takes the focus. */
  const settle = () => act(() => new Promise((resolve) => setTimeout(resolve, 200)));

  it("leaves the focus in a select's list, and on the select once something is chosen", async () => {
    function Choice() {
      const [size, setSize] = useState("s");
      return (
        <Dialog title="Choose" onClose={() => undefined}>
          <p>Chosen: {size}</p>
          <SelectField label="Size" value={size} onChange={setSize} options={[{ id: "s", label: "Small" }, { id: "m", label: "Medium" }]} />
        </Dialog>
      );
    }
    renderIn(<Choice />);
    const dialog = await screen.findByRole("dialog", { name: "Choose" });
    const select = within(dialog).getByRole("button", { name: /Size/ });
    act(() => select.focus());
    fireEvent.keyDown(select, { key: "ArrowDown" });
    fireEvent.keyUp(select, { key: "ArrowDown" });
    const list = await screen.findByRole("listbox");
    await settle();
    expect(dialog.contains(list)).toBe(false);
    // On the list, or on the popover that holds it.
    const active = document.activeElement;
    expect(active !== null && active !== document.body && (list.contains(active) || active.contains(list)) && !dialog.contains(active)).toBe(true);
    fireEvent.click(within(list).getByRole("option", { name: "Medium" }));
    await waitFor(() => expect(screen.queryByRole("listbox")).toBeNull());
    await settle();
    expect(screen.getByText("Chosen: m")).toBeTruthy();
    expect(document.activeElement).toBe(select);
  });

  it("waits for a closing list to give the focus back, however slow the frames are", async () => {
    renderIn(
      <Dialog title="Choose" onClose={() => undefined}>
        <SelectField label="Size" value="s" onChange={() => undefined} options={[{ id: "s", label: "Small" }, { id: "m", label: "Medium" }]} />
      </Dialog>,
    );
    const dialog = await screen.findByRole("dialog", { name: "Choose" });
    const select = within(dialog).getByRole("button", { name: /Size/ });
    act(() => select.focus());
    fireEvent.keyDown(select, { key: "ArrowDown" });
    fireEvent.keyUp(select, { key: "ArrowDown" });
    const list = await screen.findByRole("listbox");
    await settle();
    const slow = vi.spyOn(window, "requestAnimationFrame").mockImplementation((callback) => window.setTimeout(() => callback(performance.now()), 150));
    const cancel = vi.spyOn(window, "cancelAnimationFrame").mockImplementation((id) => window.clearTimeout(id));
    try {
      fireEvent.click(within(list).getByRole("option", { name: "Medium" }));
      await waitFor(() => expect(screen.queryByRole("listbox")).toBeNull());
      await act(() => new Promise((resolve) => setTimeout(resolve, 600)));
      expect(document.activeElement).toBe(select);
    } finally {
      slow.mockRestore();
      cancel.mockRestore();
    }
  });

  it("leaves the focus on a pending button, which keeps it while it works", async () => {
    function Saving() {
      const [pending, setPending] = useState(false);
      return (
        <Dialog
          title="Save"
          onClose={() => undefined}
          actions={
            <Button testId="save" isPending={pending} onPress={() => setPending(true)}>
              Save
            </Button>
          }
        />
      );
    }
    renderIn(<Saving />);
    const button = await screen.findByTestId("save");
    act(() => button.focus());
    fireEvent.click(button);
    await settle();
    expect(button.getAttribute("aria-disabled")).toBe("true");
    expect(document.activeElement).toBe(button);
  });

  it("leaves the focus in a dialog of the admin's own over it, whatever changes beneath", async () => {
    function Asked() {
      const [asking, setAsking] = useState(false);
      return (
        <>
          <Drawer title="Under" testId="under" onClose={() => undefined} actions={<Button onPress={() => setAsking(true)}>Ask</Button>} />
          <ConfirmDialog isOpen={asking} onOpenChange={setAsking} title="Sign out?" confirmLabel="Sign out" onConfirm={() => undefined} />
        </>
      );
    }
    renderIn(<Asked />);
    fireEvent.click(await screen.findByRole("button", { name: "Ask" }));
    const over = await screen.findByRole("alertdialog", { name: "Sign out?" });
    await waitFor(() => expect(over.contains(document.activeElement)).toBe(true));
    screen.getByTestId("under").append(document.createElement("span"));
    await settle();
    expect(over.contains(document.activeElement)).toBe(true);
  });

  it("takes the focus back into the drawer when a dialog over it closes and its opener is gone, and Escape then closes the drawer", async () => {
    let closed = 0;
    function Asked() {
      const [asking, setAsking] = useState(false);
      return (
        <>
          <Drawer
            title="Under"
            testId="under"
            onClose={() => (closed += 1)}
            actions={asking ? null : <Button onPress={() => setAsking(true)}>Ask</Button>}
          />
          <ConfirmDialog isOpen={asking} onOpenChange={setAsking} title="Sign out?" confirmLabel="Sign out" onConfirm={() => undefined} />
        </>
      );
    }
    renderIn(<Asked />);
    const drawer = await screen.findByRole("dialog", { name: "Under" });
    fireEvent.click(within(drawer).getByRole("button", { name: "Ask" }));
    const over = await screen.findByRole("alertdialog", { name: "Sign out?" });
    await waitFor(() => expect(over.contains(document.activeElement)).toBe(true));
    // The focus was lost while the dialog covered the drawer, and what opened it is gone.
    act(() => (document.activeElement as HTMLElement | null)?.blur());
    fireEvent.click(within(over).getByRole("button", { name: "Cancel" }));
    await waitFor(() => expect(screen.queryByRole("alertdialog", { name: "Sign out?" })).toBeNull());
    await settle();
    await waitFor(() => expect(drawer.contains(document.activeElement)).toBe(true));
    expect(document.activeElement).not.toBe(document.body);
    fireEvent.keyDown(document.activeElement ?? drawer, { key: "Escape" });
    await waitFor(() => expect(closed).toBe(1));
  });

  it("looks again when inert or aria-hidden goes from the overlay's top element", async () => {
    for (const attribute of ["inert", "aria-hidden"] as const) {
      function Overlay() {
        const ref = useRef<HTMLDivElement>(null);
        useOverlayFocus(ref, "drawer", () => undefined);
        return (
          <div ref={ref} data-testid="overlay">
            <button type="button">Inside</button>
          </div>
        );
      }
      render(<Overlay />);
      const overlay = screen.getByTestId("overlay");
      const top = overlay.parentElement;
      expect(top).not.toBeNull();
      expect(top!.parentElement).toBe(document.body);
      const inside = within(overlay).getByRole("button", { name: "Inside" });
      inside.focus();
      expect(document.activeElement).toBe(inside);
      // Another modal covers the overlay, and the focus is lost meanwhile.
      act(() => top!.setAttribute(attribute, attribute === "inert" ? "" : "true"));
      act(() => inside.blur());
      expect(document.activeElement).toBe(document.body);
      await settle();
      expect(document.activeElement).toBe(document.body);
      act(() => top!.removeAttribute(attribute));
      await waitFor(() => expect(document.activeElement).toBe(overlay));
      cleanup();
    }
  });
});

describe("Toast while a Drawer is open", () => {
  function Inbox({ onClose, onUndo }: { onClose: () => void; onUndo: () => void }) {
    const [open, setOpen] = useState(true);
    const [said, setSaid] = useState(false);
    return (
      <>
        {open ? (
          <Drawer
            title="Ada Lovelace"
            testId="inbox"
            onClose={() => {
              onClose();
              setOpen(false);
            }}
            actions={
              <Button testId="handle" isDisabled={said} onPress={() => setSaid(true)}>
                Mark as handled
              </Button>
            }
          >
            <p>An answer</p>
          </Drawer>
        ) : null}
        <Toast message={said ? { id: 1, text: "Marked.", action: { label: "Undo", run: onUndo } } : null} onClose={() => setSaid(false)} />
      </>
    );
  }

  it("draws it in the drawer, where its button works and Escape closes the drawer once, then on the page", async () => {
    const calls: string[] = [];
    renderIn(<Inbox onClose={() => calls.push("close")} onUndo={() => calls.push("undo")} />);
    const drawer = await screen.findByRole("dialog", { name: "Ada Lovelace" });
    fireEvent.click(within(drawer).getByTestId("handle"));
    const undo = await within(drawer).findByRole("button", { name: "Undo" });
    act(() => undo.focus());
    await new Promise((resolve) => setTimeout(resolve, 200));
    expect(document.activeElement).toBe(undo);
    fireEvent.click(undo);
    expect(calls).toEqual(["undo"]);
    fireEvent.keyDown(undo, { key: "Escape" });
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
    expect(calls).toEqual(["undo", "close"]);
    expect(screen.getByTestId("toast").textContent).toContain("Marked.");
  });

  it("keeps the page's role=status drawn while a drawer is open, empty, so a toast said as it closes is announced", async () => {
    function Closing({ onClose }: { onClose: () => void }) {
      const [open, setOpen] = useState(true);
      return (
        <>
          {open ? (
            <Drawer
              title="Ada Lovelace"
              testId="inbox"
              onClose={() => {
                onClose();
                setOpen(false);
              }}
              actions={
                <Button
                  onPress={() => {
                    // The toast is said as the drawer closes.
                  }}
                >
                  Handle
                </Button>
              }
            >
              <p>An answer</p>
            </Drawer>
          ) : null}
          <Toast message={{ id: 1, text: "Marked." }} onClose={() => undefined} />
        </>
      );
    }
    const { container } = renderIn(<Closing onClose={() => undefined} />);
    const drawer = await screen.findByRole("dialog", { name: "Ada Lovelace" });
    const pageStatus = container.querySelector('[role="status"]');
    expect(pageStatus).not.toBeNull();
    expect(pageStatus!.textContent).toBe("");
    expect(within(drawer).getByTestId("toast").textContent).toContain("Marked.");
    fireEvent.click(within(drawer).getByTestId("inbox-close"));
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
    expect(container.querySelector('[role="status"]')).toBe(pageStatus);
    expect(pageStatus!.textContent).toContain("Marked.");
  });
});

describe("the Drawer's own heading, close button and foot", () => {
  it("names the drawer by its title, closes by its button and holds the actions", async () => {
    let closed = 0;
    renderIn(
      <Drawer title="One submission" description="9 Dec" actions={<Button>Delete</Button>} testId="own" onClose={() => (closed += 1)}>
        <p>Body</p>
      </Drawer>,
    );
    const drawer = await screen.findByRole("dialog", { name: "One submission" });
    expect(within(drawer).getByRole("heading", { level: 2, name: "One submission" })).toBeTruthy();
    expect(within(drawer).getByText("9 Dec")).toBeTruthy();
    expect(within(drawer).getByRole("button", { name: "Delete" })).toBeTruthy();
    fireEvent.click(within(drawer).getByRole("button", { name: "Close" }));
    expect(closed).toBe(1);
  });

  it("can't be closed by its button either while it must stay", async () => {
    renderIn(
      <Drawer title="Saving" isDismissable={false} testId="stay" onClose={() => undefined}>
        <p>Body</p>
      </Drawer>,
    );
    expect(((await screen.findByTestId("stay-close")) as HTMLButtonElement).disabled).toBe(true);
  });
});

function inside(dialog: HTMLElement, testId: string): HTMLElement {
  const found = within(dialog).getByTestId(testId);
  return found;
}

describe("SectionTabs", () => {
  it("draws its own links, marks the current tab by the longest path, ignores search, and shows counts, zero included", async () => {
    renderSection(
      <SectionTabs
        label="Form sections"
        tabs={[
          { label: "Inbox", path: ["f1"], count: 1200, testId: "tab-inbox" },
          { label: "Spam", path: ["f1", "spam"], count: 0, testId: "tab-spam" },
          { label: "Recipients", path: ["f1", "recipients"], search: { q: "a" }, count: null, testId: "tab-recipients" },
          { label: "Spam detail", path: ["f1", "spam", "detail"], testId: "tab-detail" },
        ]}
      />,
      "/forms/f1/spam/detail?q=filter",
    );
    const nav = await screen.findByRole("navigation", { name: "Form sections" });
    expect(within(nav).getByTestId("tab-detail").getAttribute("aria-current")).toBe("page");
    expect(nav.querySelectorAll('[aria-current="page"]')).toHaveLength(1);
    expect(within(nav).getByTestId("tab-inbox-count").textContent).toBe("1,200");
    expect(within(nav).getByTestId("tab-spam").textContent).toContain("0");
    expect(within(nav).queryByTestId("tab-recipients-count")).toBeNull();
    expect(within(nav).getByTestId("tab-inbox").getAttribute("href")).toBe("/admin/forms/f1");
    expect(within(nav).getByTestId("tab-recipients").getAttribute("href")).toBe("/admin/forms/f1/recipients?q=a");
    expect(within(nav).getByTestId("tab-detail").getAttribute("href")).toBe("/admin/forms/f1/spam/detail");
  });

  it("marks the longest tab the address is below, and leaves search out of it", async () => {
    renderSection(
      <SectionTabs
        label="Form sections"
        tabs={[
          { label: "Inbox", path: ["f1"], testId: "tab-inbox" },
          { label: "Spam", path: ["f1", "spam"], testId: "tab-spam" },
        ]}
      />,
      "/forms/f1/spam/received?sort=old",
    );
    const nav = await screen.findByRole("navigation", { name: "Form sections" });
    expect(within(nav).getByTestId("tab-spam").getAttribute("aria-current")).toBe("page");
    expect(within(nav).getByTestId("tab-inbox").getAttribute("aria-current")).toBeNull();
    cleanup();
    renderSection(
      <SectionTabs
        label="Form sections"
        tabs={[
          { label: "Inbox", path: ["f1"], exact: true, testId: "tab-inbox" },
          { label: "Spam", path: ["f1", "spam"], exact: true, testId: "tab-spam" },
        ]}
      />,
      "/forms/f1/recipients",
    );
    const exactNav = await screen.findByRole("navigation", { name: "Form sections" });
    expect(exactNav.querySelectorAll('[aria-current="page"]')).toHaveLength(0);
    cleanup();
    renderSection(
      <SectionTabs
        label="Form sections"
        tabs={[
          { label: "Inbox", path: ["f1"], testId: "tab-inbox" },
          { label: "Spam", path: ["f1", "spam"], testId: "tab-spam" },
        ]}
      />,
      "/forms/other",
    );
    expect((await screen.findByRole("navigation", { name: "Form sections" })).querySelectorAll('[aria-current="page"]')).toHaveLength(0);
  });

  it("matches encoded segments and writes them encoded", async () => {
    renderSection(
      <SectionTabs
        label="Form sections"
        tabs={[
          { label: "My page", path: ["my page"], testId: "tab-page" },
          { label: "Under it", path: ["my page", "å"], testId: "tab-under" },
        ]}
      />,
      "/forms/my%20page/%C3%A5?q=1",
    );
    const nav = await screen.findByRole("navigation", { name: "Form sections" });
    expect(within(nav).getByTestId("tab-under").getAttribute("aria-current")).toBe("page");
    expect(within(nav).getByTestId("tab-page").getAttribute("href")).toBe("/admin/forms/my%20page");
    expect(within(nav).getByTestId("tab-under").getAttribute("href")).toBe("/admin/forms/my%20page/%C3%A5");
  });

  it("marks only one current tab when tabs differ only in search, from the link's own aria-current too", async () => {
    renderSection(
      <SectionTabs
        label="Form sections"
        tabs={[
          { label: "Open", path: ["f1"], search: { kind: "open" }, testId: "tab-open" },
          { label: "Closed", path: ["f1"], search: { kind: "closed" }, testId: "tab-closed" },
        ]}
      />,
      "/forms/f1?kind=open",
    );
    const nav = await screen.findByRole("navigation", { name: "Form sections" });
    expect(within(nav).getByTestId("tab-open").getAttribute("aria-current")).toBe("page");
    expect(within(nav).getByTestId("tab-closed").getAttribute("aria-current")).toBeNull();
    expect(nav.querySelectorAll('[aria-current="page"]')).toHaveLength(1);
  });

  it("marks the tab below a percent-encoded segment", async () => {
    for (const path of ["/forms/50%25/x", "/forms/50%25"]) {
      renderSection(
        <SectionTabs
          label="Form sections"
          tabs={[
            { label: "Root", path: [], testId: "tab-root" },
            { label: "Half", path: ["50%"], testId: "tab-half" },
          ]}
        />,
        path,
      );
      const nav = await screen.findByRole("navigation", { name: "Form sections" });
      expect(within(nav).getByTestId("tab-half").getAttribute("aria-current")).toBe("page");
      expect(within(nav).getByTestId("tab-root").getAttribute("aria-current")).toBeNull();
      cleanup();
    }
  });
});

describe("the admin's components", () => {
  it("gives Button an icon, a tip and a test id, and Notice a test id and a reason", async () => {
    renderIn(
      <div>
        <Button icon="plus" tip="Add a form" testId="add-form" onPress={() => undefined}>
          Add
        </Button>
        <Notice tone="info" testId="note" reason="kept">
          <p>Kept in the draft.</p>
        </Notice>
      </div>,
    );
    const button = screen.getByTestId("add-form");
    expect(button.querySelector("svg")).not.toBeNull();
    expect(button.textContent).toContain("Add");
    button.focus();
    await waitFor(() => expect(screen.getByRole("tooltip").textContent).toBe("Add a form"), { timeout: 3000 });
    expect(screen.getByTestId("note").textContent).toContain("Kept in the draft.");
    expect(screen.getByTestId("note").getAttribute("data-reason")).toBe("kept");
  });

  it("draws the admin's Icon, Badge, TextAreaField, Loading, ProblemNotice, EmptyDocument, DocumentPart and DocumentPage", async () => {
    renderSection(
      <div>
        <Icon name="inbox" />
        <Badge tone="success" testId="badge">
          Live
        </Badge>
        <TextAreaField label="Message" value="Hello" onChange={() => undefined} description="Shown in the admin." rows={2} />
        <Loading label="Loading…" />
        <ProblemNotice error={new AroniaError({ type: "about:blank", title: "Approval required", status: 403, code: "refused", reason: "approvalRequired", detail: "This needs approval.", hint: "Ask for approval.", fix: null, errors: [] })}>
          <p>Do it again.</p>
        </ProblemNotice>
        <EmptyDocument icon="inbox" title="Nothing here">
          The inbox is empty.
        </EmptyDocument>
        <DocumentPart id="part" title="A part">
          <p>Part body</p>
        </DocumentPart>
        <DocumentPage title="Forms" description="All forms." badge={<Badge>Draft</Badge>}>
          <p>Page body</p>
        </DocumentPage>
      </div>,
    );
    expect((await screen.findByTestId("badge")).textContent).toBe("Live");
    expect(screen.getByRole("textbox", { name: "Message" })).toBeTruthy();
    expect(screen.getByText("Loading…")).toBeTruthy();
    expect(screen.getByText("Approval required")).toBeTruthy();
    expect(screen.getByText("Do it again.")).toBeTruthy();
    expect(screen.getByTestId("document-empty").textContent).toContain("Nothing here");
    expect(screen.getByText("The inbox is empty.").tagName).toBe("DIV");
    expect(screen.getByRole("heading", { level: 2, name: "A part" })).toBeTruthy();
    expect(screen.getByRole("heading", { level: 1, name: "Forms Draft" })).toBeTruthy();
    expect(document.querySelector("svg[aria-hidden='true']")).not.toBeNull();
  });

  it("puts the section's title first in the trail, linked to its first page, and does not repeat it there", async () => {
    renderSection(
      <Frame>
        <DocumentPage title="The usual week" trail={[{ label: "Inbox", path: ["f1"] }, { label: "Notes" }]}>
          <p>Body</p>
        </DocumentPage>
      </Frame>,
      "/forms/f1/week",
    );
    const crumbs = await screen.findByTestId("breadcrumbs");
    expect(within(crumbs).getByRole("link", { name: "Forms" }).getAttribute("href")).toBe("/admin/forms");
    expect(within(crumbs).getByRole("link", { name: "Inbox" }).getAttribute("href")).toBe("/admin/forms/f1");
    expect(within(crumbs).getByText("Notes")).toBeTruthy();
    expect(within(crumbs).queryByRole("link", { name: "Notes" })).toBeNull();
    expect(within(crumbs).getByText("The usual week").getAttribute("aria-current")).toBe("page");
    cleanup();
    renderSection(
      <Frame>
        <DocumentPage title="Forms">
          <p>Body</p>
        </DocumentPage>
      </Frame>,
      "/forms",
    );
    const root = await screen.findByTestId("breadcrumbs");
    expect(root.textContent).toBe("Forms");
    expect(within(root).queryByRole("link")).toBeNull();
  });

  it("names a button that has only an icon by its tip", () => {
    renderIn(<Button icon="check" tip="Mark as handled" />);
    expect(screen.getByRole("button", { name: "Mark as handled" })).toBeTruthy();
  });

  it("gives a link Button's look with a variant, and a plain link without one", async () => {
    renderSection(
      <div>
        <SectionLink path={["a"]} variant="primary" size="sm" icon="plus" data-testid="button-link">
          Add
        </SectionLink>
        <SectionLink path={["b"]} data-testid="plain-link">
          Plain
        </SectionLink>
        <EntryLink id="e-1" variant="danger" icon="trash" tip="Delete entry" data-testid="button-entry" />
        <EntryLink id="e-2" data-testid="plain-entry">
          Plain entry
        </EntryLink>
      </div>,
    );
    const buttonLink = await screen.findByTestId("button-link");
    expect(buttonLink.className).toContain("button button-primary button-sm");
    expect(buttonLink.querySelector("svg")).not.toBeNull();
    const plain = screen.getByTestId("plain-link");
    expect(plain.className).not.toContain("button");
    expect(plain.querySelector("svg")).toBeNull();
    const buttonEntry = screen.getByTestId("button-entry");
    expect(buttonEntry.className).toContain("button button-danger");
    expect(buttonEntry.getAttribute("aria-label")).toBe("Delete entry");
    expect(buttonEntry.querySelector("svg")).not.toBeNull();
    expect(screen.getByTestId("plain-entry").className).not.toContain("button");
  });

  it("gives a part's heading an id of its own, and no card inside its card", () => {
    renderIn(
      <>
        <DocumentPart title="In a card">
          <EmptyDocument icon="inbox" title="Nothing" />
        </DocumentPart>
        <DocumentPart title="Bare" bare>
          <EmptyDocument icon="inbox" title="Nothing" />
        </DocumentPart>
      </>,
    );
    expect(within(screen.getByRole("region", { name: "In a card" })).getByTestId("document-empty").className).toBe("");
    expect(within(screen.getByRole("region", { name: "Bare" })).getByTestId("document-empty").className).toBe("card");
  });

  it("draws the admin's NotFound inside a router", async () => {
    renderIn(
      <StoryRouter path="/missing">
        <NotFound />
      </StoryRouter>,
    );
    expect(await screen.findByRole("heading", { level: 1, name: "Page not found" })).toBeTruthy();
  });

  it("draws the admin's Toast", async () => {
    render(
      <FakeAdmin services={servicesFor(fakeHost(() => undefined))} queries={testQueryClient()}>
        <Toast message={{ id: 1, text: "It is back on the list.", action: { label: "Undo", run: () => undefined } }} onClose={() => undefined} />
      </FakeAdmin>,
    );
    expect(await screen.findByTestId("toast")).toBeTruthy();
    expect(screen.getByTestId("toast").textContent).toContain("It is back on the list.");
  });
});

describe("SiteName", () => {
  it("shows a site's mark and its name in the UI language", async () => {
    const { unmount } = renderIn(<SiteName site="main" />, libraryHost());
    await waitFor(() => expect(screen.getByText("Library")).toBeTruthy());
    expect(document.querySelector(".site-mark")).not.toBeNull();
    unmount();
    renderIn(<SiteName site="main" />, libraryHost(), { browserLanguages: ["nb"] });
    await waitFor(() => expect(screen.getByText("Biblioteket")).toBeTruthy());
  });

  it("shows nothing for no site, and the id for an unknown one", async () => {
    const { container, unmount } = renderIn(<SiteName site={null} />, libraryHost());
    await waitFor(() => expect(container.innerHTML).toBe(""));
    unmount();
    renderIn(<SiteName site="gone" />, libraryHost());
    await waitFor(() => expect(screen.getByText("gone")).toBeTruthy());
  });
});

describe("useMe, useActorName and useFormats", () => {
  it("gives the signed-in person as an actor, and names actors the admin's way", async () => {
    function Me() {
      const me = useMe();
      const name = useActorName();
      if (me === null) return <p>not yet</p>;
      return (
        <dl>
          <dt>id</dt>
          <dd data-testid="me-id">{me.id}</dd>
          <dt>name</dt>
          <dd data-testid="me-name">{me.name ?? ""}</dd>
          <dt>client</dt>
          <dd data-testid="me-client">{me.client ?? ""}</dd>
          <dt>named</dt>
          <dd data-testid="named">
            {[
              name(me),
              name({ id: "local-developer", kind: "user" }),
              name({ id: "system", kind: "system" }),
              name({ id: "service:ci", client: "CI" }),
              name({ id: "nobody@example.com" }),
            ].join("|")}
          </dd>
        </dl>
      );
    }
    renderIn(<Me />);
    await waitFor(() => expect(screen.getByTestId("me-id").textContent).toBe("ola@example.com"));
    expect(screen.getByTestId("me-name").textContent).toBe("Ola Nordmann");
    expect(screen.getByTestId("me-client").textContent).toBe("aronia-admin");
    expect(screen.getByTestId("named").textContent).toBe("Ola Nordmann|Local developer|Aronia|CI|nobody@example.com");
  });

  it("formats dates, relative times, days, numbers and language names in the admin's language", async () => {
    function Formats() {
      const formats = useFormats();
      const now = Date.parse("2026-12-09T14:33:00Z");
      return (
        <dl>
          <dt>dateTime</dt>
          <dd data-testid="dateTime">{formats.dateTime("2026-12-09T14:30:00Z")}</dd>
          <dt>relative</dt>
          <dd data-testid="relative">{formats.relative("2026-12-09T14:30:00Z", now)}</dd>
          <dt>day</dt>
          <dd data-testid="day">{formats.day("2026-12-09T00:00:00Z")}</dd>
          <dt>number</dt>
          <dd data-testid="number">{formats.number(1234.5)}</dd>
          <dt>language</dt>
          <dd data-testid="language">{formats.languageName("nb")}</dd>
        </dl>
      );
    }
    const { unmount } = renderIn(<Formats />);
    await waitFor(() => expect(screen.getByTestId("number").textContent).toBe(new Intl.NumberFormat("en").format(1234.5)));
    expect(screen.getByTestId("dateTime").textContent).toBe(new Intl.DateTimeFormat("en", { dateStyle: "medium", timeStyle: "short" }).format(new Date("2026-12-09T14:30:00Z")));
    expect(screen.getByTestId("relative").textContent).toBe(new Intl.RelativeTimeFormat("en", { numeric: "auto", style: "long" }).format(-3, "minute"));
    expect(screen.getByTestId("day").textContent).toBe(
      new Intl.DateTimeFormat("en", { day: "numeric", month: "short", timeZone: "UTC", ...(new Date("2026-12-09T00:00:00Z").getUTCFullYear() === new Date().getUTCFullYear() ? {} : { year: "numeric" }) }).format(new Date("2026-12-09T00:00:00Z")),
    );
    const languageName = (lang: string) => {
      const name = new Intl.DisplayNames(lang, { type: "language" }).of("nb") ?? "";
      return name.charAt(0).toLocaleUpperCase(lang) + name.slice(1);
    };
    expect(screen.getByTestId("language").textContent).toBe(languageName("en"));
    unmount();
    renderIn(<Formats />, () => undefined, { browserLanguages: ["nb"] });
    await waitFor(() => expect(screen.getByTestId("number").textContent).toBe(new Intl.NumberFormat("nb").format(1234.5)));
    expect(screen.getByTestId("language").textContent).toBe(languageName("nb"));
  });
});

describe("useMessages", () => {
  const languages = ["en", "nb", "da", "sv", "de", "fr"] as const;

  const catalog = {
    en: { items: { zero: "zero:en:{count}", one: "one:en:{count}", two: "two:en:{count}", few: "few:en:{count}", many: "many:en:{count}", other: "other:en:{count}" }, hello: "hello:en:{name}" },
    nb: { items: { zero: "zero:nb:{count}", one: "one:nb:{count}", two: "two:nb:{count}", few: "few:nb:{count}", many: "many:nb:{count}", other: "other:nb:{count}" }, hello: "hello:nb:{name}" },
    da: { items: { zero: "zero:da:{count}", one: "one:da:{count}", two: "two:da:{count}", few: "few:da:{count}", many: "many:da:{count}", other: "other:da:{count}" }, hello: "hello:da:{name}" },
    sv: { items: { zero: "zero:sv:{count}", one: "one:sv:{count}", two: "two:sv:{count}", few: "few:sv:{count}", many: "many:sv:{count}", other: "other:sv:{count}" }, hello: "hello:sv:{name}" },
    de: { items: { zero: "zero:de:{count}", one: "one:de:{count}", two: "two:de:{count}", few: "few:de:{count}", many: "many:de:{count}", other: "other:de:{count}" }, hello: "hello:de:{name}" },
    fr: { items: { zero: "zero:fr:{count}", one: "one:fr:{count}", two: "two:fr:{count}", few: "few:fr:{count}", many: "many:fr:{count}", other: "other:fr:{count}" }, hello: "hello:fr:{name}" },
  } as const;

  function PluralView({ counts }: { counts: readonly number[] }) {
    const t = useMessages(catalog);
    return (
      <ul>
        {counts.map((count) => (
          <li key={count} data-testid={`count-${count}`}>
            {t("items", { count })}
          </li>
        ))}
        <li data-testid="hello">{t("hello", { name: "Ada" })}</li>
      </ul>
    );
  }

  it("chooses plural forms with Intl.PluralRules in each of the six languages", async () => {
    const counts = [0, 1, 2, 1_000_000];
    for (const language of languages) {
      const rendered = renderIn(<PluralView counts={counts} />, () => undefined, { browserLanguages: [language] });
      const rules = new Intl.PluralRules(language);
      const numbers = new Intl.NumberFormat(language);
      for (const count of counts) {
        const category = rules.select(count);
        await waitFor(() => expect(screen.getByTestId(`count-${count}`).textContent).toBe(`${category}:${language}:${numbers.format(count)}`));
      }
      expect(screen.getByTestId("hello").textContent).toBe(`hello:${language}:Ada`);
      rendered.unmount();
    }
  });

  it("chooses an English fallback's plural form with English rules, also in French", async () => {
    const onlyEnglish = {
      en: {
        items: { one: "{count} item", other: "{count} items" },
      },
    } as const;
    function Fallback() {
      const t = useMessages(onlyEnglish);
      return <p data-testid="none">{t("items", { count: 0 })}</p>;
    }
    renderIn(<Fallback />, () => undefined, { browserLanguages: ["fr"] });
    await waitFor(() => expect(screen.getByTestId("none").textContent).toBe("0 items"));
  });

  it("shows English where the language has no text, plural count included", async () => {
    const onlyEnglish = {
      en: {
        items: { one: "{count} item", other: "{count} items" },
        hello: "Hello {name}",
        missing: "Only in English.",
      },
      nb: {
        hello: "Hei {name}",
      },
    } as const;
    function Fallback() {
      const t = useMessages(onlyEnglish);
      return (
        <ul>
          <li data-testid="one">{t("items", { count: 1 })}</li>
          <li data-testid="many">{t("items", { count: 3 })}</li>
          <li data-testid="hello">{t("hello", { name: "Ola" })}</li>
          <li data-testid="missing">{t("missing")}</li>
        </ul>
      );
    }
    renderIn(<Fallback />, () => undefined, { browserLanguages: ["nb"] });
    await waitFor(() => expect(screen.getByTestId("one").textContent).toBe("1 item"));
    expect(screen.getByTestId("many").textContent).toBe("3 items");
    expect(screen.getByTestId("hello").textContent).toBe("Hei Ola");
    expect(screen.getByTestId("missing").textContent).toBe("Only in English.");
  });

  it("limits the keys t takes to the English catalog", () => {
    const catalogs = {
      en: { items: { one: "{count} item", other: "{count} items" } },
      nb: { items: { one: "{count} element", other: "{count} elementer" }, onlyNorwegian: "Bare norsk" },
    } satisfies import("@aronia-cms/admin-extensions").MessageCatalogs;
    function check(t: Translate<typeof catalogs>): void {
      t("items", { count: 1 });
      // @ts-expect-error a key missing in English is not a key, even when another language has it
      t("onlyNorwegian");
      // @ts-expect-error a plural's count is a number
      t("items", { count: "one" });
    }
    expect(check).toBeDefined();
  });
});

describe("confirmation and the admin's client", () => {
  it("runs a dry run, keeps its confirm token and recognizes an outdated one", async () => {
    const calls: { path: string; token: string | null }[] = [];
    const host = fakeHost((call) => {
      if (call.path === `${BASE}/entries/e1/delete?dryRun=true`) {
        return { status: 200, body: { entry: "e1" }, headers: { "aronia-confirm-token": "ct_1" } };
      }
      if (call.path === `${BASE}/entries/e1/delete`) {
        calls.push({ path: call.path, token: call.confirmToken });
        if (call.confirmToken === "stale") {
          return { status: 409, body: { type: "about:blank", title: "Conflict", status: 409, code: "conflict", reason: "badConfirmToken", detail: "Outdated.", hint: null } };
        }
        return { status: 200, body: { entry: "e1" } };
      }
      return undefined;
    });
    const api = createAuthoringClient({ token: () => "tok", fetch: host.fetch });
    const dry = await dryRun(api, "entries.delete", { entry: "e1" });
    expect(dry).toEqual({ result: { entry: "e1" }, token: "ct_1" });
    await api.call("entries.delete", { entry: "e1" }, confirmed(dry.token));
    expect(calls).toEqual([{ path: `${BASE}/entries/e1/delete`, token: "ct_1" }]);
    let error: unknown;
    try {
      await api.call("entries.delete", { entry: "e1" }, confirmed("stale"));
    } catch (caught: unknown) {
      error = caught;
    }
    expect(dryRunOutdated(error)).toBe(true);
    expect(dryRunOutdated(new Error("not an Aronia error"))).toBe(false);
  });

  it("recognizes a call that failed because the person is signed out", async () => {
    const session = new Session({
      fetch: async () => new Response(null, { status: 401 }),
      now: () => 0,
      location: () => "/admin/",
      navigate: () => undefined,
    });
    let caught: unknown;
    try {
      await session.token();
    } catch (error) {
      caught = error;
    }
    expect(isSignInRequired(caught)).toBe(true);
    expect(isSignInRequired(new SignInRequired("Signed out."))).toBe(true);
    expect(isSignInRequired(new Error("plain"))).toBe(false);
    expect(isSignInRequired(new AroniaError({ type: "about:blank", title: "Not found", status: 404, code: "not_found", reason: null, detail: null, hint: null, fix: null, errors: [] }))).toBe(false);
  });

  it("recognizes a real error from useAuthoring with the admin's own isAroniaError", async () => {
    const handler: Handler = (call) => {
      if (call.path === `${BASE}/forms` && call.method === "GET") {
        return problem(403, "refused", "approvalRequired", "Approval required", "Ask for approval.");
      }
      return undefined;
    };
    let caught: unknown;
    function Caller() {
      const api = useAuthoring();
      return (
        <button
          type="button"
          onClick={() => {
            void api.call("forms.list").catch((error: unknown) => {
              caught = error;
            });
          }}
        >
          Call
        </button>
      );
    }
    renderIn(<Caller />, handler);
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Call" }));
      await new Promise((resolve) => setTimeout(resolve, 20));
    });
    expect(caught).toBeDefined();
    expect(isAroniaError(caught)).toBe(true);
    expect(isAroniaError(caught, "refused")).toBe(true);
    expect(isAroniaError(new Error("plain"))).toBe(false);
    if (isAroniaError(caught)) expect(caught.reason).toBe("approvalRequired");
  });
});
