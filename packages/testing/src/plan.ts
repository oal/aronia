// Typed plans in TS (docs/spec/08-agents.md#plans): `definePlan({...} as const satisfies Plan<Schema>)` gives the plan
// document plans.apply takes, and each step's key as a typed ref (`seed.refs.hello`), the id the host gives that entry:
// UUIDv5(namespace, key), as Aronia.Plans.DeterministicId computes it.

import { createHash } from "node:crypto";
import type { FieldsOf, SchemaShape, TypeKeyOf } from "@aronia-cms/client";

/** A value in a plan's fields: JSON, `{ "$key": "kari" }` where a reference goes, `{ "$markdown": "…" }` for rich text. */
export type PlanValue = string | number | boolean | null | readonly PlanValue[] | { readonly [key: string]: PlanValue };

/** An entry a step points at: one of the plan's keys, an id, or (for a parent) a published page's path. */
export type PlanTarget = string | { readonly $key: string } | { readonly id: string } | { readonly path: string };

/** A create step's fields: the type's own field names (a misspelt one is a type error), any plan value. */
type StepFields<S extends SchemaShape, K> = { readonly [F in keyof FieldsOf<S, K>]?: PlanValue };

type Common<S extends SchemaShape> = {
  readonly site?: keyof S["sites"] & string;
  readonly locale?: string;
};

/** One step of a plan over a schema. */
export type PlanStep<S extends SchemaShape> =
  | {
      [K in TypeKeyOf<S>]: Common<S> & {
        readonly create: K;
        readonly key?: string;
        readonly id?: string;
        readonly parent?: PlanTarget;
        readonly mode?: "upsert" | "create" | "update";
        readonly fields?: StepFields<S, K>;
      };
    }[TypeKeyOf<S>]
  | (Common<S> & { readonly set: PlanTarget; readonly fields: { readonly [field: string]: PlanValue } })
  | { readonly move: PlanTarget; readonly parent?: PlanTarget }
  | { readonly delete: PlanTarget }
  | (Common<S> & { readonly unpublish: PlanTarget });

/** A plan over a schema (docs/spec/08-agents.md#plans). */
export interface Plan<S extends SchemaShape> {
  readonly version?: 1;
  /** Ids are UUIDv5(namespace, key). */
  readonly namespace: string;
  readonly changeset?: { readonly title: string; readonly description?: string };
  readonly publish?: boolean;
  readonly steps: readonly PlanStep<S>[];
}

/** The keys a plan's steps declare. */
export type PlanKeys<P> = P extends { readonly steps: readonly (infer T)[] } ? (T extends { readonly key: infer K extends string } ? K : never) : never;

/** A defined plan: the document to apply, and each key's entry id. */
export interface DefinedPlan<P extends { readonly namespace: string } = { readonly namespace: string }> {
  readonly plan: P;
  readonly refs: { readonly [K in PlanKeys<P>]: string };
}

/** A name-based UUID (RFC 9562 version 5, SHA-1): the same namespace and name always give the same id. */
export function deterministicId(namespace: string, name: string): string {
  const ns = Buffer.from(namespace.replace(/-/g, ""), "hex");
  if (ns.length !== 16) throw new TypeError(`'${namespace}' isn't a UUID.`);
  const hash = createHash("sha1").update(ns).update(name, "utf8").digest();
  hash[6] = (hash[6]! & 0x0f) | 0x50;
  hash[8] = (hash[8]! & 0x3f) | 0x80;
  const hex = hash.subarray(0, 16).toString("hex");
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`;
}

/**
 * Declares a plan: `const seed = definePlan({ … } as const satisfies Plan<Schema>)`, then `seed.plan` is what
 * `plans.apply` takes and `seed.refs.home` the id of the entry the step with `key: "home"` writes: its `id` when the
 * step names one, else UUIDv5(namespace, key) as the host computes it (a key the plan doesn't declare is a type error).
 */
export function definePlan<const P extends { readonly namespace: string; readonly steps: readonly object[] }>(plan: P): DefinedPlan<P> {
  const refs: Record<string, string> = {};
  for (const step of plan.steps) {
    const { key, id } = step as { key?: unknown; id?: unknown };
    // The entry the step writes: its explicit id when it names one (as the host's plans.apply does), else UUIDv5(namespace, key).
    if (typeof key === "string") refs[key] = typeof id === "string" ? id : deterministicId(plan.namespace, key);
  }
  // The plan format's version (1) unless the plan names it: the host refuses a plan without one.
  return { plan: { version: 1, ...plan }, refs: refs as DefinedPlan<P>["refs"] };
}
