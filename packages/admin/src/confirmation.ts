// The admin's side of the dry run -> confirm token -> confirmed call sequence (docs/spec/06-api.md#dry-runs): one place
// captures the token from the response header instead of a local variable in each call site, and one place classifies a
// confirmed call whose dry run is out of date.
import { isAroniaError } from "@aronia-cms/client";
import type { AuthoringCallOptions, AuthoringClient, AuthoringInput, AuthoringOperationName, AuthoringResult } from "@aronia-cms/client/authoring";

/** A dry run's result and the confirm token it issued (null when the call needs no confirmation). */
export interface DryRun<T> {
  result: T;
  /** The Aronia-Confirm-Token header a dry run returned, when it did. */
  token: string | null;
}

/**
 * Runs a call as a dry run and captures its confirm token, without keeping the token in a closure at the call site.
 * The optional call function lets a flow wrap an operation whose arguments or result mapping it owns.
 */
export async function captureDryRun<T>(call: (options: AuthoringCallOptions) => Promise<T>, options: AuthoringCallOptions = {}): Promise<DryRun<T>> {
  let token: string | null = null;
  const result = await call({ ...options, dryRun: true, onConfirmToken: (value) => (token = value) });
  return { result, token };
}

/** A typed operation's dry run, with its result and the confirm token it issued. */
export function dryRun<K extends AuthoringOperationName>(
  api: AuthoringClient,
  operation: K,
  input: AuthoringInput<K>,
  options: Omit<AuthoringCallOptions, "dryRun" | "confirmToken" | "onConfirmToken"> = {},
): Promise<DryRun<AuthoringResult<K>>> {
  return captureDryRun((callOptions) => api.call(operation, input, callOptions), options);
}

/** The real call's options: the dry run's token when it issued one, beside whatever else the call takes. */
export function confirmed(token: string | null | undefined, options: AuthoringCallOptions = {}): AuthoringCallOptions {
  return token ? { ...options, confirmToken: token } : options;
}

/**
 * Whether a confirmed call failed because what its dry run showed is out of date (the token expired, the state it
 * observed changed, the changeset's content moved on): the dialog runs the dry run again rather than show a refusal.
 */
export function dryRunOutdated(error: unknown): boolean {
  return isAroniaError(error) && (error.reason === "badConfirmToken" || error.reason === "approvalStale" || error.reason === "contentChanged");
}
