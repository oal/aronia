// The working-in switch (docs/spec/13-admin.md#where-edits-go): in the bar, the person picks where this tab's edits
// go: the shared draft, or an open changeset they can write to (or a new one, with a title and description). The
// choice is kept per tab (useWorkingIn) and in the editor's address (`?changeset=`); while it is on, the frame says so
// (the switch filled in the changeset colour, the bar's edge), and an alert when it stops taking edits.
// A finished changeset isn't taken up again when the admin starts or follows an address: a notice says the tab left it.
// It holds no rule: whether a changeset takes a write is the core's answer to the write.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Link, useNavigate } from "@tanstack/react-router";
import { useCallback, useId, useState } from "react";
import { Button as AriaButton, Dialog, Heading, Menu, MenuItem, MenuSection, MenuTrigger, Modal, ModalOverlay, Popover, Separator, type Selection } from "react-aria-components";
import { mayRun, useAccess, useApp, useWorkingIn, type ChangesetRecord } from "../app.js";
import { useI18n } from "../i18n/i18n.js";
import { useLivePoll } from "../live/poll.js";
import { whereIs } from "../model/onlyIn.js";
import { actorName, changesetTitle, returnedOf, takesEntry, wasSent } from "../model/review.js";
import { Icon } from "./icons.js";
import { ProblemNotice } from "./Problem.js";
import { Button, TextAreaField, TextInputField } from "./ui.js";

const SHARED = "shared";
const NEW = "new";
const OPEN = "open-changeset";

/** The open changesets the switch offers (newest first, as the host lists them). */
function useOpenChangesets(enabled: boolean) {
  const { api } = useApp();
  return useQuery({ queryKey: ["changesets", "working-in"], queryFn: () => api.call("changesets.list", { state: "open", limit: 50 }), enabled, staleTime: 30_000 });
}

/** How often the switch reads the changeset again (someone may abandon, publish or send it to review meanwhile). */
const CHANGESET_REFRESH_MS = 30_000;

/** The changeset the tab works in, read for its title and state: again every 30 seconds and whenever the tab comes back into view. */
export function useWorkingChangeset() {
  const { api } = useApp();
  const { changeset } = useWorkingIn();
  const refetchInterval = useLivePoll(CHANGESET_REFRESH_MS);
  return useQuery({
    queryKey: ["changeset", changeset, "get"],
    queryFn: ({ signal }) => api.call("changesets.get", { changeset: changeset! }, { signal }),
    enabled: changeset !== null,
    staleTime: CHANGESET_REFRESH_MS,
    refetchInterval,
    refetchIntervalInBackground: false,
    refetchOnWindowFocus: "always",
  });
}

/** Reads a changeset as it is now, for what is about to be written: an answer from before may be from before it was sent. */
export function useReadChangeset(): (id: string) => Promise<ChangesetRecord> {
  const { api } = useApp();
  const queries = useQueryClient();
  return useCallback(
    async (id: string) => {
      const now = await api.call("changesets.get", { changeset: id });
      queries.setQueryData(["changeset", id, "get"], now);
      return now;
    },
    [api, queries],
  );
}

/**
 * Where a write goes, asked right before it with the changeset it would go to and the entry it changes (null: a new one). A
 * changeset that was sent for approval gets no more entries unasked: what it doesn't change already goes to the shared
 * draft. Fails where the changeset can't be read, and then nothing is written.
 */
export function useLayerFor(): (changeset: string | null, entry: string | null) => Promise<string | null> {
  const read = useReadChangeset();
  const { chosen } = useWorkingIn();
  return useCallback(async (changeset, entry) => (changeset === null || takesEntry(await read(changeset), entry, chosen.current) ? changeset : null), [read, chosen]);
}

/** The same by what was read last, for words about it. */
export function useLayerShown(): (changeset: string | null, entry: string | null) => string | null {
  const { changeset: working, chosen } = useWorkingIn();
  const { data } = useWorkingChangeset();
  return useCallback(
    (changeset, entry) => (changeset !== null && changeset === working && data && !takesEntry(data, entry, chosen.current) ? null : changeset),
    [working, chosen, data],
  );
}

/** Where a new entry goes, and the changeset it becomes part of though that was sent, which the person agrees to first. */
export interface NewLayer {
  changeset: string | null;
  joins: ChangesetRecord | null;
}

/**
 * Where an entry made now goes. `beside`: the page it goes under, or the one it is a copy of. In a changeset that was sent it
 * is made in the shared draft, unless `beside` exists only in the changeset. `within`: the open entry it is made for, in a
 * reference of it, and goes with.
 */
