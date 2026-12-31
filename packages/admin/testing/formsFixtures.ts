// The Forms section's answers (docs/spec/13-admin.md#forms), made from a few made-up forms and submissions, for the
// stories, the tests and the demonstration (demo/forms.ts). Which forms and submissions a person may see and when they
// are deleted are the core's; this keeps them in memory and answers the operations' shapes.
import type { Answer, Call, Handler, Json } from "./fakeHost.js";
import { accessOf } from "./fakeHost.js";
import { libraryHost, people, type LibraryOptions } from "./fixtures.js";

const BASE = "/api/authoring/v1";
const MINUTE = 60_000;
const HOUR = 60 * MINUTE;
const DAY = 24 * HOUR;

export const formIds = {
  contact: "0195f3b0-3000-7000-8000-000000000001",
  volunteer: "0195f3b0-3000-7000-8000-000000000002",
  deleted: "0195f3b0-3000-7000-8000-000000000003",
  docs: "0195f3b0-3000-7000-8000-000000000004",
  feedback: "0195f3b0-3000-7000-8000-000000000005",
} as const;

export const submissionIds = {
  latest: "0195f3b0-4000-7000-8000-000000000001",
  norwegian: "0195f3b0-4000-7000-8000-000000000002",
  markup: "0195f3b0-4000-7000-8000-000000000003",
  handled: "0195f3b0-4000-7000-8000-000000000004",
  spam: "0195f3b0-4000-7000-8000-000000000005",
  volunteer: "0195f3b0-4000-7000-8000-000000000006",
  old: "0195f3b0-4000-7000-8000-000000000007",
  docs: "0195f3b0-4000-7000-8000-000000000008",
  empty: "0195f3b0-4000-7000-8000-000000000009",
  soon: "0195f3b0-4000-7000-8000-00000000000a",
  short: "0195f3b0-4000-7000-8000-00000000000b",
  spam2: "0195f3b0-4000-7000-8000-00000000000c",
} as const;

export const formsOperations = [
  "forms.list",
  "forms.listSubmissions",
  "forms.getSubmission",
  "forms.exportSubmissions",
  "forms.setHandled",
  "forms.setSpam",
  "forms.deleteSubmissions",
  "forms.getRecipients",
  "forms.setRecipients",
] as const;

/** A basic form type for the demonstration's model, so a form opens in the ordinary editor there. */
export const formTypeDef: Json = {
  key: "form",
  kind: "entry",
  name: "Form",
  label: "Form",
  localized: true,
  titleField: "title",
  fields: [
    { key: "title", kind: "text", label: "Title", required: true, localized: true },
    { key: "submitText", kind: "text", label: "Send button text", required: true, localized: true },
    { key: "successMessage", kind: "text", label: "Message after sending", nullable: true, localized: true },
  ],
};

interface ActorView {
  kind: "user" | "service" | "system";
  id: string;
  client: string | null;
  name: string | null;
}

interface AnswerSeed {
  key: string;
  label: string;
  name: string | null;
  values: string[];
  options?: { key: string; label: string }[];
  agreedText?: string | null;
}

interface SubmissionSeed {
  id: string;
  locale: string;
  minutesAgo: number;
  deleteInDays: number;
  spam?: boolean;
  handled?: boolean;
  handledBy?: ActorView | null;
  handledMinutesAgo?: number;
  answers: AnswerSeed[];
  successMessage?: string;
  successPage?: string | null;
}

interface FormData {
  id: string;
  site: string;
  title: string;
  live: boolean;
  deleted: boolean;
  recipients: string[];
  submissions: SubmissionSeed[];
}

interface RowData {
  id: string;
  formId: string;
  site: string;
  formTitle: string;
  locale: string;
  receivedAt: string;
  deleteAt: string;
  normalDeleteAt: string;
  spam: boolean;
  handled: boolean;
  handledBy: ActorView | null;
  handledAt: string | null;
  emailFailure: { reason: string; recipients: number | null } | null;
  answers: AnswerSeed[];
  successMessage: string;
  successPage: string | null;
}

