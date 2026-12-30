import { AroniaError, type JsonValue, type ProblemCode } from "./errors.js";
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
    readonly definitions: readonly {
        readonly kind: string;
        readonly name?: {
            readonly value: string;
        } | undefined;
    }[];
}
/**
 * A GraphQL document the client can send: a parsed one, its text (a string, or GraphQL Codegen's `TypedDocumentString`),
 * or one that names its trusted document itself (gql.tada's `graphql.persisted`, GraphQL Codegen's persisted documents).
 */
export type GraphQLDocument<TResult, TVariables> = DocumentDecoration<TResult, TVariables> & (DocumentNodeLike | string | String | {
    readonly documentId: string;
} | {
    readonly __meta__?: {
        readonly hash?: string;
    };
});
/** One trusted document: its id (the SHA-256 of its text) and its text. */
export interface TrustedDocument {
    readonly id: string;
    readonly query: string;
}
/** The trusted documents `aronia codegen --graphql-documents` writes (`aronia.documents.gen.ts`), by operation name. */
export type TrustedDocuments = {
    readonly [operation: string]: TrustedDocument;
};
/** A GraphQL error: a root field's problem (with its path) or the request's, with the problem's code, reason and hint. */
export interface GraphQLError {
    readonly message: string;
    readonly locations?: readonly {
        readonly line: number;
        readonly column: number;
    }[];
    readonly path?: readonly (string | number)[];
    readonly extensions?: {
        /** The problem's code; `restricted` for a restricted read (docs/spec/09-security.md#visibility). */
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
export type VariablesArgument<TVariables> = TVariables extends {
    readonly [key: string]: never;
} ? [variables?: TVariables] : {} extends TVariables ? [variables?: TVariables] : [variables: TVariables];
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
/** The name of the (first) operation a document defines, or null. */
export declare function operationNameOf<R, V>(document: GraphQLDocument<R, V>): string | null;
/**
 * A document's own text: a string's, a parsed document's source (`loc.source.body`, which graphql-js keeps) or, for a
 * parsed document without it (gql.tada keeps none for operations), the document printed from its syntax tree. Null for
 * a document that carries only names (no selection sets), or only an id.
 */
export declare function documentText<R, V>(document: GraphQLDocument<R, V>): string | null;
/**
 * How a document is sent: an id it carries itself (`documentId`, `__meta__.hash`), or its operation's entry in the
 * trusted documents (id and text), with its own text when known (sent in development, compared with the entry's to tell
 * a stale documents module); a string's text otherwise (its id computed when needed).
 */
export declare function resolveDocument<R, V>(document: GraphQLDocument<R, V>, documents: TrustedDocuments | undefined): ResolvedDocument;
/** Whether two document texts are the same document, as far as running it goes. */
export declare function sameDocument(a: string, b: string): boolean;
/**
 * Whether the operation a document runs (the named one, else its first) declares the variable `$variable`: from a parsed
 * document's variable definitions, else from the text it is sent as. False when neither is known (a document that carries
 * only an id).
 */
export declare function declaresVariable<R, V>(document: GraphQLDocument<R, V>, resolved: ResolvedDocument, variable: string): boolean;
/** The lowercase hex SHA-256 of a document's text: its trusted-document id, as the host computes it. */
export declare function documentId(text: string): Promise<string>;
/** A request error's (or a non-JSON body's) AroniaError, from GraphQL's error shape. */
export declare function graphqlProblem(status: number, body: unknown, cacheTags: readonly string[]): AroniaError;
