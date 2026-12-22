import { Link } from "@tanstack/react-router";
import type { ReactNode } from "react";

type Target = { sys: { title: string | null; url: string | null } };

/** A link to an entry's page, with the entry's title unless it is given something else to show. */
export function EntryLink({ to, children = to?.sys.title, onClick }: { to: Target | null; children?: ReactNode; onClick?: () => void }) {
  if (to === null) return null; // a draft may not have its category yet
  return to.sys.url === null ? <a>{children}</a> : <Link to={to.sys.url} onClick={onClick}>{children}</Link>;
}