export interface FormsOptions extends LibraryOptions {
  /** The actor has no forms.readSubmissions: the forms and their numbers show, the inbox is closed. */
  noPermission?: boolean;
  /** The actor's grant covers English only: counts are null, only English submissions show, export and recipients are refused. */
  localeLimited?: boolean;
  /** Another site's form is in the list, unless a site limit leaves it out. */
  otherSite?: boolean;
  /** The actor's grant covers the main site only. */
  siteLimited?: boolean;
  /** No forms at all. */
  empty?: boolean;
  /** Forms with no submissions. */
  emptyInbox?: boolean;
  /** More than one page of submissions in the contact form. */
  many?: boolean;
  /** A second spam submission in the contact form. */
  twoSpam?: boolean;
  /** How many submissions a list page holds when the caller sends no limit (default 20). */
  pageSize?: number;
  /** forms.list fails with the core's refusal. */
  listFails?: boolean;
  /** forms.getSubmission answers not found, as when somebody else deleted the submission. */
  submissionGone?: boolean;
  /** The newest contact submission has a failed email with this reason. */
  emailFailure?: string | null;
  /** How many recipients missed the failed email; null hides the number. */
  failedRecipients?: number | null;
  /** Whether the host has an email sender (default true). */
  emailSender?: boolean;
}

const answer = (key: string, label: string, values: string[], extra: Partial<AnswerSeed> = {}): AnswerSeed => ({ key, label, name: key, values, ...extra });

