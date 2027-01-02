// Comments on the page (docs/spec/15-comments.md#in-the-admin): the admin says which comments to mark (`aronia:comments`), and
// the overlay finds their words, draws them and a marker beside each, and says which the page shows and where the chosen one
// is (`aronia:marks`), which was pressed (`aronia:chosen`) and what the person has selected (`aronia:selection`). All of it is
// drawn in a shadow root of the overlay's own beside the page: nothing the site renders is written to, so hydration finds
// its elements as it left them, and the site's styles don't reach the markers. The words are tinted boxes the pointer goes
// through, so a link, a double-click and a selection work as they did.

import { parseEditableRef } from "./editable.js";
import { blockAround, fieldTexts, findQuote, piecesOf, quoteOf, selectedIn, type FieldRef, type FieldText, type Piece } from "./quote.js";
import type { CommentMark, CommentSelection, CommentsMessage, MarksMessage, RegionRect } from "./protocol.js";

const STYLE = `:host{all:initial!important;position:absolute!important;top:0!important;left:0!important;width:0!important;height:0!important;overflow:visible!important;z-index:2147483645!important;--open:var(--aronia-comment-color,#4a40b4);--fixed:var(--aronia-comment-fixed-color,#0f6b66)}
.end{position:absolute;left:0;width:1px;height:1px;pointer-events:none}
.words>div{position:absolute;box-sizing:border-box;pointer-events:none;--tone:var(--open);border-bottom:2px solid var(--tone);background:color-mix(in srgb,var(--tone) 12%,transparent)}
.words>.dark{--open:var(--aronia-comment-color,#aeb3f7);--fixed:var(--aronia-comment-fixed-color,#5cc2b9);--tone:var(--open)}
.words>.fixed{--tone:var(--fixed)}
.words>.over{background:color-mix(in srgb,var(--tone) 22%,transparent)}
.words>.on{background:color-mix(in srgb,var(--tone) 32%,transparent)}
.words>.box{border:0;background:none;border-radius:4px}
.words>.box.on{outline:3px solid var(--tone);outline-offset:3px}
button{all:unset;position:absolute;box-sizing:border-box;display:flex;align-items:center;justify-content:center;gap:6px;cursor:pointer;pointer-events:auto;font:700 calc(12px*var(--k,1))/1 system-ui,sans-serif;color:#fff;-webkit-user-select:none;user-select:none;-webkit-tap-highlight-color:transparent}
.marker{height:calc(30px*var(--k,1));min-width:calc(30px*var(--k,1));padding:0 calc(9px*var(--k,1));border-radius:calc(15px*var(--k,1));border-bottom-left-radius:3px;background:var(--open);box-shadow:0 0 0 1.5px #fff,0 2px 6px rgb(27 24 36/.2);white-space:nowrap}
.marker.fixed{background:var(--fixed)}
.marker::before{content:"";position:absolute;inset:-7px}
.marker.on{box-shadow:0 0 0 1.5px #fff,0 0 0 4.5px color-mix(in srgb,var(--open) 45%,transparent)}
.marker.tucked:not(:focus-visible){opacity:0;pointer-events:none}
button:focus-visible{outline:3px solid #fff;outline-offset:-4px;box-shadow:0 0 0 3px #0b0920,0 0 0 5px #fff}
.picture{height:calc(36px*var(--k,1));padding:0 calc(12px*var(--k,1));border-radius:6px;background:#0b0920;font-size:calc(13px*var(--k,1));font-weight:600;box-shadow:0 2px 8px rgb(0 0 0/.3)}
.picture svg{width:calc(16px*var(--k,1));height:calc(16px*var(--k,1));fill:none;stroke:currentColor;stroke-width:1.75;stroke-linecap:round;stroke-linejoin:round}
[hidden]{display:none!important}
@media (pointer:coarse){.picture{height:calc(44px*var(--k,1))}}
@media print{.words,.markers{display:none}}
@media (forced-colors:active){.words>div{border-bottom-color:Highlight}.marker{border:1px solid ButtonText}}`;

