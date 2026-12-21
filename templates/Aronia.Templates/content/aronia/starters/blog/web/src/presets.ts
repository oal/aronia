import { presetsOf } from "@aronia-cms/client";
import { schema } from "./aronia.gen";

/** The model's presets by name, once for the app. */
export const presets = presetsOf(schema);
