// The typed query builder's types and its wire forms (docs/spec/07-frontend.md#the-client-and-the-typed-query-builder,
// docs/spec/06-api.md#paging-selection-filtering). Everything here is typed by the generated `Schema`: `select`
// narrows the result, `where` takes only `[Filterable]` fields with their kind's operators, and `sort` only
// `[Sortable]` and system fields.
/**
 * A typed `select` in the compact wire syntax (`heading,author{name},hero:card,sections{...hero{headline}}`), with
 * keys sorted so equal selections give equal URLs (one CDN entry). Field kinds come from the generated `schema`.
 */
export function compileSelect(schema, types, select) {
    if (!schema?.types) {
        throw new TypeError("A typed select needs the generated schema: pass `schema` to createClient.");
    }
    const info = schema;
    const fieldsOf = (keys) => {
        const merged = {};
        for (const key of keys) {
            const fields = (info.types?.[key]?.fields ?? info.objects?.[key]?.fields);
            if (!fields)
                throw new TypeError(`The schema has no type or object '${key}'.`);
            Object.assign(merged, fields);
        }
        return merged;
    };
    const compile = (owners, selection) => {
        const fields = fieldsOf(owners);
        const parts = [];
        if (selection["*"] === true)
            parts.push("*");
        if (selection["sys"] === true && !("sys" in fields))
            parts.push("sys");
        for (const key of Object.keys(selection).sort()) {
            const value = selection[key];
            if (key === "*" || (key === "sys" && !("sys" in fields)) || value === undefined || value === false)
                continue;
            if (key.startsWith("...")) {
                // A per-type fragment at an entry's level: what else to select for entries of that type.
                const type = key.slice(3);
                if (!owners.includes(type))
                    throw new TypeError(`'${key}': ${type} isn't one of ${owners.join(", ")}.`);
                if (value === true || Array.isArray(value))
                    throw new TypeError(`'${key}' takes a selection.`);
                parts.push(`...${type}{${compile([type], value)}}`);
                continue;
            }
            const field = fields[key];
            if (!field)
                throw new TypeError(`'${key}' isn't a field of ${owners.join(" or ")}.`);
            if (value === true) {
                parts.push(key);
                continue;
            }
            if (Array.isArray(value))
                throw new TypeError(`'${key}' takes true or a selection, not a list.`);
            const inner = value;
            switch (field.kind) {
                case "asset": {
                    const presets = Array.isArray(inner["preset"]) ? [...inner["preset"]].sort() : [];
                    const rest = Object.fromEntries(Object.entries(inner).filter(([k]) => k !== "preset"));
                    const sub = Object.keys(rest).length > 0 ? `{${compile(field.targets ?? [], rest)}}` : "";
                    parts.push(key + presets.map((p) => `:${p}`).join("") + sub);
                    break;
                }
                case "ref":
                case "refs":
                    parts.push(`${key}{${compile(field.targets ?? [], inner)}}`);
                    break;
                case "component":
                case "components":
                case "richText": {
                    // Per component type, `true` or its fields; `"*"` keeps the types not named whole.
                    const allowed = field.components ?? [];
                    if (field.kind === "richText" && allowed.length === 0) {
                        throw new TypeError(`'${key}' embeds no components, so it can only be selected whole: use true.`);
                    }
                    const fragments = Object.keys(inner)
                        .sort()
                        .filter((type) => type !== "*" && inner[type] !== undefined && inner[type] !== false)
                        .map((type) => {
                        if (allowed.length > 0 && !allowed.includes(type))
                            throw new TypeError(`'${key}': ${type} isn't a component type it allows (${allowed.join(", ")}).`);
                        const sub = inner[type];
                        if (Array.isArray(sub))
                            throw new TypeError(`'${key}': ${type} takes true or a selection, not a list.`);
                        return `...${type}{${sub === true ? "*" : compile([type], sub)}}`;
                    });
                    parts.push(`${key}{${[...(inner["*"] === true ? ["*"] : []), ...fragments].join(",")}}`);
                    break;
                }
                case "object":
                case "objects":
                    parts.push(`${key}{${compile([field.object ?? ""], inner)}}`);
                    break;
                default:
                    throw new TypeError(`'${key}' (${field.kind}) can only be selected whole: use true.`);
            }
        }
        return parts.join(",");
    };
    return compile(types, select);
}
/** A batch in its canonical form: JSON with object keys sorted and no insignificant whitespace (equal batches, one URL). */
export function canonicalJson(value) {
    if (Array.isArray(value))
        return `[${value.map(canonicalJson).join(",")}]`;
    if (value !== null && typeof value === "object") {
        const entries = Object.entries(value)
            .filter(([, v]) => v !== undefined)
            .sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0));
        return `{${entries.map(([k, v]) => `${JSON.stringify(k)}:${canonicalJson(v)}`).join(",")}}`;
    }
    return JSON.stringify(value);
}
//# sourceMappingURL=query.js.map