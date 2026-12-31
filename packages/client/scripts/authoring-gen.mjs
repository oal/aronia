// Generates src/authoring.gen.ts from the committed Authoring API OpenAPI document (docs/openapi/authoring.v1.json),
// which the server generates from the operation catalog: every operation's input and result type, and its route.
// One definition per operation: nothing here is written by hand. Run `pnpm --filter @aronia-cms/client gen:authoring`
// after the OpenAPI document changes; test/authoring.test.ts fails while the file is stale.
import { readFileSync, writeFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const here = dirname(fileURLToPath(import.meta.url));

/** Where the OpenAPI document and the generated module live. */
export const paths = {
  openapi: resolve(here, "../../../docs/openapi/authoring.v1.json"),
  output: resolve(here, "../src/authoring.gen.ts"),
};

const IDENTIFIER = /^[A-Za-z_$][A-Za-z0-9_$]*$/;

function typeName(operationId) {
  return operationId
    .split(".")
    .map((part) => part[0].toUpperCase() + part.slice(1))
    .join("");
}

function pointer(doc, ref) {
  if (!ref.startsWith("#/")) throw new Error(`Only local references are supported: ${ref}`);
  let node = doc;
  for (const raw of ref.slice(2).split("/")) {
    const key = raw.replaceAll("~1", "/").replaceAll("~0", "~");
    node = node?.[key];
    if (node === undefined) throw new Error(`Unresolved reference ${ref}`);
  }
  return node;
}

function literal(value) {
  return JSON.stringify(value);
}

function property(name) {
  return IDENTIFIER.test(name) ? name : literal(name);
}

/** A JSON Schema (as the server emits it) as a TypeScript type. Open values are JsonValue, never any or unknown. */
function toType(doc, schema, indent, depth = 0) {
  if (depth > 40) throw new Error("Schema nests too deeply");
  if (schema === true || schema === undefined || schema === null) return "JsonValue";
  if (schema === false) return "never";
  if (schema.$ref) {
    const match = /^#\/components\/schemas\/([^/]+)$/.exec(schema.$ref);
    return match ? match[1] : toType(doc, pointer(doc, schema.$ref), indent, depth + 1);
  }
  if (schema.const !== undefined) return literal(schema.const);
  const types = schema.type === undefined ? [] : Array.isArray(schema.type) ? schema.type : [schema.type];
  if (schema.enum) {
    const values = schema.enum.map(literal);
    if (types.includes("null") && !schema.enum.includes(null)) values.push("null");
    return values.join(" | ");
  }
  if (schema.oneOf || schema.anyOf) return (schema.oneOf ?? schema.anyOf).map((s) => toType(doc, s, indent, depth + 1)).join(" | ");
  if (schema.allOf) return schema.allOf.map((s) => toType(doc, s, indent, depth + 1)).join(" & ");
  if (types.length === 0) return "JsonValue";
  return types.map((t) => single(doc, schema, t, indent, depth)).join(" | ");
}

function single(doc, schema, type, indent, depth) {
  switch (type) {
    case "string":
      return "string";
    case "integer":
    case "number":
      return "number";
    case "boolean":
      return "boolean";
    case "null":
      return "null";
    case "array": {
      const item = schema.items === undefined ? "JsonValue" : toType(doc, schema.items, indent, depth + 1);
      return /^[A-Za-z0-9_]+$/.test(item) ? `${item}[]` : `(${item})[]`;
    }
    case "object":
      return object(doc, schema, indent, depth);
    default:
      throw new Error(`Unknown JSON Schema type ${type}`);
  }
}

function object(doc, schema, indent, depth) {
  const properties = Object.entries(schema.properties ?? {});
  const extra = schema.additionalProperties;
  if (properties.length === 0) {
    if (extra === false) return "{ [key: string]: never }";
    return `{ [key: string]: ${extra === undefined || extra === true ? "JsonValue" : toType(doc, extra, indent, depth + 1)} }`;
  }
  const required = new Set(schema.required ?? []);
  const inner = indent + "  ";
  const lines = properties.map(([name, value]) => {
    const doc_ = typeof value === "object" && value !== null && typeof value.description === "string" ? `${inner}/** ${value.description.replaceAll("*/", "* /")} */\n` : "";
    return `${doc_}${inner}${property(name)}${required.has(name) ? "" : "?"}: ${toType(doc, value, inner, depth + 1)};`;
  });
  if (extra !== undefined && extra !== false) {
    lines.push(`${inner}[key: string]: ${extra === true ? "JsonValue" : toType(doc, extra, inner, depth + 1)} | undefined;`);
  }
  return `{\n${lines.join("\n")}\n${indent}}`;
}

/** The generated module's text for an OpenAPI document. */
export function generate(doc) {
  const operations = [];
  for (const [path, methods] of Object.entries(doc.paths)) {
    for (const [method, op] of Object.entries(methods)) {
      const success = Object.keys(op.responses).find((s) => /^2\d\d$/.test(s));
      const params = (op.parameters ?? []).filter((p) => p.in === "path").map((p) => p.name);
      operations.push({
        id: op.operationId,
        name: typeName(op.operationId),
        method: method.toUpperCase(),
        path: path.replace(/^\//, ""),
        params,
        status: Number(success ?? 200),
        summary: op.summary ?? "",
        dryRun: op["x-aronia-dry-run"] === true,
        // A success that isn't JSON: a live event stream (live.stream), or the file itself (uploads.file), which the client returns as a Blob.
        stream: success !== undefined && op.responses[success].content !== undefined && op.responses[success].content["text/event-stream"] !== undefined,
        file: success !== undefined && op.responses[success].content !== undefined && op.responses[success].content["application/json"] === undefined && op.responses[success].content["text/event-stream"] === undefined,
      });
    }
  }
  operations.sort((a, b) => (a.id < b.id ? -1 : a.id > b.id ? 1 : 0));

  const out = [];
  out.push("// Generated by packages/client/scripts/authoring-gen.mjs from docs/openapi/authoring.v1.json (the operation catalog). Do not edit:");
  out.push("// run `pnpm --filter @aronia-cms/client gen:authoring` after the OpenAPI document changes.");
  out.push("/* eslint-disable */");
  out.push('import type { JsonValue } from "./errors.js";');
  out.push("");
  // {Name}Body is {Name}Input without the path's parameters (the request body's shape): the client sends the input.
  const schemas = Object.entries(doc.components.schemas).filter(([name]) => name !== "Problem" && !name.endsWith("Body"));
  for (const [name, schema] of schemas) {
    const type = toType(doc, schema, "");
    if (type.startsWith("{\n") && type.endsWith("\n}")) out.push(`export interface ${name} ${type}`);
    else out.push(`export type ${name} = ${type};`);
    out.push("");
  }
  out.push("/** Every Authoring API operation by name: its input and its result. */");
  out.push("export interface AuthoringOperations {");
  for (const op of operations) {
    out.push(`  /** ${op.summary.replaceAll("*/", "* /")} */`);
    out.push(`  ${literal(op.id)}: { input: ${op.name}Input; result: ${op.stream ? "Response" : op.file ? "Blob" : `${op.name}Result`} };`);
  }
  out.push("}");
  out.push("");
  out.push("/** An operation's name. */");
  out.push("export type AuthoringOperationName = keyof AuthoringOperations;");
  out.push("");
  out.push("/** How each operation is called over HTTP (relative to /api/authoring/v1): method, path, path parameters, success status. */");
  out.push("export const AUTHORING_ROUTES = {");
  for (const op of operations) {
    out.push(`  ${literal(op.id)}: { method: ${literal(op.method)}, path: ${literal(op.path)}, params: [${op.params.map(literal).join(", ")}], status: ${op.status}, dryRun: ${op.dryRun}, file: ${op.file}, stream: ${op.stream} },`);
  }
  out.push("} as const satisfies { [K in AuthoringOperationName]: AuthoringRoute };");
  out.push("");
  out.push("/** An operation's HTTP route. */");
  out.push("export interface AuthoringRoute {");
  out.push('  method: "GET" | "POST" | "PUT" | "PATCH" | "DELETE";');
  out.push("  path: string;");
  out.push("  params: readonly string[];");
  out.push("  status: number;");
  out.push("  dryRun: boolean;");
  out.push("  /** The response is a file (returned as a Blob), not JSON. */");
  out.push("  file: boolean;");
  out.push("  /** The response is a live server-sent event stream, read with the client's stream method. */");
  out.push("  stream: boolean;");
  out.push("}");
  out.push("");
  return out.join("\n");
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const doc = JSON.parse(readFileSync(paths.openapi, "utf8"));
  writeFileSync(paths.output, generate(doc));
  console.log(`Wrote ${paths.output}`);
}