function seedForms(options: FormsOptions): FormData[] {
  if (options.empty === true) return [];
  const contactAnswers = (name: string, email: string, message: string): AnswerSeed[] => [
    answer("name", "Your name", [name]),
    answer("email", "Email", [email]),
    answer("message", "Message", [message]),
  ];
  const longLine = "en-svært-lang-linje-uten-mellomrom-".repeat(4);
  const contact: FormData = {
    id: formIds.contact,
    site: "main",
    title: "Contact us",
    live: true,
    deleted: false,
    recipients: ["owner@example.com", "backup@example.com"],
    submissions: options.emptyInbox === true ? [] : [
      {
        id: submissionIds.latest,
        locale: "en",
        minutesAgo: 5,
        deleteInDays: 30,
        answers: [
          ...contactAnswers("Ada Lovelace", "ada@example.com", "Hello! Is the reading room open on Sunday?\nWe would like to visit."),
          answer("agree", "I agree to the terms", ["on"], { agreedText: "I agree to the terms" }),
        ],
        successMessage: "Thank you for your message. We answer by email.",
      },
      {
        id: submissionIds.norwegian,
        locale: "nb",
        minutesAgo: 120,
        deleteInDays: 30,
        answers: contactAnswers("Ola Nordmann", "ola@example.com", "Hei! Når er biblioteket åpent i påsken?"),
        successMessage: "Takk for meldingen. Vi svarer på e-post.",
        successPage: "/tilbakemelding",
      },
      {
        id: submissionIds.markup,
        locale: "en",
        minutesAgo: 60 * 26,
        deleteInDays: 30,
        answers: contactAnswers(
          "Grace <b>Hopper</b>",
          "grace@example.com",
          `<img src=x onerror=alert(1)> <b>not bold</b> <script>alert(1)</script>\nRead more at https://example.com/info or write to grace@example.com\n${longLine}\n Planning\u202Egnilpan`,
        ),
        successMessage: "Thank you for your message.",
      },
      {
        id: submissionIds.empty,
        locale: "en",
        minutesAgo: 60 * 26 + 30,
        deleteInDays: 2,
        answers: [],
        successMessage: "Thank you for your message.",
      },
      {
        id: submissionIds.soon,
        locale: "en",
        minutesAgo: 60 * 50,
        deleteInDays: 4,
        answers: contactAnswers("Mina Sørensen", "mina@example.com", "Can you send the spring programme by post?"),
        successMessage: "Thank you for your message.",
      },
      {
        id: submissionIds.short,
        locale: "en",
        minutesAgo: 60 * 72,
        deleteInDays: 30,
        answers: contactAnswers("Tobias Lind", "tobias@example.com", "Please call me back.\nI am free after 15:00."),
        successMessage: "Thank you for your message.",
      },
      {
        id: submissionIds.handled,
        locale: "en",
        minutesAgo: 60 * 96,
        deleteInDays: 30,
        handled: true,
        handledBy: people.nora as unknown as ActorView,
        handledMinutesAgo: 60 * 60,
        answers: contactAnswers("Kari Nilsen", "kari@example.com", "Please send the spring programme."),
        successMessage: "Thank you for your message.",
      },
      {
        id: submissionIds.spam,
        locale: "en",
        minutesAgo: 60 * 96,
        deleteInDays: 30,
        spam: true,
        answers: contactAnswers("Promo", "promo@example.com", "Buy cheap tickets now!"),
        successMessage: "Thank you for your message.",
      },
    ],
  };
  if (options.twoSpam === true) {
    contact.submissions.push({
      id: submissionIds.spam2,
      locale: "en",
      minutesAgo: 60 * 98,
      deleteInDays: 30,
      spam: true,
      answers: contactAnswers("Another Promo", "another.promo@example.com", "More cheap tickets!"),
      successMessage: "Thank you for your message.",
    });
  }
  const volunteer: FormData = {
    id: formIds.volunteer,
    site: "main",
    title: "Volunteer signup",
    live: true,
    deleted: false,
    recipients: [],
    submissions: options.emptyInbox === true ? [] : [
      {
        id: submissionIds.volunteer,
        locale: "en",
        minutesAgo: 180,
        deleteInDays: 30,
        answers: [answer("name", "Your name", ["Tariq"]), answer("email", "Email", ["tariq@example.com"]), answer("days", "Days you can help", ["Saturdays"])],
        successMessage: "Thank you! We will be in touch.",
      },
    ],
  };
  const deleted: FormData = {
    id: formIds.deleted,
    site: "main",
    title: "Old contact form",
    live: false,
    deleted: true,
    recipients: [],
    submissions: options.emptyInbox === true ? [] : [
      {
        id: submissionIds.old,
        locale: "en",
        minutesAgo: 60 * 24 * 4,
        deleteInDays: 12,
        answers: contactAnswers("Old visitor", "old@example.com", "Sent before the form was deleted."),
        successMessage: "Thank you for your message.",
      },
    ],
  };
  const feedback: FormData = {
    id: formIds.feedback,
    site: "main",
    title: "Feedback",
    live: true,
    deleted: false,
    recipients: [],
    submissions: [],
  };
  const docs: FormData = {
    id: formIds.docs,
    site: "docs",
    title: "Docs feedback",
    live: true,
    deleted: false,
    recipients: ["docs@example.com"],
    submissions: options.emptyInbox === true ? [] : [
      {
        id: submissionIds.docs,
        locale: "en",
        minutesAgo: 45,
        deleteInDays: 30,
        answers: contactAnswers("Lin", "lin@example.com", "The guide was useful."),
        successMessage: "Thank you for your feedback.",
      },
    ],
  };
  if (options.many === true) {
    for (let i = 0; i < 20; i++) {
      contact.submissions.push({
        id: `0195f3b0-5000-7000-8000-${String(i + 1).padStart(12, "0")}`,
        locale: i % 3 === 0 ? "nb" : "en",
        minutesAgo: 60 * 24 * (5 + i) + i,
        deleteInDays: 25 - i,
        answers: contactAnswers(`Visitor ${i + 1}`, `visitor${i + 1}@example.com`, `Message number ${i + 1}.`),
        successMessage: "Thank you for your message.",
      });
    }
  }
  const list = [contact, volunteer, deleted, feedback];
  if (options.otherSite === true && options.siteLimited !== true) list.push(docs);
  return list;
}

