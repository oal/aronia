// The message catalog's types: `en` defines every key (and, through its literal text, each message's placeholders);
// every other language is a `Catalog`, so a missing or extra key, or a plural given as plain text, fails to compile.
import type { en } from "./en.js";

/** A message that depends on a number: the forms `Intl.PluralRules` picks between (`other` is always there). */
export interface Plural {
  readonly zero?: string;
  readonly one?: string;
  readonly two?: string;
  readonly few?: string;
  readonly many?: string;
  readonly other: string;
}

export type Message = string | Plural;

type English = typeof en;

/** Every message key. */
export type MessageKey = keyof English;

/** A language's messages: the same keys as English, plain text where English has text and plural forms where it has them. */
export type Catalog = { readonly [K in MessageKey]: English[K] extends string ? string : Plural };

type PlaceholdersIn<S> = S extends `${string}{${infer Name}}${infer Rest}` ? Name | PlaceholdersIn<Rest> : never;

/** The `{name}` placeholders of a message (a plural's `count` included). */
export type Placeholders<K extends MessageKey> = English[K] extends string
  ? PlaceholdersIn<English[K]>
  : PlaceholdersIn<English[K][keyof English[K]]> | "count";

/** What `t` takes after the key: nothing for a message without placeholders, else a value for each. */
export type ParamsOf<K extends MessageKey> = [Placeholders<K>] extends [never] ? [] : [params: { readonly [P in Placeholders<K>]: string | number }];

/** The keys of messages without placeholders: what a key held in a variable or a table may be. */
export type PlainKey = { [K in MessageKey]: ParamsOf<K> extends [] ? K : never }[MessageKey];
