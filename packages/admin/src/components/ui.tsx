// The admin's building blocks: React Aria Components (unstyled, accessible) dressed in the admin's tokens (styles.css).
// Pages use these rather than raw elements, so buttons, fields, badges and panels look and behave the same everywhere.
import { useState, type ReactNode, type Ref } from "react";
import {
  Button as AriaButton,
  Checkbox as AriaCheckbox,
  Dialog,
  FieldError,
  Heading,
  Input,
  Label,
  ListBox,
  ListBoxItem,
  Modal,
  ModalOverlay,
  Popover,
  Select,
  SelectValue,
  Text,
  TextArea,
  TextField,
  type ButtonProps as AriaButtonProps,
} from "react-aria-components";
import { useI18n } from "../i18n/i18n.js";
import type { PlainKey } from "../i18n/types.js";
import { Icon, type IconName } from "./icons.js";

/** A badge's tone. `changeset` is where edits go: one teal for every changeset (the shared draft stays neutral). */
export type Tone = "neutral" | "accent" | "changeset" | "success" | "warning" | "danger";

type ButtonVariant = "primary" | "secondary" | "danger" | "quiet";

export interface ButtonProps extends Omit<AriaButtonProps, "className" | "children"> {
  variant?: ButtonVariant;
  size?: "md" | "sm";
  icon?: IconName;
  className?: string;
  children?: ReactNode;
  ref?: Ref<HTMLButtonElement> | undefined;
}

/** A button: primary (one per view), secondary, danger or quiet. While `isPending`, a spinner takes the icon's place. */
export function Button({ variant = "secondary", size = "md", icon, className, children, ...rest }: ButtonProps) {
  return (
    <AriaButton {...rest} className={`button button-${variant}${size === "sm" ? " button-sm" : ""}${className ? ` ${className}` : ""}`}>
      {rest.isPending ? <span className="spinner" aria-hidden="true" /> : icon ? <Icon name={icon} /> : null}
      {children}
    </AriaButton>
  );
}

/** A small label with a tone: a state, a status, a kind. */
export function Badge({ tone = "neutral", children, className, testId }: { tone?: Tone; children: ReactNode; className?: string | undefined; testId?: string | undefined }) {
  return (
    <span className={`badge badge-tone-${tone}${className ? ` ${className}` : ""}`} data-testid={testId}>
      {children}
    </span>
  );
}

const STATE_TONES: { [state: string]: Tone } = {
  open: "neutral",
  in_review: "warning",
  approved: "success",
  scheduled: "accent",
  publishing: "accent",
  published: "success",
  failed: "danger",
  abandoned: "neutral",
};

const STATE_KEYS: { [state: string]: PlainKey } = {
  open: "state.open",
  in_review: "state.in_review",
  approved: "state.approved",
  scheduled: "state.scheduled",
  publishing: "state.publishing",
  published: "state.published",
  failed: "state.failed",
  abandoned: "state.abandoned",
};

/** A changeset's state in words. */
export function useStateLabel(): (state: string | null | undefined) => string {
  const { t } = useI18n();
  return (state) => {
    if (!state) return t("state.unknown");
    const key = STATE_KEYS[state];
    return key ? t(key) : state;
  };
}

/** A changeset's state as a badge. */
export function StateBadge({ state, testId }: { state: string | null | undefined; testId?: string | undefined }) {
  const label = useStateLabel();
  return (
    <Badge tone={STATE_TONES[state ?? ""] ?? "neutral"} className={`badge-state-${state ?? ""}`} testId={testId}>
      {label(state)}
    </Badge>
  );
}

const KIND_KEYS: { [kind: string]: PlainKey } = { named: "kind.named", agent: "kind.agent", migration: "kind.migration", sync: "kind.sync" };

export function useKindLabel(): (kind: string) => string {
  const { t } = useI18n();
  return (kind) => {
    const key = KIND_KEYS[kind];
    return key ? t(key) : kind;
  };
}

/** An entry's publishing status as a badge: not published, published, or published with changes. */
export function EntryStatusBadge({ status }: { status: string }) {
  const { t } = useI18n();
  switch (status) {
    case "published":
      return <Badge tone="success">{t("status.published")}</Badge>;
    case "changed":
      return <Badge tone="warning">{t("status.changed")}</Badge>;
    case "unpublished":
      return <Badge tone="neutral">{t("status.unpublished")}</Badge>;
    default:
      return <Badge>{status}</Badge>;
  }
}

