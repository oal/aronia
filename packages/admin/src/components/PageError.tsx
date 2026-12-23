import { ErrorComponent, type ErrorComponentProps } from "@tanstack/react-router";
import { useI18n } from "../i18n/i18n.js";
import { PageLoadError } from "../lazyPage.js";
import { Button, Notice } from "./ui.js";

/** A page whose script couldn't be loaded (an upgrade, or a host that doesn't answer), with a button that reloads. */
export function PageNotLoaded() {
  const { t } = useI18n();
  return (
    <Notice tone="danger" role="alert" testId="page-not-loaded" title={t("pageError.title")}>
      <p>{t("pageError.text")}</p>
      <div className="buttons">
        <Button variant="primary" onPress={() => window.location.reload()}>
          {t("pageError.reload")}
        </Button>
      </div>
    </Notice>
  );
}

/** What takes a page's place when it fails: the router's own for anything but a script that didn't load. */
export function PageError(props: ErrorComponentProps) {
  return props.error instanceof PageLoadError ? <PageNotLoaded /> : <ErrorComponent {...props} />;
}
