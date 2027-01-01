// Connects the host's extension config to the editor registry: `EditorRegistry.find(field)` stays the one place an
// editor is chosen, and this resolver gives it the named extension editor when one is registered, else the built-in.
import type { AdminExtensionConfig } from "../config.js";
import type { EditorRegistry } from "../editor/registry.js";
import { extensionEditorFor } from "./ExtensionFieldEditor.js";

const registries = new WeakMap<readonly AdminExtensionConfig[], EditorRegistry>();

/** The built-in registry with the host's extensions resolved when a field names one. */
export function registryForExtensions(base: EditorRegistry, extensions: readonly AdminExtensionConfig[]): EditorRegistry {
  if (extensions.length === 0) return base;
  const known = registries.get(extensions);
  if (known !== undefined) return known;
  const registry = base.withExtensionEditor((field, builtIn) => extensionEditorFor(field, builtIn, extensions));
  registries.set(extensions, registry);
  return registry;
}
