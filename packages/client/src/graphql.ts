// GraphQL on the Query API (docs/spec/06-api.md#graphql, docs/spec/07-frontend.md#two-ways-to-query-one-engine): typed
// documents from gql.tada or GraphQL Codegen, sent by their trusted-document id in production and as text in development.

import { AroniaError, codeForStatus, problemError, type JsonValue, type ProblemCode, type ProblemDetails } from "./errors.js";

/**
 * What typed GraphQL documents carry, as gql.tada's `TadaDocumentNode` and GraphQL Codegen's `TypedDocumentNode` and
 * `TypedDocumentString` declare it: the result and variables types, never set at runtime.
 */
export interface DocumentDecoration<TResult = unknown, TVariables = unknown> {
  readonly __apiType?: (variables: TVariables) => TResult;
}

/** A parsed document (gql.tada's, graphql-js's, GraphQL Codegen's): what the client reads of it, its operation's name. */
export interface DocumentNodeLike {
  readonly kind: string;
  readonly definitions: readonly { readonly kind: string; readonly name?: { readonly value: string } | undefined }[];
}

/**
 * A GraphQL document the client can send: a parsed one, its text (a string, or GraphQL Codegen's `TypedDocumentString`),
 * or one that names its trusted document itself (gql.tada's `graphql.persisted`, GraphQL Codegen's persisted documents).
 */
export type GraphQLDocument<TResult, TVariables> = DocumentDecoration<TResult, TVariables> &
  (DocumentNodeLike | string | String | { readonly documentId: string } | { readonly __meta__?: { readonly hash?: string } });

/** One trusted document: its id (the SHA-256 of its text) and its text. */
export interface TrustedDocument {
  readonly id: string;
  readonly query: string;
}

/** The trusted documents `aronia codegen --graphql-documents` writes (`aronia.documents.gen.ts`), by operation name. */
export type TrustedDocuments = { readonly [operation: string]: TrustedDocument };

/** A GraphQL error: a root field's problem (with its path) or the request's, with the problem's code, reason and hint. */
export interface GraphQLError {
  readonly message: string;
  readonly locations?: readonly { readonly line: number; readonly column: number }[];
  readonly path?: readonly (string | number)[];
  readonly extensions?: {
    /** The problem's code; `restricted` for a restricted read (docs/spec/09-security.md#visibility-m20). */
    readonly code?: ProblemCode | "restricted";
    readonly reason?: string | null;
    readonly status?: number;
    readonly hint?: string | null;
    readonly [key: string]: JsonValue | undefined;
  };
}

/**
 * A GraphQL response: `data` typed by the document (a root field whose problem is in `errors` is null in it), the field
 * errors, and the cache tags (the header's and `extensions.cacheTags`), which also reach the tag collector.
 */
export interface GraphQLResult<TResult> {
  readonly data: TResult;
  readonly errors: readonly GraphQLError[];
  readonly cacheTags: readonly string[];
}

/** The variables argument: required when the document declares a required variable, optional otherwise. */
export type VariablesArgument<TVariables> = TVariables extends { readonly [key: string]: never }
  ? [variables?: TVariables]
  : {} extends TVariables
    ? [variables?: TVariables]
    : [variables: TVariables];

/** The operation a document runs and how to name it: its trusted document's id, and its text when known. */
export interface ResolvedDocument {
  readonly operationName: string | null;
  readonly id: string | null;
  /** The text to send: the document's own (a string, a parsed document's source or its printed form), else its trusted document's. */
  readonly query: string | null;
  /**
   * The trusted documents' entry for the operation no longer matches the document's own text: the documents module is
   * stale (the front end changed after `aronia codegen` last ran). Only known when the document's own text is.
   */
  readonly stale: boolean;
}

function isNode(document: object): document is DocumentNodeLike {
  return "definitions" in document && Array.isArray((document as { definitions: unknown }).definitions);
}

const OPERATION_NAME = /(?:^|[^\w$])(?:query|mutation|subscription)\s+([_A-Za-z][_0-9A-Za-z]*)/;

