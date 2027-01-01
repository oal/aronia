/**
 * The version of the admin extension API this package was built with. An extension's `extension.json`
 * carries it, and the admin refuses an extension built for another version (ADR 0046).
 */
export const ADMIN_EXTENSIONS_API_VERSION = 1 as const;

export type AdminExtensionsApiVersion = typeof ADMIN_EXTENSIONS_API_VERSION;