/** A time shown relative to now ("3 minutes ago"), with the full date and time on hover and for assistive technology. */
export function RelativeTime({ value }: { value: string | null | undefined }) {
  const i18n = useI18n();
  if (!value) return <span>—</span>;
  return (
    <time dateTime={value} title={i18n.dateTime(value)}>
      {i18n.relative(value)}
    </time>
  );
}

/** A page's heading, with an optional line under it and actions beside it. */
export function PageHeader({ title, lede, actions, children }: { title: ReactNode; lede?: ReactNode; actions?: ReactNode; children?: ReactNode }) {
  return (
    <header className="page-header">
      <div className="page-header-text">
        <h1>{title}</h1>
        {lede ? <p className="page-lede">{lede}</p> : null}
        {children}
      </div>
      {actions ? <div className="page-actions">{actions}</div> : null}
    </header>
  );
}

/** What a panel or list says when it has nothing to show. */
export function EmptyState({ icon, title, actions, children }: { icon?: IconName; title: string; actions?: ReactNode; children?: ReactNode }) {
  return (
    <div className="empty">
      {icon ? (
        <span className="empty-icon">
          <Icon name={icon} />
        </span>
      ) : null}
      <p className="empty-title">{title}</p>
      {children ? <div className="empty-text">{children}</div> : null}
      {actions ? <div className="empty-actions">{actions}</div> : null}
    </div>
  );
}

/** A section of a page in a card. */
export function Panel({ id, title, icon, count, action, children, className }: { id: string; title: string; icon?: IconName; count?: string | null; action?: ReactNode; children: ReactNode; className?: string }) {
  return (
    <section className={`panel${className ? ` ${className}` : ""}`} aria-labelledby={id}>
      <header className="panel-header">
        {icon ? (
          <span className="panel-icon">
            <Icon name={icon} />
          </span>
        ) : null}
        <h2 id={id} className="panel-title">
          {title}
        </h2>
        {count ? <span className="panel-count">{count}</span> : null}
        {action ? <div className="panel-action">{action}</div> : null}
      </header>
      <div className="panel-body">{children}</div>
    </section>
  );
}

/** A notice: a success, a warning or an error, with an optional title. */
export function Notice({
  tone,
  title,
  children,
  role,
  testId,
  reason,
}: {
  tone: "success" | "warning" | "danger" | "info";
  title?: ReactNode;
  children?: ReactNode;
  role?: "alert" | "status" | undefined;
  testId?: string | undefined;
  reason?: string | undefined;
}) {
  return (
    <div className={`notice notice-${tone}`} role={role} data-testid={testId} data-reason={reason}>
      {title ? <p className="notice-title">{title}</p> : null}
      {children}
    </div>
  );
}

/** A message under a control that holds something that can't be saved yet. `held`: keeps its room without showing it or announcing it. */
export function InputError({ id, held = false, testId, children }: { id?: string | undefined; held?: boolean | undefined; testId?: string | undefined; children: ReactNode }) {
  return (
    <p className={`field-local-error${held ? " field-local-error-held" : ""}`} id={id} data-testid={testId} {...(held ? {} : { role: "alert" })}>
      {children}
    </p>
  );
}

export interface Option<T extends string> {
  id: T;
  label: string;
}