/** A picture's place among the page's own elements. */
const PICTURES = "img,picture,video,svg[role=img]";
/** What a press on is the page's own. */
const ACTS = "a[href],button,summary,label,input,select,textarea,[contenteditable],[role=button]";

/** How far down the page what is revealed comes, and what counts as in sight already. */
const REVEALED_AT = 0.28;
const REVEALED_AT_NARROW = 0.12;
const NARROW = 820;
/** The room a thread takes under its words, in the page's pixels. */
const THREAD_ROOM = 360;
/** How long the page may grow under what was revealed (images that load late) and have it brought back. */
const SETTLE_MS = 1200;
/** How long the page is left to settle before the comments are looked for again. */
const LOOK_MS = 120;
const GAP = 14;
const STEP = 34;
/** How much larger than in a page drawn at its own size a marker gets. */
const GROWN_MOST = 2;

interface Found {
  mark: CommentMark;
  /** The words; none for a comment on a whole field, picture or entry. */
  pieces: Piece[];
  /** What it is on, whose right side the marker stands at. */
  element: Element;
  /** A picture, or a place without words of its own: outlined when it is chosen, never tinted. */
  box: boolean;
  /** Its text is drawn light, so the ground is dark. */
  dark: boolean;
  boxes: HTMLElement[];
  marker: HTMLButtonElement | null;
}

export interface CommentsHost {
  doc: Document;
  /** The overlay's own nodes, and what is never text. */
  ignored: (node: Node) => boolean;
  /** The page's regions of a field (its own, those inside it, else the closest around it), or of the whole entry, in its order. */
  regions: (entry: string, path: string | undefined) => { element: Element; locale: string }[];
  /** Comments are only for somebody who reads the page (Browse), not while it is edited or pointed at. */
  quiet: () => boolean;
  select: (selection: CommentSelection | null, write: boolean) => void;
  chosen: (id: string | null, marker: boolean) => void;
  marks: (message: Pick<MarksMessage, "found" | "chosen">) => void;
}

const unite = (rects: readonly DOMRect[]): RegionRect => {
  const x = Math.min(...rects.map((r) => r.left));
  const y = Math.min(...rects.map((r) => r.top));
  return { x, y, width: Math.max(...rects.map((r) => r.right)) - x, height: Math.max(...rects.map((r) => r.bottom)) - y };
};

/** A line's boxes as one: each formatted stretch of the words has its own. */
function lines(rects: readonly DOMRect[]): DOMRect[] {
  const out: DOMRect[] = [];
  for (const rect of rects) {
    if (rect.width < 1 || rect.height < 1) continue;
    const last = out[out.length - 1];
    const same = last !== undefined && Math.min(last.bottom, rect.bottom) - Math.max(last.top, rect.top) > Math.min(last.height, rect.height) / 2 && rect.left - last.right < rect.height && last.left - rect.right < rect.height;
    if (same) {
      const box = unite([last, rect]);
      out[out.length - 1] = new DOMRect(box.x, box.y, box.width, box.height);
    } else out.push(rect);
  }
  return out;
}

/** The comments on a page in the admin's frame. */
export class PageComments {
  private readonly doc: Document;
  private readonly win: Window & typeof globalThis;
  private readonly root: HTMLElement;
  private readonly words: HTMLElement;
  private readonly markers: HTMLElement;
  private readonly pictureButton: HTMLButtonElement;
  /** Lets a short page scroll until the thread has room under the words, without touching its layout. */
  private readonly end: HTMLElement;
  private asked: CommentsMessage | null = null;
  private found: Found[] = [];
  private said = "";
  private over: Found | null = null;
  private picture: Element | null = null;
  /** The chosen comment hasn't been brought into view yet: its page may still be loading. */
  private reveal: string | null = null;
  private settling = 0;
  private looking: ReturnType<typeof setTimeout> | undefined;
  private selecting: ReturnType<typeof setTimeout> | undefined;
  /** The person did something in this frame: nothing is said to be selected before. */
  private acted = false;
  private pressing = false;
  private selection: CommentSelection | null = null;
  private selectedRange: Range | null = null;
  private selectedPicture: Element | null = null;