/** The name of the (first) operation a document defines, or null. */
export function operationNameOf<R, V>(document: GraphQLDocument<R, V>): string | null {
  if (typeof document === "string" || document instanceof String) {
    return OPERATION_NAME.exec(String(document))?.[1] ?? null;
  }
  if (isNode(document)) {
    return document.definitions.find((d) => d.kind === "OperationDefinition")?.name?.value ?? null;
  }
  return null;
}

/**
 * A document's own text: a string's, a parsed document's source (`loc.source.body`, which graphql-js keeps) or, for a
 * parsed document without it (gql.tada keeps none for operations), the document printed from its syntax tree. Null for
 * a document that carries only names (no selection sets), or only an id.
 */
export function documentText<R, V>(document: GraphQLDocument<R, V>): string | null {
  if (typeof document === "string" || document instanceof String) return String(document);
  if (!isNode(document)) return null;
  const body = (document as { loc?: { source?: { body?: unknown } } }).loc?.source?.body;
  if (typeof body === "string" && body.length > 0) return body;
  try {
    return printDocument(document as unknown as AstNode);
  } catch {
    return null;
  }
}

/**
 * How a document is sent: an id it carries itself (`documentId`, `__meta__.hash`), or its operation's entry in the
 * trusted documents (id and text), with its own text when known (sent in development, compared with the entry's to tell
 * a stale documents module); a string's text otherwise (its id computed when needed).
 */
export function resolveDocument<R, V>(document: GraphQLDocument<R, V>, documents: TrustedDocuments | undefined): ResolvedDocument {
  const operationName = operationNameOf(document);
  const own = documentText(document);
  const carried =
    typeof document === "object" && !(document instanceof String)
      ? "documentId" in document && typeof document.documentId === "string"
        ? document.documentId
        : "__meta__" in document && typeof document.__meta__?.hash === "string"
          ? document.__meta__.hash
          : null
      : null;
  const trusted = operationName !== null && documents !== undefined && Object.hasOwn(documents, operationName) ? documents[operationName] : undefined;
  const stale = trusted !== undefined && own !== null && own !== trusted.query && !sameDocument(own, trusted.query);
  return {
    operationName,
    id: carried ?? (stale ? null : (trusted?.id ?? null)),
    query: own ?? trusted?.query ?? null,
    stale,
  };
}

// ---------------------------------------------------------------------------------------------------------------------
// Comparing documents: by their tokens (whitespace, commas and comments are insignificant), definition by definition in
// any order (codegen orders a query's fragments its own way), with string values compared by their value.
// ---------------------------------------------------------------------------------------------------------------------

/** Whether two document texts are the same document, as far as running it goes. */
export function sameDocument(a: string, b: string): boolean {
  const x = definitionsOf(a);
  const y = definitionsOf(b);
  return x !== null && y !== null && x.length === y.length && x.every((d, i) => d === y[i]);
}

const PUNCTUATORS = "!$&()...:=@[]{}|";

/** The document's definitions as normalized token strings, sorted; null when it doesn't tokenize. */
function definitionsOf(text: string): string[] | null {
  return tokensOf(text)?.map((tokens) => tokens.join(" ")).sort() ?? null;
}

/**
 * Whether the operation a document runs (the named one, else its first) declares the variable `$variable`: from a parsed
 * document's variable definitions, else from the text it is sent as. False when neither is known (a document that carries
 * only an id).
 */
export function declaresVariable<R, V>(document: GraphQLDocument<R, V>, resolved: ResolvedDocument, variable: string): boolean {
  if (typeof document === "object" && !(document instanceof String) && isNode(document)) {
    const operations = document.definitions.filter((d) => d.kind === "OperationDefinition");
    const operation = operations.find((d) => resolved.operationName === null || d.name?.value === resolved.operationName);
    const definitions = (operation as { variableDefinitions?: readonly { variable?: { name?: { value?: unknown } } }[] } | undefined)?.variableDefinitions;
    if (definitions !== undefined) return definitions.some((d) => d.variable?.name?.value === variable);
  }
  if (resolved.query === null) return false;
  const definitions = tokensOf(resolved.query);
  if (definitions === null) return false;
  for (const tokens of definitions) {
    if (tokens[0] === "{") {
      // A query in shorthand has no name and no variables.
      if (resolved.operationName === null) return false;
      continue;
    }
    if (tokens[0] !== "query" && tokens[0] !== "mutation" && tokens[0] !== "subscription") continue;
    const named = tokens[1] !== undefined && tokens[1] !== "(" && tokens[1] !== "{" && tokens[1] !== "@" ? tokens[1] : null;
    if (resolved.operationName !== null && named !== resolved.operationName) continue;
    let i = named === null ? 1 : 2;
    if (tokens[i] !== "(") return false;
    // A variable definition's default value and directives are constants: every `$` before the closing parenthesis declares one.
    for (i++; i < tokens.length && tokens[i] !== ")"; i++) {
      if (tokens[i] === "$" && tokens[i + 1] === variable) return true;
    }
    return false;
  }
  return false;
}

