# Rich text is ProseMirror-shaped JSON under a schema Aronia owns

Rich text is stored and returned as ProseMirror-structured JSON (`type`, `content`, `text`, `marks`, `attrs`), using
the standard ProseMirror and TipTap node and mark names, plus Aronia's own `component` node for embedded components.
Aronia owns the schema: a published, versioned list of allowed nodes, marks and attributes. Every save is validated
against it, and unknown nodes, marks and attributes are rejected. There is no raw HTML node, and internal links are
references in the reference index. Frameworks render it node by node with typed component maps in pure JS, with no
DOM or jsdom. HTML, plain-text and Markdown converters are provided.

This replaces the first version of this ADR, which proposed a JSON shape of our own. A review pointed out
that inventing a shape creates converter work for every editor with nothing gained in return. The trouble with
storing TipTap JSON comes from the rendering stack (DOMPurify pulling jsdom into server bundles, untyped embeds), not
from the shape. Storing raw HTML that is sanitized only in the browser needs a large markup-safety layer in every
client.

## Considered options

- **TipTap's export format as the contract:** zero converter work, but TipTap's extensions would then decide our
  stored format.
- **Our own JSON shape:** full control, but a converter for every editor, including TipTap.
- **Markdown or MDX:** agent-friendly, weak for marks, tables and embedded components. Supported as an input and
  output format only.

## Consequences

- TipTap and other ProseMirror editors work with no converter. Lexical would need one.
- The allowed-node list is a public contract with its own version (`attrs.schemaVersion`).
- Sanitizing happens on save, so renderers only escape.
