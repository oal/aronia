/** Where the OpenAPI document and the generated module live. */
export declare const paths: { openapi: string; output: string };

/** The generated module's text for an OpenAPI document (parsed JSON). */
export declare function generate(doc: object): string;
