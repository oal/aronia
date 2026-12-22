// The core's problems at one place of the form: under a field, on a list item's card, or above an item's fields open over
// the full-screen preview. What they are about names the list's id in its aria-describedby.
import type { Warning } from "./session.js";

/** The problems, each as the core said it. Null when there are none. */
export function FieldProblems({ id, problems }: { id?: string | undefined; problems: readonly Warning[] }) {
  if (problems.length === 0) return null;
  return (
    <ul className="field-problems" id={id}>
      {problems.map((w, i) => (
        <li key={i} className="field-problem" data-code={w.code}>
          {w.message}
        </li>
      ))}
    </ul>
  );
}
