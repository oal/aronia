// What an address's search says, as text. The router reads `?page=2` as a number and `?open=true` as a boolean, and writes
// the text "2" as `%222%22`. An extension's section gives and gets plain text instead: `?page=2` is "2", whoever wrote the address.

/** Reads a value as JSON only when it is written back the same: `1e5` and a number too long to hold stay text. The router's parser. */
export function parseExactly(text: string): unknown {
  const value: unknown = JSON.parse(text);
  if (JSON.stringify(value) !== text) throw new SyntaxError("Not written as JSON.stringify writes it.");
  return value;
}

/** The router's search as the text the address has. A key written several times is the list of its values, as JSON. */
export function searchAsText(search: object): Record<string, string> {
  return Object.fromEntries(Object.entries(search).flatMap(([key, value]: [string, unknown]) => (value === undefined ? [] : [[key, typeof value === "string" ? value : JSON.stringify(value)]])));
}

/** The opposite: text as the router takes it, so that "2" is written `2` in the address. */
export function searchFromText(search: Readonly<Record<string, string>> | undefined): Record<string, unknown> {
  return Object.fromEntries(Object.entries(search ?? {}).map(([key, text]) => [key, routerValue(text)]));
}

function routerValue(text: string): unknown {
  try {
    const value = parseExactly(text);
    // Text in quotes keeps them: the router would take them for its own.
    return typeof value === "string" ? text : value;
  } catch {
    return text;
  }
}
