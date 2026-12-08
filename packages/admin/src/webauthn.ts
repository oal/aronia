// Registering a passkey from the settings page: the creation options passkeys.beginRegistration returns go to
// navigator.credentials.create through the browser's own JSON parsing (WebAuthn level 3, as the host's sign-in pages
// do), and the credential goes back as its JSON for passkeys.register.
import type { JsonValue } from "@aronia-cms/client";
import type { I18n } from "./i18n/i18n.js";

/** Whether this browser can register a passkey here. */
export function passkeysSupported(): boolean {
  return typeof window !== "undefined" && typeof window.PublicKeyCredential !== "undefined" && typeof PublicKeyCredential.parseCreationOptionsFromJSON === "function";
}

/** The browser finished the ceremony without a credential: nothing was made. */
export class NoPasskeyError extends Error {
  constructor() {
    super("The browser returned no passkey.");
    this.name = "NoPasskeyError";
  }
}

/** Asks the browser (and the person) for a new passkey with these options; resolves to the credential's JSON. */
export async function createPasskey(options: { [key: string]: JsonValue }): Promise<string> {
  const publicKey = PublicKeyCredential.parseCreationOptionsFromJSON(options as unknown as PublicKeyCredentialCreationOptionsJSON);
  const credential = await navigator.credentials.create({ publicKey });
  if (credential === null) throw new NoPasskeyError();
  return JSON.stringify(credential);
}

/** What a failed ceremony means to the person. */
export function ceremonyMessage(error: unknown, { t }: Pick<I18n, "t">): string {
  if (error instanceof DOMException && error.name === "NotAllowedError") return t("passkeys.ceremony.cancelled");
  if (error instanceof DOMException && error.name === "InvalidStateError") return t("passkeys.ceremony.exists");
  if (error instanceof NoPasskeyError) return t("passkeys.ceremony.none");
  return error instanceof Error ? error.message : String(error);
}