/** The document's definitions, each as its tokens; null when it doesn't tokenize. */
function tokensOf(text: string): string[][] | null {
  const definitions: string[][] = [];
  let current: string[] = [];
  let depth = 0;
  let i = 0;
  const n = text.length;
  while (i < n) {
    const c = text[i]!;
    if (c === " " || c === "\t" || c === "\n" || c === "\r" || c === "," || c === "\uFEFF") {
      i++;
    } else if (c === "#") {
      while (i < n && text[i] !== "\n" && text[i] !== "\r") i++;
    } else if (c === "." && text.startsWith("...", i)) {
      current.push("...");
      i += 3;
    } else if (PUNCTUATORS.includes(c) && c !== ".") {
      if (c === "{") depth++;
      if (c === "}") depth--;
      current.push(c);
      i++;
      if (c === "}" && depth === 0) {
        definitions.push(current);
        current = [];
      }
    } else if (c === '"') {
      let token: string;
      if (text.startsWith('"""', i)) {
        const end = text.indexOf('"""', i + 3);
        if (end < 0) return null;
        token = JSON.stringify(text.slice(i + 3, end));
        i = end + 3;
      } else {
        let j = i + 1;
        while (j < n && text[j] !== '"') j += text[j] === "\\" ? 2 : 1;
        if (j >= n) return null;
        try {
          token = JSON.stringify(JSON.parse(text.slice(i, j + 1)) as string);
        } catch {
          token = text.slice(i, j + 1);
        }
        i = j + 1;
      }
      current.push(token);
    } else if (/[_A-Za-z0-9.+-]/.test(c)) {
      let j = i;
      while (j < n && /[_A-Za-z0-9.+-]/.test(text[j]!) && !(text[j] === "." && text.startsWith("...", j))) j++;
      current.push(text.slice(i, j));
      i = j;
    } else {
      return null;
    }
  }
  if (current.length > 0 || depth !== 0) return null;
  return definitions;
}

// ---------------------------------------------------------------------------------------------------------------------
// Printing a parsed document (the executable subset of GraphQL's syntax tree, as graphql-js and graphql.web build it)
// ---------------------------------------------------------------------------------------------------------------------

interface AstNode {
  readonly kind: string;
  readonly [key: string]: unknown;
}

function printDocument(document: AstNode): string {
  const definitions = document["definitions"] as readonly AstNode[];
  if (definitions.length === 0) throw new Error("empty");
  return definitions.map(printNode).join("\n\n");
}

function name(node: AstNode | undefined): string {
  const value = (node?.["name"] as { value?: unknown } | undefined)?.value;
  if (typeof value !== "string") throw new Error("name");
  return value;
}

function list(nodes: unknown, open: string, close: string, separator = ", "): string {
  const items = (nodes as readonly AstNode[] | undefined) ?? [];
  return items.length === 0 ? "" : open + items.map(printNode).join(separator) + close;
}

function directives(node: AstNode): string {
  const items = (node["directives"] as readonly AstNode[] | undefined) ?? [];
  return items.map((d) => " " + printNode(d)).join("");
}

function selectionSet(node: AstNode): string {
  const set = node["selectionSet"] as AstNode | undefined;
  if (!set) throw new Error("selectionSet");
  return printNode(set);
}

