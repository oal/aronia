// The admin's hooks and helpers exposed to extension sections (ADR 0047, docs/spec/13-admin.md#extensions).
import { useCallback, useMemo } from "react";
import { isAroniaError } from "@aronia-cms/client";
import type { AuthoringCallOptions, AuthoringClient, AuthoringInput, AuthoringOperationName, AuthoringResult, ActorLike, AdminActor, DryRun, Formats } from "@aronia-cms/admin-extensions";
import { useAccess } from "../../app.js";
import { confirmed as adminConfirmed, dryRun as adminDryRun, dryRunOutdated as adminDryRunOutdated } from "../../confirmation.js";
import { useI18n } from "../../i18n/i18n.js";
import { actorName } from "../../model/review.js";
import { SignInRequired } from "../../session.js";

export { isAroniaError };

/** Whether a call failed because the person is signed out, so a query should not try again. */
export function isSignInRequired(error: unknown): boolean {
  return error instanceof SignInRequired;
}

/** The signed-in person as an actor (access.mine's actor), or null while the admin has not read them. */
export function useMe(): AdminActor | null {
  return useAccess().data?.actor ?? null;
}

/** Names an actor the way the admin names them, in the admin's language. */
export function useActorName(): (actor: ActorLike) => string {
  const i18n = useI18n();
  return useCallback(
    (actor: ActorLike) =>
      actorName(
        {
          id: actor.id,
          ...(actor.kind !== undefined ? { kind: actor.kind } : {}),
          ...(actor.client !== undefined ? { client: actor.client } : {}),
          ...(actor.name !== undefined ? { name: actor.name } : {}),
        },
        i18n,
      ),
    [i18n],
  );
}

/** Dates, relative times, days, numbers and language names in the admin's UI language. */
export function useFormats(): Formats {
  const i18n = useI18n();
  return useMemo(
    () => ({
      dateTime: (value) => i18n.dateTime(value),
      relative: (value, now) => i18n.relative(value, now),
      day: (value, style) => i18n.day(value, style),
      number: (value) => i18n.number(value),
      languageName: (code) => i18n.languageName(code),
    }),
    [i18n],
  );
}

/** Runs a typed operation as a dry run and keeps the confirm token it issued. */
export function dryRun<K extends AuthoringOperationName>(
  api: AuthoringClient,
  operation: K,
  input: AuthoringInput<K>,
  options: Omit<AuthoringCallOptions, "dryRun" | "confirmToken" | "onConfirmToken"> = {},
): Promise<DryRun<AuthoringResult<K>>> {
  return adminDryRun(api, operation, input, options);
}

/** The real call's options: the dry run's token when it issued one, beside whatever else the call takes. */
export function confirmed(token: string | null | undefined, options: AuthoringCallOptions = {}): AuthoringCallOptions {
  return adminConfirmed(token, options);
}

/** Whether a confirmed call failed because its dry run was out of date. */
export function dryRunOutdated(error: unknown): boolean {
  return adminDryRunOutdated(error);
}