export function useNewLayer(): (changeset: string | null, beside: string | null, within?: string | null) => Promise<NewLayer> {
  const { api } = useApp();
  const read = useReadChangeset();
  const { chosen } = useWorkingIn();
  return useCallback(
    async (changeset, beside, within = null) => {
      if (changeset === null) return { changeset, joins: null };
      const now = await read(changeset);
      if (!wasSent(now)) return { changeset, joins: null };
      const onlyThere = async (entry: string) => {
        const there = now.entries.find((e) => e.id === entry);
        if (there === undefined || there.created) return there !== undefined;
        // Moved there as approval was asked for, it isn't marked as made there.
        const outside = await api.call("entries.get", { entry, changeset: null });
        return (await whereIs(api, { entry, locale: outside.locale, changeset: null }, outside)) !== null;
      };
      return (beside !== null && (await onlyThere(beside))) || (within !== null && takesEntry(now, within, chosen.current)) ? { changeset, joins: now } : { changeset: null, joins: null };
    },
    [api, read, chosen],
  );
}

/** Whether a changeset in this state still takes edits (the core decides; this is what the switch says about it). */
export const WRITABLE: readonly string[] = ["open", "in_review", "approved"];

/**
 * Where this tab's edits go, in words: the layer's name, whether it is an agent's changeset, whether it still takes
 * edits, and the sentence the switch's description (and the closed alert) says.
 */
export function useWorkingState() {
  const i18n = useI18n();
  const { t } = i18n;
  const { changeset, closed, checking } = useWorkingIn();
  const current = useWorkingChangeset();
  if (changeset === null) return { changeset, title: t("working.shared"), agent: false, writable: true, state: null, description: t("working.sharedDetail") };
  // While the changeset is read before it is taken up (restored, or from an address), its state isn't known yet: a
  // finished one is left for the shared draft without ever being shown as closed.
  const known = checking ? undefined : current.data;
  const title = known ? changesetTitle(known, i18n) : t("working.aChangeset");
  const state = known?.state ?? null;
  const writable = checking || (closed !== changeset && (state === null || WRITABLE.includes(state)));
  const closedWords = state && STATE_KEYS[state] ? t("working.closedState", { state: t(STATE_KEYS[state]).toLocaleLowerCase(i18n.lang) }) : t("working.closedNow");
  const description = writable ? `${t("working.banner")} ${title}.` : `${title} ${closedWords} ${t("working.closedText")}`;
  return { changeset, title, agent: known?.kind === "agent", writable, state, description, closedWords };
}

/**
 * The working-in switch, the changeset frame's handle (docs/spec/13-admin.md#where-edits-go): "Edits go to {layer}",
 * filled in the changeset colour while the tab works in a changeset (neutral in the shared draft; amber once the
 * changeset no longer takes edits). Its description says plainly where edits go. The menu picks the shared draft, an
 * open changeset (agents' with their spark) or a new one, and opens the current changeset's page.
 */
