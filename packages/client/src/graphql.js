// GraphQL on the Query API (docs/spec/06-api.md#graphql, docs/spec/07-frontend.md#two-ways-to-query-one-engine): typed
// documents from gql.tada or GraphQL Codegen, sent by their trusted-document id in production and as text in development.
import { AroniaError, codeForStatus, problemError } from "./errors.js";
function isNode(document) {
    return "definitions" in document && Array.isArray(document.definitions);
}
const OPERATION_NAME = /(?:^|[^\w$])(?:query|mutation|subscription)\s+([_A-Za-z][_0-9A-Za-z]*)/;
/** The name of the (first) operation a document defines, or null. */
export function operationNameOf(document) {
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
export function documentText(document) {
    if (typeof document === "string" || document instanceof String)
        return String(document);
    if (!isNode(document))
        return null;
    const body = document.loc?.source?.body;
    if (typeof body === "string" && body.length > 0)
        return body;
    try {
        return printDocument(document);
    }
    catch {
        return null;
    }
}
/**
 * How a document is sent: an id it carries itself (`documentId`, `__meta__.hash`), or its operation's entry in the
 * trusted documents (id and text), with its own text when known (sent in development, compared with the entry's to tell
 * a stale documents module); a string's text otherwise (its id computed when needed).
 */
export function resolveDocument(document, documents) {
    const operationName = operationNameOf(document);
    const own = documentText(document);
    const carried = typeof document === "object" && !(document instanceof String)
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
export function sameDocument(a, b) {
    const x = definitionsOf(a);
    const y = definitionsOf(b);
    return x !== null && y !== null && x.length === y.length && x.every((d, i) => d === y[i]);
}
const PUNCTUATORS = "!$&()...:=@[]{}|";
/** The document's definitions as normalized token strings, sorted; null when it doesn't tokenize. */
function definitionsOf(text) {
    return tokensOf(text)?.map((tokens) => tokens.join(" ")).sort() ?? null;
}
/**
 * Whether the operation a document runs (the named one, else its first) declares the variable `$variable`: from a parsed
 * document's variable definitions, else from the text it is sent as. False when neither is known (a document that carries
 * only an id).
 */
export function declaresVariable(document, resolved, variable) {
    if (typeof document === "object" && !(document instanceof String) && isNode(document)) {
        const operations = document.definitions.filter((d) => d.kind === "OperationDefinition");
        const operation = operations.find((d) => resolved.operationName === null || d.name?.value === resolved.operationName);
        const definitions = operation?.variableDefinitions;
        if (definitions !== undefined)
            return definitions.some((d) => d.variable?.name?.value === variable);
    }
    if (resolved.query === null)
        return false;
    const definitions = tokensOf(resolved.query);
    if (definitions === null)
        return false;
    for (const tokens of definitions) {
        if (tokens[0] === "{") {
            // A query in shorthand has no name and no variables.
            if (resolved.operationName === null)
                return false;
            continue;
        }
        if (tokens[0] !== "query" && tokens[0] !== "mutation" && tokens[0] !== "subscription")
            continue;
        const named = tokens[1] !== undefined && tokens[1] !== "(" && tokens[1] !== "{" && tokens[1] !== "@" ? tokens[1] : null;
        if (resolved.operationName !== null && named !== resolved.operationName)
            continue;
        let i = named === null ? 1 : 2;
        if (tokens[i] !== "(")
            return false;
        // A variable definition's default value and directives are constants: every `$` before the closing parenthesis declares one.
        for (i++; i < tokens.length && tokens[i] !== ")"; i++) {
            if (tokens[i] === "$" && tokens[i + 1] === variable)
                return true;
        }
        return false;
    }
    return false;
}
/** The document's definitions, each as its tokens; null when it doesn't tokenize. */
function tokensOf(text) {
    const definitions = [];
    let current = [];
    let depth = 0;
    let i = 0;
    const n = text.length;
    while (i < n) {
        const c = text[i];
        if (c === " " || c === "\t" || c === "\n" || c === "\r" || c === "," || c === "\uFEFF") {
            i++;
        }
        else if (c === "#") {
            while (i < n && text[i] !== "\n" && text[i] !== "\r")
                i++;
        }
        else if (c === "." && text.startsWith("...", i)) {
            current.push("...");
            i += 3;
        }
        else if (PUNCTUATORS.includes(c) && c !== ".") {
            if (c === "{")
                depth++;
            if (c === "}")
                depth--;
            current.push(c);
            i++;
            if (c === "}" && depth === 0) {
                definitions.push(current);
                current = [];
            }
        }
        else if (c === '"') {
            let token;
            if (text.startsWith('"""', i)) {
                const end = text.indexOf('"""', i + 3);
                if (end < 0)
                    return null;
                token = JSON.stringify(text.slice(i + 3, end));
                i = end + 3;
            }
            else {
                let j = i + 1;
                while (j < n && text[j] !== '"')
                    j += text[j] === "\\" ? 2 : 1;
                if (j >= n)
                    return null;
                try {
                    token = JSON.stringify(JSON.parse(text.slice(i, j + 1)));
                }
                catch {
                    token = text.slice(i, j + 1);
                }
                i = j + 1;
            }
            current.push(token);
        }
        else if (/[_A-Za-z0-9.+-]/.test(c)) {
            let j = i;
            while (j < n && /[_A-Za-z0-9.+-]/.test(text[j]) && !(text[j] === "." && text.startsWith("...", j)))
                j++;
            current.push(text.slice(i, j));
            i = j;
        }
        else {
            return null;
        }
    }
    if (current.length > 0 || depth !== 0)
        return null;
    return definitions;
}
function printDocument(document) {
    const definitions = document["definitions"];
    if (definitions.length === 0)
        throw new Error("empty");
    return definitions.map(printNode).join("\n\n");
}
function name(node) {
    const value = node?.["name"]?.value;
    if (typeof value !== "string")
        throw new Error("name");
    return value;
}
function list(nodes, open, close, separator = ", ") {
    const items = nodes ?? [];
    return items.length === 0 ? "" : open + items.map(printNode).join(separator) + close;
}
function directives(node) {
    const items = node["directives"] ?? [];
    return items.map((d) => " " + printNode(d)).join("");
}
function selectionSet(node) {
    const set = node["selectionSet"];
    if (!set)
        throw new Error("selectionSet");
    return printNode(set);
}
function printNode(node) {
    switch (node.kind) {
        case "OperationDefinition": {
            const operation = node["operation"];
            const named = node["name"] ? " " + name(node) : "";
            return `${operation}${named}${list(node["variableDefinitions"], "(", ")")}${directives(node)} ${selectionSet(node)}`;
        }
        case "FragmentDefinition":
            return `fragment ${name(node)} on ${printNode(node["typeCondition"])}${directives(node)} ${selectionSet(node)}`;
        case "VariableDefinition": {
            const defaultValue = node["defaultValue"] ? " = " + printNode(node["defaultValue"]) : "";
            return `${printNode(node["variable"])}: ${printNode(node["type"])}${defaultValue}${directives(node)}`;
        }
        case "SelectionSet":
            return "{ " + (node["selections"].map(printNode).join(" ") || "") + " }";
        case "Field": {
            const alias = node["alias"] ? `${node["alias"].value}: ` : "";
            const set = node["selectionSet"] ? " " + printNode(node["selectionSet"]) : "";
            return `${alias}${name(node)}${list(node["arguments"], "(", ")")}${directives(node)}${set}`;
        }
        case "FragmentSpread":
            return `...${name(node)}${directives(node)}`;
        case "InlineFragment": {
            const on = node["typeCondition"] ? ` on ${printNode(node["typeCondition"])}` : "";
            return `...${on}${directives(node)} ${selectionSet(node)}`;
        }
        case "Argument":
        case "ObjectField":
            return `${name(node)}: ${printNode(node["value"])}`;
        case "Directive":
            return `@${name(node)}${list(node["arguments"], "(", ")")}`;
        case "Variable":
            return "$" + name(node);
        case "NamedType":
            return name(node);
        case "ListType":
            return `[${printNode(node["type"])}]`;
        case "NonNullType":
            return `${printNode(node["type"])}!`;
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
            return `[${(node["values"] ?? []).map(printNode).join(", ")}]`;
        case "ObjectValue":
            return `{${(node["fields"] ?? []).map(printNode).join(", ")}}`;
        default:
            throw new Error(`Can't print ${node.kind}`);
    }
}
/** The lowercase hex SHA-256 of a document's text: its trusted-document id, as the host computes it. */
export async function documentId(text) {
    const digest = await globalThis.crypto.subtle.digest("SHA-256", new TextEncoder().encode(text));
    return [...new Uint8Array(digest)].map((b) => b.toString(16).padStart(2, "0")).join("");
}
/** A request error's (or a non-JSON body's) AroniaError, from GraphQL's error shape. */
export function graphqlProblem(status, body, cacheTags) {
    const first = (typeof body === "object" && body !== null ? body.errors : undefined);
    const error = Array.isArray(first) ? first[0] : undefined;
    const restricted = error?.extensions?.code === "restricted";
    const errorStatus = error?.extensions?.status ?? status;
    // `restricted` is GraphQL's code for a restricted read; the problem's code follows its status (401 or 403).
    const code = restricted ? codeForStatus(errorStatus) : (error?.extensions?.code ?? codeForStatus(status));
    const problem = {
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
    if (restricted && visibility !== undefined)
        problem.extensions = { visibility };
    return problemError(problem, { cacheTags: [...cacheTags] });
}
//# sourceMappingURL=graphql.js.map