  constructor(private readonly host: CommentsHost) {
    const doc = (this.doc = host.doc);
    this.win = (doc.defaultView ?? window) as Window & typeof globalThis;
    this.root = doc.createElement("div");
    this.root.id = "aronia-comments";
    this.root.setAttribute("data-aronia-ui", "");
    const shadow = this.root.attachShadow({ mode: "open" });
    const style = doc.createElement("style");
    style.textContent = STYLE;
    this.words = doc.createElement("div");
    this.words.className = "words";
    this.words.setAttribute("aria-hidden", "true");
    this.markers = doc.createElement("div");
    this.markers.className = "markers";
    this.markers.setAttribute("role", "group");
    this.pictureButton = doc.createElement("button");
    this.pictureButton.type = "button";
    this.pictureButton.className = "picture";
    this.pictureButton.hidden = true;
    this.pictureButton.append(this.icon(), doc.createElement("span"));
    this.pictureButton.addEventListener("click", () => this.onPicture());
    this.end = doc.createElement("div");
    this.end.className = "end";
    this.end.hidden = true;
    shadow.append(style, this.words, this.markers, this.pictureButton, this.end);
    // A press on what the overlay drew is no press on the page, and takes no selection away. The frame takes the focus by hand, which
    // that stops too: the admin hears only a frame that has it.
    shadow.addEventListener("mousedown", (event) => {
      event.preventDefault();
      this.win.focus();
    });
    doc.body.appendChild(this.root);
    doc.addEventListener("selectionchange", this.onSelection);
    for (const type of ["pointerup", "pointercancel"] as const) doc.addEventListener(type, this.onRelease, true);
    doc.addEventListener("keydown", this.onKey, true);
    doc.addEventListener("pointerdown", this.onPress, true);
  }

  /** The admin's set. */
  show(message: CommentsMessage): void {
    const before = this.asked?.chosen ?? null;
    this.asked = message;
    if (message.chosen !== null && message.chosen !== before) this.reveal = message.chosen;
    else if (message.chosen === null) {
      this.reveal = null;
      this.end.hidden = true;
    }
    this.markers.setAttribute("aria-label", message.messages.list ?? "Comments");
    this.pictureButton.lastElementChild!.textContent = message.messages.comment ?? "Comment";
    if (!message.select) {
      this.hidePicture();
      this.say(null);
    }
    // What is being written about is marked: the browser's own selection under it isn't needed.
    if (message.marks.some((mark) => mark.tone === "draft")) {
      this.selection = this.selectedRange = this.selectedPicture = null;
      this.win.getSelection()?.removeAllRanges();
    }
    this.look();
  }

  /** The page rendered anew: where the comments are is looked up again, when it has settled for a moment. */
  changed(): void {
    if (this.asked === null) return;
    this.place();
    if (this.selection !== null) this.resay();
    if (this.asked.marks.length === 0) return;
    clearTimeout(this.looking);
    this.looking = setTimeout(() => this.look(), LOOK_MS);
  }

  /** What moved on the page (a scroll, a resize): everything is drawn where it is now. */
  moved(): void {
    if (this.asked === null) return;
    this.hidePicture();
    this.place();
    if (this.selection !== null) this.resay();
  }

  /** The page grew or shrank: what was just revealed is brought back. */
  resized(): void {
    if (this.asked === null) return;
    this.place();
    const chosen = this.chosen();
    if (chosen !== null && Date.now() < this.settling) this.bring(chosen, "instant" as ScrollBehavior);
  }

