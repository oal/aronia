// The picker of an asset field (docs/spec/13-admin.md#assets): the media library over the window, with its filters in a
// panel and Use picture in a bar, as the page behind it has them. The editor stays as it is behind the dialog, with its
// form, its page and its session: closing gives the person back the field they came from.
import { useEffect, useMemo, useRef, useState, type KeyboardEvent } from "react";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import { NO_SLOTS, PANEL_BESIDE, ShellContext, type ShellControls } from "../components/frame.js";
import { ProblemNotice } from "../components/Problem.js";
import { useAddToChangeset, sharedOnly } from "../components/sharedDraft.js";
import { Button } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import type { CreationPlace } from "../model/create.js";
import type { FormModel } from "../model/form.js";
import { AssetList, titleOf, type AssetRow } from "../pages/assets/AssetLibrary.js";
import type { AssetSearch } from "../pages/assets/search.js";
import type { Picked } from "./Picker.js";
import { useMediaQuery } from "./preview/layout.js";

export interface AssetPickerProps {
  isOpen: boolean;
  onOpenChange: (open: boolean) => void;
  /** The asset types the field allows (type keys). */
  types: readonly string[];
  model: FormModel;
  changeset: string | null;
  /** The form, for the site and locale of what is uploaded. */
  place: CreationPlace;
  title: string;
  onPick: (asset: Picked) => void;
}

export function AssetPicker({ isOpen, onOpenChange, onPick, ...rest }: AssetPickerProps) {
  return (
    <ModalOverlay className="asset-picker-overlay" isOpen={isOpen} onOpenChange={onOpenChange}>
      <Modal className="asset-picker-modal">
        <Dialog className="asset-picker" data-testid="entry-picker">
          {({ close }) => (
            <PickerFrame
              {...rest}
              onClose={close}
              onPick={(asset) => {
                close();
                onPick(asset);
              }}
            />
          )}
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}

const nothing = () => {};

function PickerFrame({ types, model, changeset, place, title, onPick, onClose }: Omit<AssetPickerProps, "isOpen" | "onOpenChange"> & { onClose: () => void }) {
  const { t } = useI18n();
  const [search, setSearch] = useState<AssetSearch>({});
  const [chosen, setChosen] = useState<AssetRow | null>(null);
  const adding = useAddToChangeset(changeset);
  const beside = useMediaQuery(PANEL_BESIDE);
  const [over, setOver] = useState(false);
  const open = beside || over;
  const covers = open && !beside;
  const [site, setSite] = useState<HTMLElement | null>(null);
  const [action, setAction] = useState<HTMLElement | null>(null);
  const stage = useRef<HTMLDivElement>(null);
  // Beside the pictures the search is ready to type in; over them it waits for Filters, and no keyboard hides them.
  const first = useRef(true);
  useEffect(() => {
    if (site === null || !first.current) return;
    first.current = false;
    if (beside) site.querySelector<HTMLElement>('input[type="search"]')?.focus();
  }, [site, beside]);
  const close = () => {
    setOver(false);
    requestAnimationFrame(() => stage.current?.focus());
  };
  const latest = useRef({ covers, close });
  latest.current = { covers, close };
  // The library draws into the picker's own panel and bar, not the frame's behind it.
  const controls = useMemo(
    (): ShellControls => ({
      barSize: "wide",
      setStaged: nothing,
      setStagedTitle: nothing,
      setCrumbs: nothing,
      slots: { ...NO_SLOTS, site, action },
      panel: {
        shown: open ? "site" : null,
        lend: nothing,
        taken: true,
        take: nothing,
        show: (_tab, target) => {
          setOver(true);
          requestAnimationFrame(() => document.getElementById(target ?? "")?.focus());
        },
        picked: () => {
          if (latest.current.covers) latest.current.close();
        },
      },
    }),
    [site, action, open],
  );
  // An asset that is only a shared draft is added to the changeset first (from its shared draft): a reference to it
  // publishes with the changeset only when the changeset holds it.
  const use = () => {
    if (chosen === null) return;
    const picked: Picked = { id: chosen.id, type: chosen.type, title: titleOf(chosen), status: chosen.status, url: chosen.address ?? null };
    if (!sharedOnly(chosen, changeset)) return onPick(picked);
    void adding.add(chosen.id).then((ok) => {
      if (ok) onPick(picked);
    });
  };
  const uploaded = (asset: { id: string; type: string; title: string | null }) => onPick({ ...asset, status: "unpublished", url: null });
  const onlyImages = types.every((key) => model.types.get(key)?.assetKind === "image");
  const onKeyDown = (event: KeyboardEvent) => {
    if (event.key !== "Escape" || !covers) return;
    event.preventDefault();
    event.stopPropagation();
    close();
  };
  return (
    <ShellContext.Provider value={controls}>
      <div className="asset-picker-body" onKeyDown={onKeyDown}>
        <aside className="side-panel" aria-label={t("changesets.filters")} hidden={!open}>
          <div className="side-panel-body" ref={setSite} />
        </aside>
        {covers ? <div className="panel-scrim" aria-hidden="true" onClick={close} /> : null}
        <div ref={stage} className="asset-picker-stage" tabIndex={-1} inert={covers}>
          {adding.error ? <ProblemNotice error={adding.error.error} /> : null}
          <AssetList
            model={model}
            types={types}
            search={search}
            onSearch={setSearch}
            place={place}
            changeset={changeset}
            choice={{
              chosen: chosen?.id ?? null,
              onChoose: (asset) => setChosen((now) => (now?.id === asset.id ? null : asset)),
              // One file uploaded alone is used once its asset is made; several stay listed, so a refusal among them stays in view.
              onUploaded: (asset, alone) => {
                if (alone) uploaded(asset);
              },
              onUse: uploaded,
            }}
          />
        </div>
      </div>
      <div className="bar asset-picker-bar">
        <div className="asset-picker-for">
          <Heading slot="title" className="crumb-current">
            {title}
          </Heading>
          <span className="asset-picker-chosen" role="status" data-testid="picker-chosen">
            {chosen ? (titleOf(chosen) ?? t("entry.untitled")) : t("picker.nothingChosen")}
          </span>
        </div>
        <div className="bar-slot" ref={setAction} />
        <Button onPress={onClose}>{t("common.cancel")}</Button>
        <Button variant="primary" onPress={use} isDisabled={chosen === null || adding.pending !== null} data-testid="picker-use">
          {adding.pending !== null ? t("shared.adding") : onlyImages ? t("picker.usePicture") : t("picker.useFile")}
        </Button>
      </div>
    </ShellContext.Provider>
  );
}
