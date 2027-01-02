// The picker of an asset field (docs/spec/13-admin.md#assets): the media library over the window, with its filters in a
// panel and Use picture in a bar, as the page behind it has them. The editor stays as it is behind the dialog, with its
// form, its page and its session: closing gives the person back the field they came from.
import { useCallback, useEffect, useMemo, useRef, useState, type KeyboardEvent, type RefObject } from "react";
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
import { useClosesOnBack } from "./leave.js";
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
  /** The field can't be written now: nothing can be used, and the bar says so. */
  readOnly?: boolean;
  /** Who took over editing, when that is why. */
  takenBy?: string | null;
  onPick: (asset: Picked) => void;
}

export function AssetPicker({ isOpen, onOpenChange, onPick, ...rest }: AssetPickerProps) {
  // Which opening of the picker an answer belongs to: one that comes after the picker closed (an upload, a draft added to
  // the changeset) uses nothing, in the field or in the picker opened again.
  const opening = useRef(0);
  useEffect(() => {
    if (!isOpen) opening.current++;
  }, [isOpen]);
  return (
    <ModalOverlay
      className="asset-picker-overlay"
      isOpen={isOpen}
      onOpenChange={(open) => {
        if (!open) opening.current++;
        onOpenChange(open);
      }}
    >
      <Modal className="asset-picker-modal">
        <Dialog className="asset-picker" data-testid="entry-picker">
          {({ close }) => (
            <PickerFrame
              {...rest}
              onClose={close}
              opening={opening}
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

function PickerFrame({ types, model, changeset, place, title, readOnly = false, takenBy = null, onPick, opening, onClose }: Omit<AssetPickerProps, "isOpen" | "onOpenChange"> & { opening: RefObject<number>; onClose: () => void }) {
  const { t } = useI18n();
  const [search, setSearch] = useState<AssetSearch>({});
  const [chosen, setChosen] = useState<AssetRow | null>(null);
  const [cleared, setCleared] = useState(0);
  const clearFilters = useCallback(() => setCleared((n) => n + 1), []);
  const [mine] = useState(() => opening.current);
  // What an answer that took its time asks about: the picker as it is then, not as it was when the wait began.
  const now = useRef({ chosen, readOnly });
  now.current = { chosen, readOnly };
  const pick = (asset: Picked) => {
    if (opening.current === mine && !now.current.readOnly) onPick(asset);
  };
  useClosesOnBack(onClose);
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
      setPlain: nothing,
      findText: nothing,
      lapsed: nothing,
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
        close: () => latest.current.close(),
        picked: () => {
          if (latest.current.covers) latest.current.close();
        },
        cleared,
        clearFilters,
      },
    }),
    [site, action, open, cleared, clearFilters],
  );
  // An asset that is only a shared draft is added to the changeset first (from its shared draft): a reference to it
  // publishes with the changeset only when the changeset holds it.
  const use = (asset: AssetRow | null) => {
    if (asset === null || readOnly || adding.pending !== null) return;
    const picked: Picked = { id: asset.id, type: asset.type, title: titleOf(asset), status: asset.status, url: asset.address ?? null };
    if (!sharedOnly(asset, changeset)) return pick(picked);
    void adding.add(asset.id).then((ok) => {
      if (ok) pick(picked);
    });
  };
  const uploaded = (asset: { id: string; type: string; title: string | null }) => pick({ ...asset, status: "unpublished", url: null });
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
              onChoose: setChosen,
              onTake: use,
              // One file uploaded alone is used once its asset is made, unless another was chosen meanwhile. Several stay listed, so a refusal among them stays in view.
              onUploaded: (asset, alone) => {
                if (alone && now.current.chosen === null) uploaded(asset);
              },
              blocked: readOnly || adding.pending !== null,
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
            {readOnly ? `${takenBy !== null ? `${t("lease.taken.title", { name: takenBy })}. ` : ""}${t("picker.cantUse")}` : chosen ? (titleOf(chosen) ?? t("entry.untitled")) : t("picker.nothingChosen")}
          </span>
        </div>
        <div className="bar-slot" ref={setAction} />
        <Button onPress={onClose}>{t("common.cancel")}</Button>
        <Button variant="primary" onPress={() => use(chosen)} isDisabled={chosen === null || readOnly || adding.pending !== null} data-testid="picker-use">
          {adding.pending !== null ? t("shared.adding") : onlyImages ? t("picker.usePicture") : t("picker.useFile")}
        </Button>
      </div>
    </ShellContext.Provider>
  );
}
