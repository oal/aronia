// Where the overlay's own nodes stand in the page. They are placed by `left` and `top`, which count from whatever the browser
// takes as their origin: the document, or a `body` the site positions, with its margin, and in the site's own `zoom` or
// `scale`. So a layer is asked where it is itself, and what is measured in the window is put at the same place.

/** How wide a layer is, in its own pixels: what its scale is read from. It has no height, and takes no pointer. */
export const LAYER_WIDTH = 100;

/** Writes places and lengths in the window as a layer's own. */
export interface Placing {
  left: (x: number) => string;
  top: (y: number) => string;
  size: (length: number) => string;
  /** How large one of the layer's pixels is drawn. */
  scale: number;
}

/** The layer's place now. Measured once for what is drawn in one go: after each write the browser would lay the page out again. */
export function placingOn(layer: HTMLElement, win: Window): Placing {
  const box = layer.getBoundingClientRect();
  // Not laid out: the document's own.
  const [x, y, scale] = box.width > 0 ? [box.left, box.top, box.width / LAYER_WIDTH] : [-win.scrollX, -win.scrollY, 1];
  return { left: (at) => `${(at - x) / scale}px`, top: (at) => `${(at - y) / scale}px`, size: (length) => `${length / scale}px`, scale };
}
