// Sites' favicons (docs/spec/13-admin.md#structure): loaded by the browser straight from each site's origin (the admin's
// CSP lists the sites' origins in img-src), tried as /favicon.ico, then /favicon.svg. What an origin gave, a favicon or
// nothing, is kept for the page's life, so the switcher, the chips and the cards look once between them.

/** Where an origin's favicon may be, in the order they are tried. */
export function faviconUrls(origin: string): string[] {
  return [`${origin}/favicon.ico`, `${origin}/favicon.svg`];
}

/** Loads an image off the page: true once it loaded, false when it didn't (missing, not an image, refused). */
export function loadImage(url: string): Promise<boolean> {
  return new Promise((resolve) => {
    const image = new Image();
    image.referrerPolicy = "no-referrer";
    image.onload = () => resolve(true);
    image.onerror = () => resolve(false);
    image.src = url;
  });
}

/** The page's favicons, by origin. */
export interface Favicons {
  /** Starts looking for an origin's favicon; only the first call per origin does anything. */
  want(origin: string): void;
  /** The origin's favicon once one loaded; null while looking, and for good when none did. */
  get(origin: string): string | null;
  /** Told whenever a favicon loads. */
  subscribe(listener: () => void): () => void;
}

/**
 * The page's favicons: `urlsOf` says where an origin's may be (a story or test gives its own, which fetch nothing), `load`
 * loads one.
 */
export function faviconsFor({ urlsOf = faviconUrls, load = loadImage }: { urlsOf?: (origin: string) => readonly string[]; load?: (url: string) => Promise<boolean> } = {}): Favicons {
  // An origin's favicon; null once none loaded; undefined while looking.
  const found = new Map<string, string | null | undefined>();
  const listeners = new Set<() => void>();
  const look = async (origin: string) => {
    for (const url of urlsOf(origin)) {
      if (await load(url).catch(() => false)) {
        found.set(origin, url);
        for (const listener of listeners) listener();
        return;
      }
    }
    found.set(origin, null);
  };
  return {
    want(origin) {
      if (found.has(origin)) return;
      found.set(origin, undefined);
      void look(origin);
    },
    get: (origin) => found.get(origin) ?? null,
    subscribe(listener) {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },
  };
}
