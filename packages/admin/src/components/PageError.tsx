import { ErrorComponent, Link, type ErrorComponentProps } from "@tanstack/react-router";
import { useDocumentTitle, useI18n } from "../i18n/i18n.js";
import { PageLoadError } from "../lazyPage.js";
import { Button } from "./ui.js";

/** A page whose script couldn't be loaded (an upgrade, or a host that doesn't answer), with a button that reloads. */
export function PageNotLoaded() {
  const { t } = useI18n();
  useDocumentTitle(t("pageError.title"));
  return (
    <section className="not-found" role="alert" data-testid="page-not-loaded">
      <h1>{t("pageError.title")}</h1>
      <p>{t("pageError.text")}</p>
      <div className="buttons">
        <Button variant="primary" onPress={() => window.location.reload()}>
          {t("pageError.reload")}
        </Button>
      </div>
      <p>
        <Link to="/" className="text-link">
          {t("notFound.home")}
        </Link>
      </p>
    </section>
  );
}

/** What takes a page's place when it fails: the router's own for anything but a script that didn't load. */
export function PageError(props: ErrorComponentProps) {
  return props.error instanceof PageLoadError ? <PageNotLoaded /> : <ErrorComponent {...props} />;
}
