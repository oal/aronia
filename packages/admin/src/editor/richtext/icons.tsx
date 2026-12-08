// The rich-text toolbar's icons: small stroke drawings in inline SVG like the admin's own (components/icons.tsx), kept
// in the editor's chunk. Attributes only, never `style`.

const PATHS = {
  bold: <path d="M7 5h6a3.5 3.5 0 0 1 0 7H7zM7 12h7a3.5 3.5 0 0 1 0 7H7z" />,
  italic: <path d="M10 5h8M6 19h8M14 5l-4 14" />,
  underline: <path d="M7 4.5V11a5 5 0 0 0 10 0V4.5M5.5 20h13" />,
  strike: <path d="M5 12h14M16.5 7.5c-.6-1.8-2.4-3-4.5-3-2.5 0-4.5 1.5-4.5 3.5 0 1.3.8 2.3 2 3M7.5 16.5c.6 1.8 2.4 3 4.5 3 2.5 0 4.5-1.5 4.5-3.5 0-.7-.2-1.3-.6-1.8" />,
  code: <path d="m9 7-5 5 5 5M15 7l5 5-5 5" />,
  subscript: <path d="m4 6 8 9M12 6l-8 9M16 15.5a1.8 1.8 0 1 1 3.4.9L16 20h4" />,
  superscript: <path d="m4 9 8 9M12 9l-8 9M16 6.5a1.8 1.8 0 1 1 3.4.9L16 11h4" />,
  link: (
    <>
      <path d="M10 14a4 4 0 0 0 5.7 0l3-3a4 4 0 0 0-5.7-5.7l-1 1" />
      <path d="M14 10a4 4 0 0 0-5.7 0l-3 3a4 4 0 0 0 5.7 5.7l1-1" />
    </>
  ),
  bulletList: <path d="M9.5 6.5h10M9.5 12h10M9.5 17.5h10M5 6.5h.01M5 12h.01M5 17.5h.01" />,
  orderedList: <path d="M10 6.5h10M10 12h10M10 17.5h10M4.5 5l1.5-1v5M4 14.2a1.4 1.4 0 1 1 2.4 1L4 18.5h3" />,
  blockquote: <path d="M5 7h5v5H7.5L6 16M14 7h5v5h-2.5L15 16" />,
  codeBlock: (
    <>
      <rect x="3.5" y="4.5" width="17" height="15" rx="2" />
      <path d="m9.5 9.5-2.5 2.5 2.5 2.5M14.5 9.5l2.5 2.5-2.5 2.5" />
    </>
  ),
  undo: <path d="M9 7 4.5 11.5 9 16M5 11.5h9.5a5 5 0 0 1 0 10H12" />,
  redo: <path d="m15 7 4.5 4.5L15 16M19 11.5H9.5a5 5 0 0 0 0 10H12" />,
  insert: <path d="M12 5v14M5 12h14" />,
  table: (
    <>
      <rect x="3.5" y="5" width="17" height="14" rx="1.5" />
      <path d="M3.5 10h17M3.5 14.5h17M9.5 10v9M15 10v9" />
    </>
  ),
  chevronDown: <path d="m6.5 9.5 5.5 5.5 5.5-5.5" />,
  grip: <path d="M9 6h.01M15 6h.01M9 12h.01M15 12h.01M9 18h.01M15 18h.01" />,
  open: <path d="M14 4.5h5.5V10M19.5 4.5 11 13M17 14v4.5a1 1 0 0 1-1 1H6a1 1 0 0 1-1-1v-10a1 1 0 0 1 1-1h4.5" />,
  unlink: <path d="M10 14a4 4 0 0 0 5.7 0l3-3a4 4 0 0 0-5.7-5.7l-1 1M14 10a4 4 0 0 0-5.7 0l-3 3a4 4 0 0 0 5.7 5.7l1-1M4 4l16 16" />,
} as const;

export type RichIconName = keyof typeof PATHS;

export function RichIcon({ name }: { name: RichIconName }) {
  return (
    <svg className="icon" viewBox="0 0 24 24" width="18" height="18" fill="none" stroke="currentColor" strokeWidth="1.75" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true" focusable="false">
      {PATHS[name]}
    </svg>
  );
}