  /** Another page, without a load. */
  left(): void {
    this.selection = this.selectedRange = this.selectedPicture = null;
    this.said = "";
    this.hidePicture();
  }

  /** A click that is the page's too: on marked words it opens their thread, beside them it ends the open one. */
  click(event: MouseEvent): void {
    if (this.asked === null || this.host.ignored(event.target as Node)) return;
    const target = event.target as Element;
    if (target.closest(ACTS) !== null) return;
    const selected = this.win.getSelection();
    if (event.detail > 1 || (selected !== null && !selected.isCollapsed)) return;
    const found = this.at(event.clientX, event.clientY);
    if (found !== null) return this.host.chosen(found.mark.id, false);
    const picture = this.asked.select ? this.pictureAt(target) : null;
    // Under a finger no button shows over a picture: a press on it is what offers one.
    if (picture !== null && this.pictureButton.hidden) {
      const had = this.onElement(picture.element);
      if (had !== null) return this.host.chosen(had.mark.id, false);
      this.selectedPicture = picture.element;
      this.say(this.ofPicture(picture));
      return;
    }
    if (this.asked.chosen !== null) this.host.chosen(null, false);
  }

  /** What the pointer is over: marked words show it, and a picture offers a comment. */
  move(event: Pick<MouseEvent, "target" | "clientX" | "clientY">): void {
    if (this.asked === null) return;
    const target = event.target as Element | null;
    if (target === null || typeof target.closest !== "function" || target === this.root) return;
    const on = this.host.quiet() && target.closest(ACTS) === null ? this.at(event.clientX, event.clientY) : null;
    if (on !== this.over) {
      this.over = on;
      this.doc.documentElement.toggleAttribute("data-aronia-comment-over", on !== null);
      this.paint();
    }
    const fine = typeof this.win.matchMedia !== "function" || this.win.matchMedia("(hover: hover)").matches;
    const picture = fine && this.asked.select && this.host.quiet() ? this.pictureAt(target) : null;
    if (picture === null) return this.hidePicture();
    if (picture.element === this.picture) return;
    this.picture = picture.element;
    this.pictureButton.hidden = false;
    const box = picture.element.getBoundingClientRect();
    this.pictureButton.style.left = `${box.right - 10 - this.pictureButton.offsetWidth + this.win.scrollX}px`;
    this.pictureButton.style.top = `${Math.max(box.top, 0) + 10 + this.win.scrollY}px`;
  }

  dispose(): void {
    this.asked = null;
    clearTimeout(this.looking);
    clearTimeout(this.selecting);
    this.doc.removeEventListener("selectionchange", this.onSelection);
    for (const type of ["pointerup", "pointercancel"] as const) this.doc.removeEventListener(type, this.onRelease, true);
    this.doc.removeEventListener("keydown", this.onKey, true);
    this.doc.removeEventListener("pointerdown", this.onPress, true);
    this.doc.documentElement.removeAttribute("data-aronia-comment-over");
    this.root.remove();
  }

  // ---- The marks ----

