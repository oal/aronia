// Reads a server-sent event stream (the WHATWG format), for the assistant's turns and the live stream.

/** Called for each complete event, with the last id the stream gave (null before the first). */
export type EmitEvent = (name: string, data: string, id: string | null) => void;

/**
 * Splits a server-sent event stream into events as its bytes arrive (`event:`, `data:` and `id:` lines, a blank line ending
 * each). Feed it text; it calls `emit` for each complete event.
 */
export function eventSplitter(emit: EmitEvent): { push(text: string): void; end(): void } {
  let buffer = "";
  let name: string | null = null;
  let data: string[] = [];
  let id: string | null = null;
  const line = (text: string) => {
    if (text === "") {
      if (data.length > 0) emit(name ?? "message", data.join("\n"), id);
      name = null;
      data = [];
      return;
    }
    if (text.startsWith(":")) return;
    const colon = text.indexOf(":");
    const field = colon < 0 ? text : text.slice(0, colon);
    let value = colon < 0 ? "" : text.slice(colon + 1);
    if (value.startsWith(" ")) value = value.slice(1);
    if (field === "event") name = value;
    else if (field === "data") data.push(value);
    else if (field === "id") id = value;
  };
  const drain = (final: boolean) => {
    let at: number;
    while ((at = buffer.search(/\r\n|\r|\n/)) >= 0) {
      // A carriage return that ends the chunk may be the first half of a CRLF: held until the next chunk says.
      if (!final && buffer[at] === "\r" && at === buffer.length - 1) return;
      const end = buffer[at] === "\r" && buffer[at + 1] === "\n" ? at + 2 : at + 1;
      line(buffer.slice(0, at));
      buffer = buffer.slice(end);
    }
  };
  return {
    push(text) {
      buffer += text;
      drain(false);
    },
    end() {
      drain(true);
      if (buffer.length > 0) line(buffer);
      buffer = "";
      line("");
    },
  };
}

/** Reads a response's events until it ends. `onBytes` hears of everything that arrives, comments too. */
export async function readEvents(response: Response, emit: EmitEvent, onBytes?: () => void): Promise<void> {
  const splitter = eventSplitter(emit);
  if (response.body === null) {
    splitter.push(await response.text());
    splitter.end();
    return;
  }
  const reader = response.body.getReader();
  const decoder = new TextDecoder();
  try {
    for (;;) {
      const { done, value } = await reader.read();
      if (done) break;
      onBytes?.();
      splitter.push(decoder.decode(value, { stream: true }));
    }
    splitter.push(decoder.decode());
    splitter.end();
  } finally {
    reader.releaseLock();
  }
}