function printNode(node: AstNode): string {
  switch (node.kind) {
    case "OperationDefinition": {
      const operation = node["operation"] as string;
      const named = node["name"] ? " " + name(node) : "";
      return `${operation}${named}${list(node["variableDefinitions"], "(", ")")}${directives(node)} ${selectionSet(node)}`;
    }
    case "FragmentDefinition":
      return `fragment ${name(node)} on ${printNode(node["typeCondition"] as AstNode)}${directives(node)} ${selectionSet(node)}`;
    case "VariableDefinition": {
      const defaultValue = node["defaultValue"] ? " = " + printNode(node["defaultValue"] as AstNode) : "";
      return `${printNode(node["variable"] as AstNode)}: ${printNode(node["type"] as AstNode)}${defaultValue}${directives(node)}`;
    }
    case "SelectionSet":
      return "{ " + ((node["selections"] as readonly AstNode[]).map(printNode).join(" ") || "") + " }";
    case "Field": {
      const alias = node["alias"] ? `${(node["alias"] as { value: string }).value}: ` : "";
      const set = node["selectionSet"] ? " " + printNode(node["selectionSet"] as AstNode) : "";
      return `${alias}${name(node)}${list(node["arguments"], "(", ")")}${directives(node)}${set}`;
    }
    case "FragmentSpread":
      return `...${name(node)}${directives(node)}`;
    case "InlineFragment": {
      const on = node["typeCondition"] ? ` on ${printNode(node["typeCondition"] as AstNode)}` : "";
      return `...${on}${directives(node)} ${selectionSet(node)}`;
    }
    case "Argument":
    case "ObjectField":
      return `${name(node)}: ${printNode(node["value"] as AstNode)}`;
    case "Directive":
      return `@${name(node)}${list(node["arguments"], "(", ")")}`;
    case "Variable":
      return "$" + name(node);
    case "NamedType":
      return name(node);
    case "ListType":
      return `[${printNode(node["type"] as AstNode)}]`;
    case "NonNullType":
      return `${printNode(node["type"] as AstNode)}!`;
    case "IntValue":
    case "FloatValue":
    case "EnumValue":
      return String(node["value"]);
    case "StringValue":
      return JSON.stringify(node["value"]);
    case "BooleanValue":
      return node["value"] ? "true" : "false";
    case "NullValue":
      return "null";
    case "ListValue":
      return `[${((node["values"] as readonly AstNode[]) ?? []).map(printNode).join(", ")}]`;
    case "ObjectValue":
      return `{${((node["fields"] as readonly AstNode[]) ?? []).map(printNode).join(", ")}}`;
    default:
      throw new Error(`Can't print ${node.kind}`);
  }
}

/** The lowercase hex SHA-256 of a document's text: its trusted-document id, as the host computes it. */
export async function documentId(text: string): Promise<string> {
  const digest = await globalThis.crypto.subtle.digest("SHA-256", new TextEncoder().encode(text));
  return [...new Uint8Array(digest)].map((b) => b.toString(16).padStart(2, "0")).join("");
}

/** A request error's (or a non-JSON body's) AroniaError, from GraphQL's error shape. */
export function graphqlProblem(status: number, body: unknown, cacheTags: readonly string[]): AroniaError {
  const first = (typeof body === "object" && body !== null ? (body as { errors?: unknown }).errors : undefined) as readonly GraphQLError[] | undefined;
  const error = Array.isArray(first) ? first[0] : undefined;
  const restricted = error?.extensions?.code === "restricted";
  const errorStatus = error?.extensions?.status ?? status;
  // `restricted` is GraphQL's code for a restricted read; the problem's code follows its status (401 or 403).
  const code = restricted ? codeForStatus(errorStatus) : ((error?.extensions?.code as ProblemCode | undefined) ?? codeForStatus(status));
  const problem: ProblemDetails = {
    title: error?.message ?? `The GraphQL request failed with HTTP ${status}`,
    status: errorStatus,
    code,
    reason: error?.extensions?.reason ?? (error ? null : "badResponse"),
    detail: error?.message ?? null,
    hint: error?.extensions?.hint ?? null,
    fix: null,
    errors: [],
  };
  const visibility = error?.extensions?.["visibility"];
  if (restricted && visibility !== undefined) problem.extensions = { visibility };
  return problemError(problem, { cacheTags: [...cacheTags] });
}