  /** Finds every comment on the page as it is now, and draws it. */
  private look(): void {
    clearTimeout(this.looking);
    const asked = this.asked;
    if (asked === null) return;
    const fields = asked.marks.length > 0 ? fieldTexts(this.doc.body, this.host.ignored) : [];
    const markers = new Map(this.found.map((f) => [f.mark.id, f.marker]));
    for (const f of this.found) for (const box of f.boxes) box.remove();
    this.over = null;
    const found: Found[] = [];
    for (const mark of asked.marks) {
      const place = this.find(mark, fields);
      if (place === null) continue;
      const light = this.isLight(place.element);
      found.push({ mark, ...place, dark: light, boxes: [], marker: mark.label === undefined ? null : (markers.get(mark.id) ?? this.newMarker()) });
      markers.delete(mark.id);
    }
    for (const marker of markers.values()) marker?.remove();
    // In the page's order: the one a person meets first is first under Tab, and in the admin's list.
    const top = (f: Found) => this.rects(f)[0];
    const order = found.map((f) => ({ f, at: top(f) })).sort((a, b) => (a.at?.top ?? Infinity) - (b.at?.top ?? Infinity) || (a.at?.left ?? 0) - (b.at?.left ?? 0));
    this.found = order.map(({ f }) => f);
    let previous: Element | null = null;
    for (const { marker, mark } of this.found) {
      if (marker === null) continue;
      marker.textContent = mark.label!;
      marker.setAttribute("aria-label", mark.name ?? mark.label!);
      marker.title = mark.name ?? "";
      const after: Element | null = previous === null ? this.markers.firstElementChild : previous.nextElementSibling;
      // Only what moved is moved: an element put in again loses the focus.
      if (after !== marker) this.markers.insertBefore(marker, after);
      marker.onclick = () => this.host.chosen(mark.id, true);
      previous = marker;
    }
    this.place();
    const chosen = this.chosen();
    if (chosen !== null && this.reveal === chosen.mark.id) {
      this.reveal = null;
      this.settling = Date.now() + SETTLE_MS;
      this.bring(chosen, "smooth");
    }
  }

  /** Where a comment is: its words, else its field or picture (the text has changed), else the entry's first place. */
  private find(mark: CommentMark, fields: readonly FieldText[]): Pick<Found, "pieces" | "element" | "box"> | null {
    if (mark.path !== null && mark.quote !== undefined) {
      let best: { field: FieldText; from: number; to: number; score: number; size: number } | null = null;
      for (const field of fields) {
        if (field.ref.entry !== mark.entry || field.ref.path !== mark.path || (mark.locale !== null && field.ref.locale !== mark.locale)) continue;
        const at = findQuote(field.text, { quote: mark.quote, before: mark.before, after: mark.after });
        if (at === null) continue;
        // A field shown twice (a heading, and its crumb in a menu): the larger one is the one that is read.
        const element = field.nodes[field.at.node[at.from]!]!.parentElement;
        const size = element === null ? 0 : parseFloat(this.win.getComputedStyle(element).fontSize) || 0;
        if (best === null || at.score > best.score || (at.score === best.score && size > best.size)) best = { field, ...at, size };
      }
      if (best !== null) {
        const pieces = piecesOf(best.field, best.from, best.to);
        const element = pieces[0] === undefined ? null : blockAround(pieces[0].node);
        if (element !== null) return { pieces, element, box: false };
      }
    }
    const shown = this.host
      .regions(mark.entry, mark.path ?? undefined)
      .filter((r) => mark.locale === null || r.locale === mark.locale)
      .flatMap(({ element }) => [...element.getClientRects()].slice(0, 1).map((rect) => ({ element, rect })));
    // The topmost: the page's attributes and marks are two lists.
    const element = shown.length === 0 ? undefined : shown.reduce((a, b) => (b.rect.top < a.rect.top ? b : a)).element;
    if (element === undefined) return null;
    // A whole plain text is its own words; a picture, a list or a formatted text is a place.
    const field = mark.path === null ? undefined : fields.find((f) => f.ref.entry === mark.entry && f.ref.path === mark.path && (mark.locale === null || f.ref.locale === mark.locale));
    if (field !== undefined && field.nodes.length === 1) {
      const pieces = piecesOf(field, 0, field.text.length);
      return { pieces, element: blockAround(pieces[0]!.node) ?? element, box: false };
    }
    const picture = element.matches(PICTURES) ? element : mark.path !== null && element.textContent?.trim() === "" ? element.querySelector(PICTURES) : null;
    return { pieces: [], element: picture ?? element, box: true };
  }

  private chosen(): Found | null {
    const id = this.asked?.chosen ?? null;
    return id === null ? null : (this.found.find((f) => f.mark.id === id) ?? null);
  }