/** A choice from a short list (React Aria's Select): a button that opens a list box. */
export function SelectField<T extends string>({
  label,
  value,
  onChange,
  options,
  id,
  isDisabled,
  isReadOnly,
  isInvalid,
  describedBy,
  hideLabel,
  className,
}: {
  label: string;
  value: T;
  onChange: (value: T) => void;
  options: readonly Option<T>[];
  id?: string | undefined;
  isDisabled?: boolean | undefined;
  /** Shows the value but takes no change; Select has no read-only state, so it is disabled. */
  isReadOnly?: boolean | undefined;
  isInvalid?: boolean | undefined;
  /** The ids of what describes it, such as its problems. */
  describedBy?: string | undefined;
  hideLabel?: boolean | undefined;
  className?: string | undefined;
}) {
  return (
    <Select
      className={`field select-field${className ? ` ${className}` : ""}`}
      {...(id !== undefined ? { id } : {})}
      value={value}
      onChange={(key) => {
        const found = options.find((o) => o.id === key);
        if (found) onChange(found.id);
      }}
      isDisabled={(isDisabled ?? false) || (isReadOnly ?? false)}
      isInvalid={isInvalid ?? false}
      {...(describedBy !== undefined ? { "aria-describedby": describedBy } : {})}
    >
      <Label className={hideLabel ? "visually-hidden" : "field-label"}>{label}</Label>
      <AriaButton className="select-button">
        <SelectValue className="select-value" />
        <Icon name="chevronDown" className="select-chevron" />
      </AriaButton>
      <Popover className="popover" placement="bottom start" offset={6}>
        <ListBox className="listbox" items={options}>
          {(option) => (
            <ListBoxItem id={option.id} className="listbox-item" textValue={option.label}>
              {({ isSelected }) => (
                <>
                  <span>{option.label}</span>
                  {isSelected ? <Icon name="check" className="listbox-check" /> : null}
                </>
              )}
            </ListBoxItem>
          )}
        </ListBox>
      </Popover>
    </Select>
  );
}

/** A text area with its label, an optional description and, when the value is refused, the reason (`errorMessage`). */
export function TextAreaField({
  label,
  value,
  onChange,
  description,
  errorMessage,
  isInvalid,
  isRequired,
  isDisabled,
  maxLength,
  rows = 3,
  autoFocus,
}: {
  label: string;
  value: string;
  onChange: (value: string) => void;
  description?: string;
  /** Marks the field invalid and says why. */
  errorMessage?: string;
  /** Marks the field invalid without drawing a message of its own. */
  isInvalid?: boolean;
  isRequired?: boolean;
  isDisabled?: boolean;
  maxLength?: number;
  rows?: number;
  /** Takes the keyboard when it appears (the first field of a form somebody just opened). */
  autoFocus?: boolean;
}) {
  return (
    <TextField
      className="field"
      value={value}
      onChange={onChange}
      isRequired={isRequired ?? false}
      isDisabled={isDisabled ?? false}
      isInvalid={(isInvalid ?? false) || errorMessage !== undefined}
      autoFocus={autoFocus ?? false}
      {...(maxLength !== undefined ? { maxLength } : {})}
    >
      <Label className="field-label">{label}</Label>
      <TextArea className="input textarea" rows={rows} />
      {description ? (
        <Text slot="description" className="field-description">
          {description}
        </Text>
      ) : null}
      <FieldError className="field-error">{errorMessage}</FieldError>
    </TextField>
  );
}

/** A one-line text input with its label, an optional description and, when the value is refused, the reason. */
export function TextInputField({
  label,
  value,
  onChange,
  placeholder,
  maxLength,
  description,
  errorMessage,
  isDisabled,
  isReadOnly,
  isInvalid,
  describedBy,
  hideLabel,
  id,
  autoFocus,
}: {
  label: string;
  value: string;
  onChange: (value: string) => void;
  placeholder?: string | undefined;
  maxLength?: number | undefined;
  description?: string | undefined;
  /** Marks the field invalid and says why. */
  errorMessage?: string | undefined;
  isDisabled?: boolean | undefined;
  isReadOnly?: boolean | undefined;
  isInvalid?: boolean | undefined;
  /** The ids of what describes it, such as its problems. */
  describedBy?: string | undefined;
  /** Keeps the label for screen readers only. */
  hideLabel?: boolean | undefined;
  /** The id of the input, for a row's label to point at. */
  id?: string | undefined;
  /** Takes the keyboard when it appears (the first field of a form somebody just opened). */
  autoFocus?: boolean | undefined;
}) {
  return (
    <TextField
      className="field"
      {...(id !== undefined ? { id } : {})}
      value={value}
      onChange={onChange}
      isDisabled={isDisabled ?? false}
      isReadOnly={isReadOnly ?? false}
      autoFocus={autoFocus ?? false}
      isInvalid={(isInvalid ?? false) || errorMessage !== undefined}
      {...(describedBy !== undefined ? { "aria-describedby": describedBy } : {})}
      {...(maxLength !== undefined ? { maxLength } : {})}
    >
      <Label className={hideLabel ? "visually-hidden" : "field-label"}>{label}</Label>
      <Input className="input" {...(placeholder !== undefined ? { placeholder } : {})} />
      {description ? (
        <Text slot="description" className="field-description">
          {description}
        </Text>
      ) : null}
      <FieldError className="field-error">{errorMessage}</FieldError>
    </TextField>
  );
}