export function WorkingInSwitch({ defaultOpen = false }: { defaultOpen?: boolean }) {
  const i18n = useI18n();
  const { t } = i18n;
  const access = useAccess();
  const navigate = useNavigate();
  const { setChangeset } = useWorkingIn();
  const [open, setOpen] = useState(defaultOpen);
  const [creating, setCreating] = useState(false);
  const working = useWorkingState();
  const descriptionId = useId();
  const { changeset } = working;
  // Someone who may not write or list changesets still sees where the tab is (a link into a changeset brought them
  // there): the switch reduced to its name, its description and the way back to the shared draft.
  const full = mayRun(access.data, "entries.update") && mayRun(access.data, "changesets.list");
  const list = useOpenChangesets(open && full);
  if (!full && changeset === null) return null;
  const items = full ? (list.data?.items ?? []).filter((c) => c.id !== changeset) : [];
  return (
    <>
      <MenuTrigger isOpen={open} onOpenChange={setOpen}>
        <AriaButton
          className="working-button"
          data-tip="request"
          data-testid="working-in"
          data-layer={changeset ? "changeset" : "shared"}
          data-changeset={changeset ?? undefined}
          data-closed={working.writable ? undefined : "true"}
          data-reduced={full ? undefined : "true"}
          aria-describedby={descriptionId}
        >
          {working.agent ? <Icon name="spark" className="working-spark" /> : working.writable ? null : <Icon name="alert" />}
          <span className="working-label">
            <span className="working-goes">{t(working.state === "in_review" ? "working.withEditor" : working.state === "approved" ? "working.approved" : "working.goesTo")}</span> <span className="working-name">{working.title}</span>
          </span>
          <Icon name="chevronDown" className="working-chevron" />
        </AriaButton>
        <Popover className="popover menu-popover working-popover" placement="top end" offset={8}>
          <Menu
            className="menu"
            aria-label={t("working.label")}
            onAction={(key) => {
              if (key === NEW) setCreating(true);
              else if (key === OPEN && changeset) void navigate({ to: "/changesets/$id", params: { id: changeset } });
            }}
          >
            <MenuSection
              className="menu-section"
              selectionMode="single"
              selectedKeys={[changeset ?? SHARED]}
              onSelectionChange={(keys: Selection) => {
                if (keys === "all") return;
                const [key] = [...keys];
                if (key === undefined) return;
                // Asked about before and in this list, it was sent back.
                void setChangeset(key === SHARED ? null : String(key), items.find((c) => c.id === key)?.reviewRequestedAt ?? null);
              }}
            >
              <MenuItem id={SHARED} className="menu-item" textValue={t("working.shared")}>
                {({ isSelected }) => (
                  <>
                    <Icon name={isSelected ? "check" : "pencil"} />
                    <span className="menu-item-text">
                      <span>{t("working.shared")}</span>
                      <span className="menu-item-detail">{t("working.sharedDetail")}</span>
                    </span>
                  </>
                )}
              </MenuItem>
              {full && changeset !== null ? (
                <MenuItem key={changeset} id={changeset} className="menu-item" textValue={working.title}>
                  <Icon name="check" />
                  <span className="menu-item-text">
                    <span className="menu-item-changeset">
                      {working.agent ? <Icon name="spark" className="agent-spark" /> : null}
                      {working.title}
                    </span>
                  </span>
                </MenuItem>
              ) : null}
              {items.map((c) => {
                const title = changesetTitle(c, i18n);
                return (
                  <MenuItem key={c.id} id={c.id} className="menu-item" textValue={title}>
                    <Icon name={c.kind === "agent" ? "spark" : "changesets"} className={c.kind === "agent" ? "agent-spark" : undefined} />
                    <span className="menu-item-text">
                      <span>{title}</span>
                      <span className="menu-item-detail">{actorName(c.owner, i18n)}</span>
                    </span>
                  </MenuItem>
                );
              })}
            </MenuSection>
            {full && (changeset !== null || mayRun(access.data, "changesets.create")) ? (
              <>
                <Separator className="menu-separator" />
                <MenuSection className="menu-section">
                  {changeset !== null ? (
                    <MenuItem id={OPEN} className="menu-item" textValue={t("working.openChangeset", { title: working.title })}>
                      <Icon name="changesets" />
                      {t("working.openChangeset", { title: working.title })}
                    </MenuItem>
                  ) : null}
                  {mayRun(access.data, "changesets.create") ? (
                    <MenuItem id={NEW} className="menu-item" textValue={t("working.new")}>
                      <Icon name="plus" />
                      {t("working.new")}
                    </MenuItem>
                  ) : null}
                </MenuSection>
              </>
            ) : null}
          </Menu>
        </Popover>
      </MenuTrigger>
      <span id={descriptionId} hidden>
        {working.description}
      </span>
      <NewChangesetDialog
        isOpen={creating}
        onOpenChange={setCreating}
        onCreated={(id) => {
          void setChangeset(id);
        }}
      />
    </>
  );
}