  private rects(found: Found): DOMRect[] {
    if (found.box) return found.element.isConnected ? [...found.element.getClientRects()].slice(0, 1) : [];
    const rects: DOMRect[] = [];
    for (const { node, start, end } of found.pieces) {
      if (!node.isConnected) continue;
      const range = this.doc.createRange();
      range.setStart(node, Math.min(start, node.data.length));
      range.setEnd(node, Math.min(end, node.data.length));
      rects.push(...range.getClientRects());
    }
    return lines(rects);
  }

  private grow(): number {
    return Math.min(GROWN_MOST, Math.max(1, 1 / (this.asked?.scale ?? 1)));
  }

  /** Draws every mark and marker where its words are now, and says where the chosen one is. */
  private place(): void {
    const x = this.win.scrollX;
    const y = this.win.scrollY;
    const room = this.doc.documentElement.clientWidth - 6;
    // The admin draws a wide page smaller: what is pressed here keeps its size on the screen.
    const k = this.grow();
    this.root.style.setProperty("--k", String(k));
    const step = STEP * k;
    const taken: { left: number; top: number }[] = [];
    const showing: string[] = [];
    let at: MarksMessage["chosen"] = null;
    // Measured first, then drawn: each write between two reads would have the browser lay the page out again.
    const measured = this.found.map((found) => ({ found, rects: this.rects(found), side: found.element.isConnected ? found.element.getBoundingClientRect() : null, width: found.marker?.offsetWidth ?? 0 }));
    for (const { found, rects, side, width } of measured) {
      while (found.boxes.length > rects.length) found.boxes.pop()!.remove();
      rects.forEach((rect, i) => {
        let box = found.boxes[i];
        if (box === undefined) {
          box = this.doc.createElement("div");
          this.words.appendChild(box);
          found.boxes.push(box);
        }
        box.style.left = `${rect.left + x}px`;
        box.style.top = `${rect.top + y}px`;
        box.style.width = `${rect.width}px`;
        // The line stands a little under the letters.
        box.style.height = `${rect.height + (found.box ? 0 : 2)}px`;
      });
      const marker = found.marker;
      if (marker !== null) marker.hidden = rects.length === 0;
      if (rects.length === 0 || side === null) continue;
      showing.push(found.mark.id);
      if (found.mark.id === this.asked?.chosen) at = { id: found.mark.id, rect: unite(rects) };
      if (marker === null) continue;
      const first = rects[0]!;
      const fits = side.right + GAP + width <= room;
      let left = fits ? side.right + GAP : found.box ? Math.min(side.right, room) - width - 10 : Math.min(first.right, room - width);
      let top = found.box ? Math.max(first.top, 0 - y) + (fits ? 0 : 10) : fits ? first.top + (first.height - 30 * k) / 2 : first.top - 32 * k;
      left = Math.max(4, left);
      // Two on one line stand under each other.
      while (taken.some((t) => Math.abs(t.left - left) < step && Math.abs(t.top - top) < step)) top += step;
      taken.push({ left, top });
      marker.classList.toggle("tucked", !fits && !found.box);
      marker.style.left = `${left + x}px`;
      marker.style.top = `${top + y}px`;
    }
    this.paint();
    const message = { found: showing, chosen: at };
    const said = JSON.stringify(message);
    if (said === this.said) return;
    this.said = said;
    this.host.marks(message);
  }

  /** How each looks: its tone, and the chosen one and the one under the pointer stronger. */
  private paint(): void {
    for (const found of this.found) {
      const on = found.mark.id === this.asked?.chosen;
      const look = `${found.mark.tone === "fixed" ? "fixed " : ""}${found.box ? "box " : ""}${found.dark ? "dark " : ""}${on ? "on" : found === this.over ? "over" : ""}`.trim();
      for (const box of found.boxes) box.className = look;
      found.marker?.classList.toggle("on", on);
      found.marker?.classList.toggle("fixed", found.mark.tone === "fixed");
      found.marker?.classList.add("marker");
      if (on) found.marker?.setAttribute("aria-current", "true");
      else found.marker?.removeAttribute("aria-current");
    }
  }

