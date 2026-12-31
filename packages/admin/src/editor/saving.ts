// What an open form saves, as one: its entry, and the pictures described in it (PictureText.tsx), each written by a
// session of its own. The bar, leaving, trying again and publishing go by all of them (docs/spec/13-admin.md#saving).
import type { AuthoringClient } from "@aronia-cms/client/authoring";
import { isReference } from "../model/diff.js";
import type { TypeDef } from "../model/form.js";
import { sessionOptions } from "./useFormValue.js";
import type { OpenForm } from "./leave.js";
import { EditorSession, type Entry, type SaveState } from "./session.js";

/** A picture described in the form, and the field it is chosen in. */
export interface PictureForm extends OpenForm {
  path: string;
  /** Somebody went into its text: read again now and then, as the form is. */
  entered: boolean;
  /** It lacks the open language, whose status then says nothing, and has edits in the shared draft: those of a picture that was never published are all of it. */
  waits: boolean;
}

export class FormSaving {
  private readonly pictures = new Map<string, PictureForm>();
  private readonly listeners = new Set<() => void>();
  private readonly stops: (() => void)[] = [];
  private version = 0;

  constructor(
    private readonly api: AuthoringClient,
    private readonly form: OpenForm,
  ) {
    this.follow(form.session);
  }

  private follow(session: EditorSession): void {
    this.stops.push(
      session.subscribe(() => this.changed()),
    );
  }

  subscribe = (listener: () => void): (() => void) => {
    this.listeners.add(listener);
    return () => this.listeners.delete(listener);
  };

  getVersion = (): number => this.version;

  /** The form of a picture chosen at a path: one, however many places show it, kept while this form is open. */
  picture(entry: Entry, type: TypeDef, path: string): PictureForm {
    const known = this.pictures.get(entry.id);
    if (known) {
      known.path = path;
      return known;
    }
    const { model, session } = this.form;
    const locale = type.localized ? session.target.locale : null;
    const own = new EditorSession(this.api, { entry: entry.id, locale, changeset: session.target.changeset }, entry, { ...sessionOptions(model, type), me: session.me, ...(session.lostNote ? { lostNote: session.lostNote } : {}), ...(session.takenNote ? { takenNote: session.takenNote } : {}), ...(session.takes ? { takes: session.takes } : {}), addsLocale: true });
    const form: PictureForm = { session: own, model, type, path, entered: false, waits: false };
    this.pictures.set(entry.id, form);
    this.follow(own);
    return form;
  }

  get pictureForms(): readonly PictureForm[] {
    return [...this.pictures.values()];
  }

  /** The pictures described here that the form still uses. */
  get usedPictures(): readonly string[] {
    return [...this.pictures].flatMap(([id, { path }]) => {
      const value = this.form.session.valueAt(path);
      return isReference(value) && value.id === id ? [id] : [];
    });
  }

  /** Whether a picture the form uses has edits that aren't on the site, which can go out from here. */
  get picturesChanged(): boolean {
    return this.usedPictures.some((id) => {
      const { session } = this.pictures.get(id)!;
      return session.dirty || (session.missing ? this.pictures.get(id)!.waits : session.sys.status !== "published");
    });
  }

  /** What a picture's shared drafts say of it, for one that lacks the open language. */
  pictureWaits(form: PictureForm, waits: boolean): void {
    if (form.waits === waits) return;
    form.waits = waits;
    this.changed();
  }

  private changed(): void {
    this.version++;
    for (const listener of [...this.listeners]) listener();
  }

  get forms(): readonly OpenForm[] {
    return [this.form, ...this.pictures.values()];
  }

  private get sessions(): EditorSession[] {
    return this.forms.map((f) => f.session);
  }

  /** Saved only when all of it is. */
  get state(): SaveState {
    const states = this.sessions.map((s) => s.state);
    return (["unsaved", "saving", "attention"] as const).find((s) => states.includes(s)) ?? "saved";
  }

  get savedAt(): string | null {
    return this.sessions.reduce<string | null>((last, { savedAt }) => (savedAt !== null && (last === null || Date.parse(savedAt) > Date.parse(last)) ? savedAt : last), null);
  }

  get offline(): boolean {
    return this.sessions.some((s) => s.state === "unsaved" && s.offline);
  }

  get dirty(): boolean {
    return this.sessions.some((s) => s.dirty);
  }

  get unsaved(): boolean {
    return this.sessions.some((s) => s.unsaved);
  }

  async flush(): Promise<void> {
    await Promise.all(this.sessions.map((s) => s.flush()));
  }

  /** As the page is hidden or going away (`EditorSession.flushLeaving`). */
  async flushLeaving(): Promise<void> {
    await Promise.all(this.sessions.map((s) => s.flushLeaving()));
  }

  /** As the page goes away for good (`EditorSession.lastWords`). */
  lastWords(): void {
    for (const s of this.sessions) s.lastWords();
  }

  async saved(): Promise<boolean> {
    await this.flush();
    return !this.unsaved;
  }

  /** Sends again what didn't arrive. */
  async retry(): Promise<void> {
    await Promise.all(this.sessions.filter((s) => s.state === "unsaved").map((s) => s.retry()));
  }

  /** Reads again what has nothing on its way. */
  async refresh(): Promise<void> {
    const read = [this.form, ...this.pictureForms.filter((p) => p.entered)];
    await Promise.all(read.filter((f) => !f.session.dirty).map((f) => f.session.reread()));
  }

  /**
   * The pictures described here go on in the shared draft: all, or those a changeset refused for this reason. One that
   * can't be read there keeps its text, unsaved, where it is.
   */
  async movePictures(...refusedFor: string[]): Promise<void> {
    await Promise.all(
      this.pictureForms.map(async ({ session }) => {
        if (refusedFor.length > 0 && !session.heldAt().some((h) => h.refusal.reason !== null && refusedFor.includes(h.refusal.reason))) return;
        const { entry, locale } = session.target;
        try {
          await session.moveTo(null, await this.api.call("entries.get", { entry, locale, changeset: null }));
        } catch {
          // Still held, with what the core said.
        }
      }),
    );
  }

  /** The pictures described here that are in another layer than their form's go on there. */
  async followPictures(): Promise<void> {
    await Promise.all(
      this.pictureForms.map(async ({ session }) => {
        if (session.foundIn === null) return;
        const { entry, locale } = session.target;
        const { changeset } = session.foundIn;
        try {
          await session.moveTo(changeset, await this.api.call("entries.get", { entry, locale, changeset }));
        } catch {
          // Tried again when it is read again.
        }
      }),
    );
  }

  /** Takes no more text: another form of the same entry comes in its place. */
  handOver(): void {
    for (const s of this.sessions) s.setReadOnly(true);
  }

  /** The form closed: what is left is written. */
  close(): void {
    for (const s of this.sessions) void s.flush().finally(() => s.dispose());
  }
}
