// Conflict markers on a field (docs/spec/13-admin.md#saving): a publish changed a field this draft changes too, to
// something else, or a changeset did whose edits of the entry were moved into the shared draft. The field shows the value both started from (the base version's), what is published now (theirs)
// and this draft's (yours), and is resolved per field with drafts.resolveConflicts: keep yours, or take the published
// value. Editing the field first and then keeping yours is how a third value is chosen.
import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { useApp } from "../app.js";
import { ProblemNotice } from "../components/Problem.js";
import { Button, Notice, RelativeTime } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import { actorName } from "../model/review.js";
import type { FieldDef } from "../model/form.js";
import { useForm } from "./context.js";
import { ConflictReferences, ValuePreview } from "./fields.js";
import type { Marker } from "./session.js";

export function MarkerBox({ marker, field, label }: { marker: Marker; field: FieldDef; label: string }) {
  const { t } = useI18n();
  const { api } = useApp();
  const ctx = useForm();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(null);
  const base = useQuery({
    queryKey: ["version", ctx.session.target.entry, marker.base],
    enabled: marker.base !== null,
    queryFn: () => api.call("entries.getVersion", { entry: ctx.session.target.entry, version: marker.base! }),
    staleTime: Number.POSITIVE_INFINITY,
  });
  const fromChangeset = marker.changeset !== null;
  // Who published the other text.
  const other = useQuery({
    queryKey: ["version", ctx.session.target.entry, marker.published],
    enabled: marker.published !== null && !fromChangeset,
    retry: false,
    queryFn: () => api.call("entries.getVersion", { entry: ctx.session.target.entry, version: marker.published! }),
    staleTime: Number.POSITIVE_INFINITY,
  });
  const resolve = (take: "mine" | "theirs") => {
    setBusy(true);
    setError(null);
    ctx
      .resolveMarker(marker.field, take)
      .then(() => ctx.announce(take === "mine" ? t("marker.keptAnnounce", { label }) : t(fromChangeset ? "marker.changesetTookAnnounce" : "marker.tookAnnounce", { label })))
      .catch((err: unknown) => setError(err))
      .finally(() => setBusy(false));
  };
  const keep = ctx.readOnly ? null : (
    <Button size="sm" isDisabled={busy} onPress={() => resolve("mine")}>
      {t("marker.keepMine")}
    </Button>
  );
  const take = ctx.readOnly ? null : (
    <Button size="sm" isDisabled={busy} onPress={() => resolve("theirs")}>
      {t(fromChangeset ? "marker.changesetTake" : "marker.takeTheirs")}
    </Button>
  );
  return (
    <div className="conflict marker" role="group" aria-label={t(fromChangeset ? "marker.changesetLabel" : "marker.label", { label })} data-testid="field-marker" data-field={marker.field}>
      <p className="conflict-q">
        <strong className="conflict-title">{other.data ? t("marker.publishedBy", { name: actorName(other.data.version.actor, { t }) }) : t(fromChangeset ? "marker.changesetTitle" : "marker.title")}</strong>
        {marker.at ? (
          <>
            {" "}
            <span className="muted">
              (<RelativeTime value={marker.at} />)
            </span>
          </>
        ) : null}{" "}
        <span className="marker-text">{t("marker.text")}</span>
      </p>
      <ConflictReferences ctx={ctx} values={[ctx.valueAt(field.key) ?? marker.mine, marker.theirs, base.data?.fields[marker.field]]}>
        <div className="conflict-sides marker-sides">
          <div className="conflict-side">
            <span className={`conflict-label${ctx.changeset ? " conflict-label-cs" : ""}`}>{t("marker.mine")}</span>
            <div className="conflict-value">
              <ValuePreview field={field} value={ctx.valueAt(field.key) ?? marker.mine} />
            </div>
            {keep}
          </div>
          <div className="conflict-side">
            <span className="conflict-label">{t(fromChangeset ? "marker.changesetTheirs" : "marker.theirs")}</span>
            <div className="conflict-value">
              <ValuePreview field={field} value={marker.theirs} />
            </div>
            {take}
          </div>
          {marker.base !== null ? (
            <div className="conflict-side conflict-side-base">
              <span className="conflict-label">{t("marker.base")}</span>
              <div className="conflict-value">
                {base.data ? <ValuePreview field={field} value={base.data.fields[marker.field]} /> : base.isError ? <span className="muted">{t("marker.baseGone")}</span> : <span className="muted">…</span>}
              </div>
            </div>
          ) : null}
        </div>
      </ConflictReferences>
      {error ? <ProblemNotice error={error} /> : null}
    </div>
  );
}

/** Above the form while the draft has markers: how many, and that publishing waits for them. */
export function MarkersNotice({ markers }: { markers: readonly Marker[] }) {
  const { t } = useI18n();
  // A field with two is one to decide: they are shown in turn.
  const count = new Set(markers.map((m) => `${m.locale ?? ""}:${m.field}`)).size;
  if (count === 0) return null;
  return (
    <Notice tone="warning" testId="markers-notice" title={t(markers.some((m) => m.changeset !== null) ? "marker.summaryBoth" : "marker.summary", { count })}>
      <p>{t("marker.summaryText")}</p>
    </Notice>
  );
}