  /** Brings what a thread is about into view, with room for the thread under it; where both show already nothing moves. */
  private bring(found: Found, behavior: ScrollBehavior): void {
    const rects = this.rects(found);
    if (rects.length === 0) return;
    const { y, height } = unite(rects);
    const view = this.win.innerHeight;
    const narrow = this.win.innerWidth <= NARROW;
    const bottom = y + Math.min(height, view / 3);
    if (y >= 50 && bottom <= (narrow ? view * 0.4 : view - Math.min(THREAD_ROOM, view / 2))) return;
    const still = typeof this.win.matchMedia === "function" && this.win.matchMedia("(prefers-reduced-motion: reduce)").matches;
    const top = Math.max(0, this.win.scrollY + y - view * (narrow ? REVEALED_AT_NARROW : REVEALED_AT));
    this.end.hidden = false;
    this.end.style.top = `${top + view - 1}px`;
    this.win.scrollTo({ top, left: this.win.scrollX, behavior: still ? ("instant" as ScrollBehavior) : behavior });
  }

  /** The marked words at a point; of two, the shorter. */
  private at(x: number, y: number): Found | null {
    let best: Found | null = null;
    let least = Infinity;
    for (const found of this.found) {
      if (found.box || found.mark.tone === "draft") continue;
      const rects = this.rects(found);
      if (!rects.some((r) => x >= r.left && x <= r.right && y >= r.top && y <= r.bottom + 2)) continue;
      const size = rects.reduce((sum, r) => sum + r.width, 0);
      if (size < least) [best, least] = [found, size];
    }
    return best;
  }

  private onElement(element: Element): Found | null {
    return this.found.find((f) => f.box && f.mark.tone !== "draft" && f.mark.path !== null && (f.element === element || f.element.contains(element) || element.contains(f.element))) ?? null;
  }

  private isLight(element: Element): boolean {
    const parts = this.win.getComputedStyle(element).color.match(/[\d.]+/g)?.map(Number) ?? [];
    const scale = parts.length >= 3 && parts.slice(0, 3).every((n) => n <= 1) ? 255 : 1;
    return parts.length >= 3 && (0.299 * parts[0]! + 0.587 * parts[1]! + 0.114 * parts[2]!) * scale > 150;
  }

  private newMarker(): HTMLButtonElement {
    const marker = this.doc.createElement("button");
    marker.type = "button";
    marker.className = "marker";
    return marker;
  }

  private icon(): SVGElement {
    const svg = this.doc.createElementNS("http://www.w3.org/2000/svg", "svg");
    svg.setAttribute("viewBox", "0 0 24 24");
    svg.setAttribute("aria-hidden", "true");
    const path = this.doc.createElementNS("http://www.w3.org/2000/svg", "path");
    path.setAttribute("d", "M5.5 4.5h13a1.5 1.5 0 0 1 1.5 1.5v9a1.5 1.5 0 0 1-1.5 1.5H12l-4.5 4v-4h-2A1.5 1.5 0 0 1 4 15V6a1.5 1.5 0 0 1 1.5-1.5Z");
    svg.appendChild(path);
    return svg;
  }

  // ---- A picture ----

  /** The picture at an element, where it has an address of its own: one holding text besides is a list or a text with a picture in it. */
  private pictureAt(target: Element): { element: Element; ref: FieldRef } | null {
    const region = target.closest("[data-aronia]");
    if (region === null) return null;
    const ref = parseEditableRef(region.getAttribute("data-aronia"));
    const picture = region.matches(PICTURES) ? region : region.querySelector(PICTURES);
    if (ref === null || picture === null) return null;
    const caption = region.querySelector("figcaption")?.textContent ?? "";
    return (region.textContent ?? "").replace(caption, "").trim() === "" ? { element: picture, ref } : null;
  }