/** The summary the core stores for a submission: the first three non-empty answers, no checkboxes, first line, 120 characters. */
export function summaryOfAnswers(answers: readonly AnswerSeed[]): { label: string; text: string }[] {
  const out: { label: string; text: string }[] = [];
  for (const a of answers) {
    if (out.length === 3) break;
    if (a.agreedText !== undefined && a.agreedText !== null) continue;
    const value = a.options && a.options.length > 0 ? a.options.map((o) => o.label || o.key).join("; ") : a.values.join("; ");
    if (value.length === 0) continue;
    const line = value.split(/[\r\n]/, 1)[0] ?? "";
    if (line.length === 0) continue;
    out.push({ label: a.label, text: Array.from(line).slice(0, 120).join("") });
  }
  return out;
}

const ok = (body: Json, token?: string): Answer => ({ status: 200, body, ...(token === undefined ? {} : { headers: { "aronia-confirm-token": token } }) });
const problem = (status: number, code: string, reason: string, detail: string, hint: string, extra: { [key: string]: Json } = {}): Answer => ({
  status,
  body: { type: "about:blank", title: status === 404 ? "Not found" : "Refused", status, code, reason, detail, hint, ...extra },
});
const goneSubmission = (): Answer => problem(404, "not_found", "submission", "There is no submission with that id.", "Check the form and the submission's id.");
const goneEntry = (): Answer => problem(404, "not_found", "entry", "There is no form with that id.", "List the forms with forms.list.");
const notAllowed = (): Answer => problem(403, "refused", "missingPermission", "Reading form submissions needs 'forms.readSubmissions'.", "Ask an administrator for a role with that permission.");

