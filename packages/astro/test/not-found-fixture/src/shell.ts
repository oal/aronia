import { defineShell } from "../../../dist/index.js";

export const shell = defineShell<any>()(({ q }) => ({ menu: q.singleton("menu", { key: "main" }) }));