  private ofPicture({ element, ref }: { element: Element; ref: FieldRef }): CommentSelection {
    return { ...ref, quote: null, before: "", after: "", rect: unite([element.getBoundingClientRect()]) };
  }

  private hidePicture(): void {
    this.picture = null;
    this.pictureButton.hidden = true;
  }

  private onPicture(): void {
    const element = this.picture;
    const picture = element === null ? null : this.pictureAt(element);
    this.hidePicture();
    if (picture === null) return;
    const had = this.onElement(picture.element);
    if (had !== null) this.host.chosen(had.mark.id, true);
    else this.host.select(this.ofPicture(picture), true);
  }

  // ---- What is selected ----

  private readonly onPress = (event: Event): void => {
    this.acted = true;
    if (event.target === this.root) return;
    this.pressing = true;
    this.say(null);
  };

  private readonly onRelease = (): void => {
    this.pressing = false;
    this.readSoon(0);
  };

  private readonly onSelection = (): void => this.readSoon(LOOK_MS);

  private readonly onKey = (event: KeyboardEvent): void => {
    this.acted = true;
    if (this.asked === null || !this.host.quiet() || event.isComposing) return;
    if (event.key === "Escape") {
      if (this.selection !== null) this.say(null);
      else if (this.asked.chosen !== null) this.host.chosen(null, false);
      return;
    }
    // Ctrl+Alt+M (on a Mac Cmd+Option+M), as where people comment on documents already. By the key's place: Option writes another letter.
    if (this.asked.select && event.altKey && (event.ctrlKey || event.metaKey) && event.code === "KeyM") {
      event.preventDefault();
      const focused = this.doc.activeElement;
      const picture = this.read() === null && focused !== null ? this.pictureAt(focused) : null;
      this.host.select(picture !== null ? this.ofPicture(picture) : this.read(), true);
    }
  };

  private readSoon(ms: number): void {
    clearTimeout(this.selecting);
    if (!this.acted || this.asked?.select !== true) return;
    // While a button is held the selection grows: it is read when the person lets go.
    this.selecting = setTimeout(() => {
      if (this.pressing || !this.host.quiet() || this.selectedPicture !== null) return;
      this.say(this.read());
    }, ms);
  }

  /** What is selected, as the admin is told of it. */
  private read(): CommentSelection | null {
    const selected = this.win.getSelection();
    if (selected === null || selected.rangeCount === 0 || selected.isCollapsed) return null;
    const range = selected.getRangeAt(0);
    if (range.toString().trim() === "" || this.host.ignored(range.commonAncestorContainer)) return null;
    const around = range.commonAncestorContainer.nodeType === 1 ? (range.commonAncestorContainer as Element) : range.commonAncestorContainer.parentElement;
    if (around?.closest("input,textarea,[contenteditable]") != null) return null;
    this.selectedRange = range;
    const rects = lines([...range.getClientRects()]);
    const rect = rects.length > 0 ? unite(rects) : unite([range.getBoundingClientRect()]);
    const at = selectedIn(fieldTexts(this.doc.body, this.host.ignored), range);
    if (at === null) return { entry: null, locale: null, path: null, quote: null, before: "", after: "", rect };
    const { quote, before, after } = quoteOf(at.field, at.from, at.to);
    return { ...at.field.ref, quote, before, after, rect };
  }

  /** The same selection, where it is now. */
  private resay(): void {
    const before = this.selection;
    if (before === null) return;
    const rects = this.selectedPicture !== null ? [this.selectedPicture.getBoundingClientRect()] : this.selectedRange !== null ? lines([...this.selectedRange.getClientRects()]) : [];
    if (rects.length === 0) return this.say(null);
    this.say({ ...before, rect: unite(rects) });
  }

  private say(selection: CommentSelection | null): void {
    if (selection === null) this.selectedRange = this.selectedPicture = null;
    if (JSON.stringify(selection) === JSON.stringify(this.selection)) return;
    this.selection = selection;
    this.host.select(selection, false);
  }
}