const iso = (time: number): string => new Date(time).toISOString();
const csvCell = (value: string): string => (/[",\r\n]/.test(value) ? `"${value.replace(/"/g, '""')}"` : value);
const sameRecipients = (left: readonly string[], right: readonly string[]): boolean =>
  left.length === right.length && new Set(left.map((v) => v.toLowerCase())).size === new Set(right.map((v) => v.toLowerCase())).size &&
  [...new Set(left.map((v) => v.toLowerCase()))].every((v) => right.some((r) => r.toLowerCase() === v));

/**
 * The forms operations over forms kept in memory: handling, spam, deletion (with its dry run and confirm token) and
 * recipients all work and change what the next read answers.
 */
export function createFormsHost(options: FormsOptions = {}): Handler {
  const now = Date.now();
  const forms = seedForms(options);
  const rows = new Map<string, RowData>();
  for (const form of forms) {
    for (const sub of form.submissions) {
      const received = now - sub.minutesAgo * MINUTE;
      const normalDeleteAt = received + sub.deleteInDays * DAY;
      rows.set(sub.id, {
        id: sub.id,
        formId: form.id,
        site: form.site,
        formTitle: form.title,
        locale: sub.locale,
        receivedAt: iso(received),
        deleteAt: sub.spam === true ? iso(Math.min(normalDeleteAt, received + 7 * DAY)) : iso(normalDeleteAt),
        normalDeleteAt: iso(normalDeleteAt),
        spam: sub.spam === true,
        handled: sub.handled === true,
        handledBy: sub.handledBy ?? null,
        handledAt: sub.handled === true ? iso(now - (sub.handledMinutesAgo ?? 0) * MINUTE) : null,
        emailFailure:
          sub.id === submissionIds.latest && options.emailFailure
            ? { reason: options.emailFailure, recipients: options.failedRecipients === undefined ? 1 : options.failedRecipients }
            : null,
        answers: sub.answers,
        successMessage: sub.successMessage ?? "Thank you for your message.",
        successPage: sub.successPage ?? null,
      });
    }
  }
  const actor: ActorView = { kind: "user", id: people.ola.id, client: people.ola.client, name: people.ola.name };
  let dryRuns = 0;
  const confirmTokens = new Map<string, string[]>();

  const formOf = (id: string): FormData | undefined => forms.find((form) => form.id === id);
  const rowsOf = (form: FormData): RowData[] =>
    [...rows.values()]
      .filter((row) => row.formId === form.id)
      .sort((a, b) => b.receivedAt.localeCompare(a.receivedAt) || b.id.localeCompare(a.id));
  const allowedLocale = (locale: string): boolean => options.localeLimited !== true || locale === "en";
  const accessOfForm = (): "none" | "locales" | "whole" => (options.noPermission === true ? "none" : options.localeLimited === true ? "locales" : "whole");
  const countsOf = (form: FormData): { submissions: number; unhandled: number; spam: number } => {
    const live = rowsOf(form).filter((row) => allowedLocale(row.locale));
    const nonSpam = live.filter((row) => !row.spam);
    return { submissions: nonSpam.length, unhandled: nonSpam.filter((row) => !row.handled).length, spam: live.filter((row) => row.spam).length };
  };
  const summaryOf = (row: RowData): Json => ({
    id: row.id,
    form: row.formId,
    site: row.site,
    formTitle: row.formTitle,
    locale: row.locale,
    receivedAt: row.receivedAt,
    deleteAt: row.deleteAt,
    spam: row.spam,
    handled: row.handled,
    handledBy: row.handledBy as unknown as Json,
    handledAt: row.handledAt,
    summary: summaryOfAnswers(row.answers) as unknown as Json,
    emailFailure: row.emailFailure as unknown as Json,
  });
  const viewOf = (row: RowData): Json => ({
    ...(summaryOf(row) as { [key: string]: Json }),
    answers: row.answers.map((a) => ({ key: a.key, label: a.label, name: a.name, values: a.values, options: a.options ?? [], agreedText: a.agreedText ?? null })),
    successMessage: row.successMessage,
    successPage: row.successPage,
  });
  const rowsOfForm = (form: FormData, ids: string[]): RowData[] =>
    ids.flatMap((id) => {
      const row = rows.get(id);
      return row !== undefined && row.formId === form.id && allowedLocale(row.locale) ? [row] : [];
    });
  const csvOf = (form: FormData, spam: boolean | null): string => {
    const lines = ["received,locale,name,email,message"];
    for (const row of rowsOf(form).filter((r) => allowedLocale(r.locale) && (spam === null || r.spam === spam)).reverse()) {
      const of = (key: string) => row.answers.find((a) => a.key === key)?.values.join("; ") ?? "";
      lines.push([row.receivedAt, row.locale, of("name"), of("email"), of("message")].map(csvCell).join(","));
    }
    return `\uFEFF${lines.join("\r\n")}\r\n`;
  };

  return (call: Call): Answer | undefined => {
    const url = new URL(call.path, "https://cms.example.com");
    const path = url.pathname.slice(BASE.length);
    if (path !== "/forms" && !path.startsWith("/forms/")) return undefined;
    const body = (call.body ?? {}) as { [key: string]: Json };
    const idsOf = (): string[] => (Array.isArray(body["submissions"]) ? (body["submissions"] as Json[]).filter((x): x is string => typeof x === "string") : []);
    if (options.listFails === true && path === "/forms") return problem(500, "internal", "internal", "The forms couldn't be read.", "Try again.");

    if (path === "/forms" && call.method === "GET") {
      const items = forms
        .filter((form) => !(options.siteLimited === true && form.site !== "main"))
        .map((form) => {
          const counts = countsOf(form);
          const hidden = options.localeLimited === true;
          return {
            id: form.id,
            site: form.site,
            title: form.title,
            live: form.live,
            deleted: form.deleted,
            access: accessOfForm(),
            submissions: hidden ? null : counts.submissions,
            unhandled: hidden ? null : counts.unhandled,
            spam: hidden ? null : counts.spam,
            hasRecipients: accessOfForm() === "whole" && form.recipients.length > 0,
          };
        });
      return ok({ items, emailSender: options.emailSender !== false });
    }

    const parts = path.split("/").filter((s) => s.length > 0);
    const formId = decodeURIComponent(parts[1] ?? "");
    const form = formOf(formId);
    if (form === undefined) return undefined;
    const rest = parts.slice(2);

    if (rest[0] === "submissions" && rest.length === 1 && call.method === "GET") {
      if (accessOfForm() === "none") return notAllowed();
      const spamParam = url.searchParams.get("spam");
      const handledParam = url.searchParams.get("handled");
      const spam = spamParam === "true" ? true : spamParam === "false" ? false : null;
      const handled = handledParam === "true" ? true : handledParam === "false" ? false : null;
      const limit = Math.min(Math.max(1, Number(url.searchParams.get("limit") ?? options.pageSize ?? 20) || 20), 100);
      const cursor = url.searchParams.get("cursor");
      let all = rowsOf(form)
        .filter((row) => allowedLocale(row.locale))
        .filter((row) => (spam === null ? true : row.spam === spam))
        .filter((row) => (handled === null ? true : row.handled === handled));
      if (cursor !== null) {
        const cut = cursor.indexOf("|");
        if (cut < 0) {
          all = [];
        } else {
          const at = cursor.slice(0, cut);
          const atId = cursor.slice(cut + 1);
          all = all.filter((row) => row.receivedAt < at || (row.receivedAt === at && row.id < atId));
        }
      }
      const page = all.slice(0, limit);
      const last = page[page.length - 1];
      const next = all.length > limit && last !== undefined ? `${last.receivedAt}|${last.id}` : null;
      return ok({ items: page.map(summaryOf), next, emailSender: options.emailSender !== false, hasRecipients: accessOfForm() === "whole" && form.recipients.length > 0 });
    }

    if (rest[0] === "submissions" && rest.length === 2 && rest[1] !== "export" && call.method === "GET") {
      if (accessOfForm() === "none") return notAllowed();
      if (options.submissionGone === true) return goneSubmission();
      const row = rows.get(decodeURIComponent(rest[1] ?? ""));
      if (row === undefined || row.formId !== form.id || !allowedLocale(row.locale)) return goneSubmission();
      return ok(viewOf(row));
    }

    if (rest[0] === "submissions" && rest[1] === "export" && call.method === "GET") {
      if (accessOfForm() !== "whole") return options.noPermission === true ? notAllowed() : goneEntry();
      const spamParam = url.searchParams.get("spam");
      const spam = spamParam === "true" ? true : spamParam === "false" ? false : null;
      return { status: 200, body: csvOf(form, spam), headers: { "content-type": "text/csv; charset=utf-8" } };
    }

    if (rest[0] === "submissions" && rest[1] === "handled" && call.method === "POST") {
      if (accessOfForm() === "none") return notAllowed();
      const wanted = body["handled"] !== false;
      const found = rowsOfForm(form, idsOf());
      if (found.length === 0) return goneSubmission();
      const changed: string[] = [];
      for (const row of found) {
        if (row.handled === wanted) continue;
        row.handled = wanted;
        row.handledBy = wanted ? actor : null;
        row.handledAt = wanted ? new Date().toISOString() : null;
        changed.push(row.id);
      }
      return ok({ form: formId, submissions: changed.sort(), changed: changed.length });
    }

    if (rest[0] === "submissions" && rest[1] === "spam" && call.method === "POST") {
      if (accessOfForm() === "none") return notAllowed();
      const wanted = body["spam"] !== false;
      const found = rowsOfForm(form, idsOf());
      if (found.length === 0) return goneSubmission();
      const changed: string[] = [];
      for (const row of found) {
        if (row.spam === wanted) continue;
        row.spam = wanted;
        row.deleteAt = wanted ? iso(Math.min(Date.parse(row.normalDeleteAt), Date.now() + 7 * DAY)) : row.normalDeleteAt;
        changed.push(row.id);
      }
      return ok({ form: formId, submissions: changed.sort(), changed: changed.length });
    }

    if (rest[0] === "submissions" && rest[1] === "delete" && call.method === "POST") {
      if (accessOfForm() === "none") return notAllowed();
      const found = rowsOfForm(form, idsOf());
      if (found.length === 0) return goneSubmission();
      const sorted = found.map((row) => row.id).sort();
      const dry = url.searchParams.get("dryRun") === "true";
      if (dry) {
        const token = `ct_delete_${++dryRuns}`;
        confirmTokens.set(token, sorted);
        return { status: 200, headers: { "aronia-confirm-token": token }, body: { form: formId, submissions: sorted, changed: sorted.length } };
      }
      const used = call.confirmToken ?? null;
      if (used === null || confirmTokens.get(used)?.join(",") !== sorted.join(",")) {
        return problem(409, "conflict", "approvalStale", "What the dry run saw has changed.", "Check it again and delete.");
      }
      confirmTokens.delete(used);
      for (const id of sorted) rows.delete(id);
      form.submissions = form.submissions.filter((s) => !sorted.includes(s.id));
      return ok({ form: formId, submissions: sorted, changed: sorted.length });
    }

    if (rest[0] === "recipients" && (call.method === "GET" || call.method === "PUT")) {
      if (accessOfForm() !== "whole") return options.noPermission === true ? notAllowed() : goneEntry();
      if (form.deleted) return goneEntry();
      if (call.method === "GET") return ok({ form: formId, site: form.site, recipients: [...form.recipients] });
      if (Array.isArray(body["expected"])) {
        const expected = (body["expected"] as Json[]).filter((v): v is string => typeof v === "string");
        if (!sameRecipients(form.recipients, expected)) {
          return problem(409, "conflict", "concurrentChange", "The recipients changed since they were read.", "Read the recipients again and save your changes.");
        }
      }
      const input = Array.isArray(body["recipients"]) ? (body["recipients"] as Json[]) : [];
      const errors: Json[] = [];
      if (!Array.isArray(body["recipients"])) errors.push({ pointer: "/recipients", code: "badInput", message: "The recipients are a list of email addresses." });
      if (input.length > 50) errors.push({ pointer: "/recipients", code: "badInput", message: "At most 50 recipients are allowed." });
      const seen = new Set<string>();
      input.forEach((raw, index) => {
        const value = typeof raw === "string" ? raw.trim() : "";
        if (value.length === 0 || value.length > 254 || !/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(value)) {
          errors.push({ pointer: `/recipients/${index}`, code: "badInput", message: "A plain email address of at most 254 characters is needed." });
        } else if (seen.has(value.toLowerCase())) {
          errors.push({ pointer: `/recipients/${index}`, code: "badInput", message: "Each address may be given once." });
        } else {
          seen.add(value.toLowerCase());
        }
      });
      if (errors.length > 0) return problem(400, "usage", "badInput", "Some recipients aren't plain email addresses.", "Fix them and save again.", { errors });
      form.recipients = input.map((raw) => (raw as string).trim());
      return ok({ form: formId, count: form.recipients.length });
    }

    return undefined;
  };
}

/** The library with the forms package on: access names its operations and the forms answer from memory. */
export function formsHost(options: FormsOptions = {}): Handler {
  const library = libraryHost(options.siteLimited === true ? { ...options, oneSiteAccess: true } : options);
  const forms = createFormsHost(options);
  return (call: Call) => {
    const path = new URL(call.path, "https://cms.example.com").pathname.slice(BASE.length);
    if (path === "/access") {
      const base = library(call) as { body: { [key: string]: Json } };
      const operations = (base.body["operations"] as string[]).filter((name) => !name.startsWith("forms."));
      const allowed = options.noPermission === true ? ["forms.list"] : [...formsOperations];
      const permissions = base.body["permissions"] as Json[];
      return {
        status: 200,
        body: accessOf({
          ...base.body,
          operations: [...operations, ...allowed],
          permissions: options.noPermission === true ? permissions : [...permissions, "forms.readSubmissions"],
        }),
      };
    }
    const answered = forms(call);
    return answered !== undefined ? answered : library(call);
  };
}