/** A checkbox with its label. */
export function CheckboxField({
  isSelected,
  onChange,
  children,
  isDisabled,
  describedBy,
}: {
  isSelected: boolean;
  onChange: (value: boolean) => void;
  children: ReactNode;
  isDisabled?: boolean;
  /** The id of what describes it beyond its label (where a read-only choice comes from, say). */
  describedBy?: string;
}) {
  return (
    <AriaCheckbox className="checkbox" isSelected={isSelected} onChange={onChange} isDisabled={isDisabled ?? false} {...(describedBy ? { "aria-describedby": describedBy } : {})}>
      <span className="checkbox-box" aria-hidden="true">
        <Icon name="check" />
      </span>
      <span className="checkbox-label">{children}</span>
    </AriaCheckbox>
  );
}

/**
 * Asks before something that can't be undone: a modal alert dialog (focus moves into it and back, Escape cancels)
 * with the action's own words on its button.
 */
export function ConfirmDialog({
  isOpen,
  onOpenChange,
  title,
  children,
  confirmLabel,
  onConfirm,
}: {
  isOpen: boolean;
  onOpenChange: (open: boolean) => void;
  title: string;
  children?: ReactNode;
  confirmLabel: string;
  onConfirm: () => void;
}) {
  const { t } = useI18n();
  return (
    <ModalOverlay className="modal-overlay" isOpen={isOpen} onOpenChange={onOpenChange}>
      <Modal className="modal">
        <Dialog role="alertdialog" className="dialog">
          {({ close }) => (
            <>
              <Heading slot="title" className="dialog-title">
                {title}
              </Heading>
              {children ? <div className="dialog-body">{children}</div> : null}
              <div className="dialog-actions">
                <Button variant="secondary" onPress={close}>
                  {t("common.cancel")}
                </Button>
                <Button
                  variant="danger"
                  onPress={() => {
                    close();
                    onConfirm();
                  }}
                >
                  {confirmLabel}
                </Button>
              </div>
            </>
          )}
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}

/**
 * A content hash said in words: a disclosure ("Content fingerprint") that shows the hash itself, shortened, and copies
 * it whole. People compare what they approved by what the page says; the hash is there for whoever needs it exactly.
 */
export function HashDetails({ hash, opened, summary, testId }: { hash: string; /** The fingerprint it had when the person opened it, when it changed since. */ opened?: string; summary?: string; testId?: string }) {
  const { t } = useI18n();
  const [copied, setCopied] = useState<"no" | "yes" | "failed">("no");
  const copy = async () => {
    try {
      await navigator.clipboard.writeText(hash);
      setCopied("yes");
    } catch {
      setCopied("failed");
    }
  };
  const shorten = (h: string) => h.replace(/^sha256:/, "").slice(0, 12);
  const short = shorten(hash);
  return (
    <details className="hash-details" data-testid={testId}>
      <summary>{summary ?? t("hash.summary")}</summary>
      <div className="hash-details-body">
        <p>{t("hash.text")}</p>
        {opened !== undefined ? (
          <p className="hash-details-value">
            {t("hash.opened")} <code title={opened}>{shorten(opened)}</code>
          </p>
        ) : null}
        <p className="hash-details-value">
          {opened !== undefined ? `${t("hash.now")} ` : null}
          <code title={hash}>{short}</code>
          <Button size="sm" variant="quiet" icon="copy" onPress={() => void copy()} aria-label={t("hash.copy")}>
            {t("hash.copyShort")}
          </Button>
          <span role="status" className="hash-copied">
            {copied === "yes" ? t("hash.copied") : copied === "failed" ? t("hash.copyFailed") : ""}
          </span>
        </p>
        {copied === "failed" ? <code className="hash-full">{hash}</code> : null}
      </div>
    </details>
  );
}