/** Creates a changeset (a title and a description) and works in it. */
export function NewChangesetDialog({ isOpen, onOpenChange, onCreated }: { isOpen: boolean; onOpenChange: (open: boolean) => void; onCreated: (id: string) => void }) {
  const { t } = useI18n();
  const { api } = useApp();
  const client = useQueryClient();
  const [title, setTitle] = useState("");
  const [description, setDescription] = useState("");
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  return (
    <ModalOverlay className="modal-overlay" isOpen={isOpen} onOpenChange={onOpenChange} isDismissable>
      <Modal className="modal">
        <Dialog className="dialog" data-testid="new-changeset">
          {({ close }) => (
            <form
              onSubmit={(e) => {
                e.preventDefault();
                if (title.trim().length === 0) return;
                setBusy(true);
                setError(null);
                void api
                  .call("changesets.create", { title: title.trim(), ...(description.trim() ? { description: description.trim() } : {}) })
                  .then(async (created) => {
                    await client.invalidateQueries({ queryKey: ["changesets"] });
                    setTitle("");
                    setDescription("");
                    close();
                    onCreated(created.id);
                  })
                  .catch((err: unknown) => setError(err))
                  .finally(() => setBusy(false));
              }}
            >
              <Heading slot="title" className="dialog-title">
                {t("working.newTitle")}
              </Heading>
              <div className="dialog-body">
                <p>{t("working.newText")}</p>
                <TextInputField autoFocus label={t("working.newName")} value={title} onChange={setTitle} maxLength={200} />
                <TextAreaField label={t("working.newDescription")} value={description} onChange={setDescription} maxLength={2000} />
                {error ? <ProblemNotice error={error} /> : null}
              </div>
              <div className="dialog-actions">
                <Button onPress={close}>{t("common.cancel")}</Button>
                <Button variant="primary" type="submit" isDisabled={busy || title.trim().length === 0}>
                  {t("working.newCreate")}
                </Button>
              </div>
            </form>
          )}
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}

/**
 * When the changeset the tab works in no longer takes edits (its state says so, or a write was just refused with
 * `changesetNotOpen`), a note over the bar says so plainly, with the way back to the shared draft as the main
 * action. One that was published is good news. The open form says it itself when it leaves one. While it takes edits, the frame (the switch and the bar's edge) says where edits go instead.
 */
export function WorkingInClosed() {
  const { t } = useI18n();
  const { setChangeset, settling } = useWorkingIn();
  const working = useWorkingState();
  if (working.changeset === null || working.writable || settling === working.changeset) return null;
  // Published is what it was made for: said as good news, not as something wrong.
  const live = working.state === "published";
  return (
    <div className={live ? "working-closed working-live" : "working-closed"} role={live ? "status" : "alert"} data-testid="working-closed">
      <Icon name={live ? "check" : "alert"} />
      <p className="working-closed-text">
        <strong>
          <Link to="/changesets/$id" params={{ id: working.changeset }} className="text-link">
            {working.title}
          </Link>{" "}
          {live ? t("working.leftPublished") : working.closedWords}
        </strong>{" "}
        {t("working.closedText")}
      </p>
      <Button size="sm" variant="primary" onPress={() => void setChangeset(null)}>
        {t("working.backToShared")}
      </Button>
    </div>
  );
}

/**
 * When the admin started (or followed an address) in a changeset that is finished (published or abandoned), the person
 * scheduled, published or asked for approval of the one they worked in, or they came to an entry that isn't in one that was sent, the tab
 * went back to the shared draft: a note over the bar says so once, naming the changeset (a link) and what happened to it, until the person
 * closes the notice or switches.
 */
export function WorkingInLeft() {
  const i18n = useI18n();
  const { t } = i18n;
  const { left, dismissLeft } = useWorkingIn();
  const says = () => {
    if (left === null) return null;
    if (returnedOf(left)) return t("working.leftReturned");
    if (left.state === "scheduled") return left.publishAt ? t("working.leftScheduled", { when: i18n.dateTime(left.publishAt) }) : t("working.leftScheduledPlain");
    const key = LEFT_KEYS[left.state];
    return key ? t(key) : null;
  };
  const takesEdits = left !== null && WRITABLE.includes(left.state);
  // The live region stays in the page and the notice is put into it, so that screen readers announce it.
  return (
    <div className="working-left-region" role="status" data-testid="working-left-region">
      {left === null ? null : (
        <div className="working-closed working-left" data-testid="working-left" data-state={left.state}>
          <Icon name="changesets" />
          <p className="working-closed-text">
            <strong>
              <Link to="/changesets/$id" params={{ id: left.id }} className="text-link">
                {changesetTitle(left, i18n)}
              </Link>{" "}
              {says()}
            </strong>{" "}
            {t(takesEdits ? "working.leftSentText" : "working.leftText")}
          </p>
          <Button size="sm" onPress={dismissLeft}>
            {t("working.leftClose")}
          </Button>
        </div>
      )}
    </div>
  );
}

const LEFT_KEYS: { readonly [state: string]: "working.leftWaiting" | "working.leftApproved" | "working.leftPublished" | "working.leftAbandoned" | "working.leftFailed" | undefined } = {
  in_review: "working.leftWaiting",
  approved: "working.leftApproved",
  publishing: "working.leftPublished",
  published: "working.leftPublished",
  failed: "working.leftFailed",
  abandoned: "working.leftAbandoned",
};

const STATE_KEYS: { readonly [state: string]: "state.scheduled" | "state.publishing" | "state.published" | "state.failed" | "state.abandoned" | undefined } = {
  scheduled: "state.scheduled",
  publishing: "state.publishing",
  published: "state.published",
  failed: "state.failed",
  abandoned: "state.abandoned",
};
