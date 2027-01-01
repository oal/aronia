// The page shown while an extension's section loads (ADR 0047): its title with the focus, and after a moment the sign
// that it loads. Kept out of SectionHost so the router can show it while SectionHost's own chunk loads too.
import { useEffect, useRef, useState, type ReactNode } from "react";
import { DocumentPage } from "../../components/DocumentPage.js";
import { Loading } from "../../components/Problem.js";
import { useI18n } from "../../i18n/i18n.js";

/** A script that is there sooner shows no sign that it loads, or the sign would only flash by. */
export const LOADING_SIGN_MS = 400;

/** Whether the focus is nowhere a person put it. */
function focusIsFree(): boolean {
  const active = document.activeElement;
  return active === null || active === document.body || active === document.getElementById("main");
}

/** The page's heading, ready to take the focus. */
function headingIn(page: HTMLElement | null): HTMLElement | null {
  const heading = page?.querySelector<HTMLElement>("h1") ?? null;
  if (heading !== null && !heading.hasAttribute("tabindex")) heading.setAttribute("tabindex", "-1");
  return heading;
}

/** The section's title while its script loads. The sign that it does comes under it after a moment, so nothing moves. */
export function SectionLoading({ title }: { title: string }): ReactNode {
  const { t } = useI18n();
  const page = useRef<HTMLDivElement | null>(null);
  const [signed, setSigned] = useState(false);
  useEffect(() => {
    if (focusIsFree()) headingIn(page.current)?.focus();
    const timer = setTimeout(() => setSigned(true), LOADING_SIGN_MS);
    return () => clearTimeout(timer);
  }, []);
  return (
    <div ref={page} data-testid="section-loading">
      <DocumentPage title={title}>{signed ? <Loading label={t("common.loading")} /> : null}</DocumentPage>
    </div>
  );
}
