#!/usr/bin/env node
// Generates Aronia.Core's sort-key table (src/Aronia.Core/Sorting/SortTable.g.cs) from pinned
// Unicode 16.0.0 data: UnicodeData.txt for canonical decompositions, compatibility expansions of
// the Latin presentation ligatures and combining classes, and allkeys.txt (UCA/DUCET) for the
// collation weights of Latin, Greek, Cyrillic and common punctuation.
//
//   node scripts/sorting/generate.mjs             write the table from the committed data extract
//   node scripts/sorting/generate.mjs --check     fail if the table is stale (no network)
//   node scripts/sorting/generate.mjs --extract   re-fetch the pinned files, verify their SHA-256
//                                                 and rewrite the committed data extract
//
// The extract carries only the scalars and weights the table needs, so generation and the test
// that checks it run without the network. The Unicode data files are used under Unicode License
// V3 (src/Aronia.Core/Sorting/UNICODE-LICENSE.txt); the generated table repeats the notice and
// the package packs that file.
import { createHash } from "node:crypto";
import { readFileSync, writeFileSync, existsSync } from "node:fs";
import { resolve } from "node:path";

const root = resolve(import.meta.dirname, "../..");
const extractPath = resolve(import.meta.dirname, "unicode-16.0.0.txt");
const outputPath = resolve(root, "src/Aronia.Core/Sorting/SortTable.g.cs");
const licensePath = resolve(root, "src/Aronia.Core/Sorting/UNICODE-LICENSE.txt");

const pins = {
  unicodeData: {
    version: "16.0.0",
    url: "https://www.unicode.org/Public/16.0.0/ucd/UnicodeData.txt",
    sha256: "ff58e5823bd095166564a006e47d111130813dcf8bf234ef79fa51a870edb48f",
  },
  allkeys: {
    version: "16.0.0",
    url: "https://www.unicode.org/Public/UCA/16.0.0/allkeys.txt",
    sha256: "7b47769f4a95615ada83b6812dea1d2a76d74580b1e4d7af48d383eb902017f0",
  },
};

// The characters the table knows by name. Everything else gets an implicit weight after these,
// by code point. The ranges cover Latin, Greek, Cyrillic and the punctuation people put in
// titles; canonical decomposition targets are added to them below.
const ranges = [
  [0x0009, 0x000d],
  [0x0020, 0x052f],
  [0x0085, 0x0085],
  [0x1e00, 0x1eff],
  [0x1f00, 0x1fff],
  [0x2000, 0x206f],
  [0x20a0, 0x20cf],
  [0x2126, 0x2126],
  [0x212a, 0x212b],
  [0x2c60, 0x2c7f],
  [0xa640, 0xa69f],
  [0xa720, 0xa7ff],
  [0xab30, 0xab6f],
  [0x1c80, 0x1c8f],
  [0x2de0, 0x2dff],
  [0xfb00, 0xfb06],
];

const inRanges = (cp) => ranges.some(([a, b]) => cp >= a && cp <= b);
const hex = (cp) => cp.toString(16).toUpperCase().padStart(4, "0");
const sha256 = (text) => createHash("sha256").update(text).digest("hex");

function parseUnicodeData(text) {
  const chars = new Map();
  for (const line of text.split("\n")) {
    if (!line) continue;
    const f = line.split(";");
    const cp = parseInt(f[0], 16);
    const name = f[1];
    const cat = f[2];
    const ccc = parseInt(f[3], 10);
    const decomp = f[5] && !f[5].startsWith("<") ? f[5].split(" ").map((x) => parseInt(x, 16)) : [];
    const compat = f[5] && f[5].startsWith("<") ? f[5].slice(f[5].indexOf(">") + 1).trim().split(/\s+/).filter(Boolean).map((x) => parseInt(x, 16)) : [];
    chars.set(cp, { name, cat, ccc, decomp, compat, first: name.endsWith(", First>"), last: name.endsWith(", Last>") });
  }
  // Expand <..., First> .. <..., Last> ranges (Hangul syllables, CJK, Tangut): not in our
  // ranges, but give every code point one record so a range lookup is complete.
  for (const [cp, c] of [...chars].filter(([, c]) => c.first)) {
    const end = [...chars].find(([, x]) => x.last && x.name.split(",")[0] === c.name.split(",")[0])?.[0];
    if (end === undefined) continue;
    for (let x = cp + 1; x < end; x++) chars.set(x, { name: c.name, cat: c.cat, ccc: c.ccc, decomp: [], compat: [] });
  }
  return chars;
}

function parseAllkeys(text) {
  const ces = new Map();
  for (const raw of text.split("\n")) {
    const line = raw.split("#")[0].trim();
    if (!line || line.startsWith("@")) continue;
    const m = /^([0-9A-Fa-f ]+)\s*;\s*(.*)$/.exec(line);
    if (!m) continue;
    const cps = m[1].trim().split(/\s+/).map((x) => parseInt(x, 16));
    if (cps.length !== 1) continue;
    const els = [...m[2].matchAll(/\[[.*]([0-9A-Fa-f]+)\.([0-9A-Fa-f]+)\.([0-9A-Fa-f]+)\]/g)].map((x) => [
      parseInt(x[1], 16),
      parseInt(x[2], 16),
      parseInt(x[3], 16),
    ]);
    ces.set(cps[0], els);
  }
  return ces;
}

const nonzero = (ces) => ces && ces.some(([p, s, t]) => p !== 0 || (s !== 0 && s !== 0x20) || t !== 0);

function extract() {
  const download = async (pin) => {
    const response = await fetch(pin.url);
    if (!response.ok) throw new Error(`${pin.url} answered ${response.status}`);
    const bytes = new Uint8Array(await response.arrayBuffer());
    const got = createHash("sha256").update(bytes).digest("hex");
    if (got !== pin.sha256) throw new Error(`${pin.url} has SHA-256 ${got}, not ${pin.sha256}`);
    return new TextDecoder("utf-8", { fatal: true }).decode(bytes);
  };
  const run = async () => {
    const unicodeData = parseUnicodeData(await download(pins.unicodeData));
    const ces = parseAllkeys(await download(pins.allkeys));
    const included = new Set();
    for (const [a, b] of ranges) {
      for (let cp = a; cp <= b; cp++) {
        const u = unicodeData.get(cp);
        const k = ces.get(cp);
        if ((u && (u.decomp.length > 0 || u.ccc > 0)) || nonzero(k)) included.add(cp);
      }
    }
    const queue = [...included];
    while (queue.length > 0) {
      const cp = queue.pop();
      for (const x of unicodeData.get(cp)?.decomp ?? []) {
        if (!included.has(x)) {
          included.add(x);
          queue.push(x);
        }
      }
    }
    const sorted = [...included].sort((a, b) => a - b);
    // Fully ignorable characters: DUCET gives them nothing at any level, so the key emits
    // nothing for them and they don't count towards the cut (including non-BMP variation selectors).
    const ignorable = [...ces.entries()].filter(([, els]) => !nonzero(els)).map(([cp]) => cp).sort((a, b) => a - b);
    // The six Latin presentation ligatures expand to their compatibility letters (recursively, so
    // long s becomes s): the key gives them the letters' exact weight.
    const compatLetters = (cp, seen = new Set()) => {
      const u = unicodeData.get(cp);
      if (!u || u.compat.length === 0) return [cp];
      if (seen.has(cp)) throw new Error(`Cyclic compatibility decomposition at U+${hex(cp)}`);
      const next = new Set(seen);
      next.add(cp);
      return u.compat.flatMap((x) => compatLetters(x, next));
    };
    const lines = [
      "# aronia sort-key data extract",
      `# UnicodeData ${pins.unicodeData.version} ${pins.unicodeData.url} sha256:${pins.unicodeData.sha256}`,
      `# allkeys ${pins.allkeys.version} ${pins.allkeys.url} sha256:${pins.allkeys.sha256}`,
      "# Unicode data files, copyright © 2024 Unicode, Inc., used under Unicode License V3",
      "# (src/Aronia.Core/Sorting/UNICODE-LICENSE.txt). Regenerate with --extract; do not edit.",
    ];
    for (const cp of ignorable) {
      lines.push(`I ${hex(cp)}`);
    }
    for (const cp of sorted) {
      const u = unicodeData.get(cp);
      const ccc = u?.ccc ?? 0;
      const cat = u?.cat ?? "Cn";
      if (u || nonzero(ces.get(cp))) {
        lines.push(`U ${hex(cp)} ${ccc} ${cat}${u?.decomp.length ? " " + u.decomp.map(hex).join(" ") : ""}`);
      }
      const k = ces.get(cp);
      if (nonzero(k)) {
        lines.push(`K ${hex(cp)} ${k.map(([p, s, t]) => `${p.toString(16).toUpperCase().padStart(4, "0")}:${s.toString(16).toUpperCase().padStart(4, "0")}:${t.toString(16).toUpperCase().padStart(4, "0")}`).join(" ")}`);
      }
      if (cp >= 0xfb00 && cp <= 0xfb06) {
        lines.push(`L ${hex(cp)} ${compatLetters(cp).map(hex).join(" ")}`);
      }
    }
    writeFileSync(extractPath, lines.join("\n") + "\n");
    console.log(`Wrote ${extractPath} (${sorted.length} scalars, ${Buffer.byteLength(lines.join("\n"))} bytes).`);
  };
  return run();
}

function parseExtract() {
  if (!existsSync(extractPath)) throw new Error(`${extractPath} is missing; run with --extract (needs the network).`);
  const chars = new Map();
  const ces = new Map();
  const ignorable = new Set();
  const ligatures = new Map();
  for (const raw of readFileSync(extractPath, "utf8").split("\n")) {
    if (!raw || raw.startsWith("#")) continue;
    const f = raw.split(" ");
    if (f[0] === "U") {
      chars.set(parseInt(f[1], 16), {
        ccc: parseInt(f[2], 10),
        cat: f[3],
        decomp: f.slice(4).map((x) => parseInt(x, 16)),
      });
    } else if (f[0] === "K") {
      ces.set(parseInt(f[1], 16), f.slice(2).map((x) => x.split(":").map((y) => parseInt(y, 16))));
    } else if (f[0] === "I") {
      ignorable.add(parseInt(f[1], 16));
    } else if (f[0] === "L") {
      ligatures.set(parseInt(f[1], 16), f.slice(2).map((x) => parseInt(x, 16)));
    }
  }
  return { chars, ces, ignorable, ligatures };
}

// The key alphabet: printable ASCII above the part separator '!', leaving out the single quote
// and backslash so a key is easy to put in JSON, SQL or a shell. Its ASCII order is the weight
// order. 90 characters: enough for a prefix-free primary coding.
const ALPHABET = [...Array(0x7f - 0x23).keys()].map((i) => String.fromCharCode(0x23 + i)).filter((c) => c !== "'" && c !== "\\").join("");

function buildTable() {
  const { chars, ces, ignorable, ligatures } = parseExtract();
  const nfdOf = (cp, seen = new Set()) => {
    const u = chars.get(cp);
    if (!u || u.decomp.length === 0) return [cp];
    if (seen.has(cp)) throw new Error(`Cyclic decomposition at U+${hex(cp)}`);
    const next = new Set(seen);
    next.add(cp);
    return u.decomp.flatMap((x) => nfdOf(x, next));
  };
  const ceOf = (cp) => ces.get(cp) ?? [];
  const ceOfRecord = (cp) => ligatures.has(cp) ? ligatures.get(cp).flatMap((x) => ceOf(x)) : ceOf(cp);
  const allCps = [...chars.keys()].sort((a, b) => a - b);
  for (const cp of allCps) {
    for (const x of nfdOf(cp)) if (x > 0xffff) throw new Error(`Non-BMP scalar U+${x.toString(16)} in the table`);
  }

  // The raw primary weight of a base character.
  const rawPrimary = (char) => ceOf(char.codePointAt(0)).find(([p]) => p !== 0)?.[0];
  const rawWeights = new Set();
  const rawSecondary = new Set();
  const rawTertiary = new Set();
  for (const cp of allCps) {
    if (nfdOf(cp).length > 1) continue; // its decomposed scalars carry the weights
    for (const [p, s, t] of ceOfRecord(cp)) {
      if (p !== 0) rawWeights.add(p);
      if (s !== 0) rawSecondary.add(s);
      if (t !== 0) rawTertiary.add(t);
    }
  }
  const raw = (c) => rawPrimary(c);
  const [digit0, t, u, z, thorn] = ["0", "t", "u", "z", "þ"].map(raw);
  if ([digit0, t, u, z, thorn].some((x) => x === undefined)) throw new Error("A required anchor is missing from allkeys");
  // Synthetic primary weights, each between two existing integer weights (or just after one).
  const synthetic = {
    NumStart: digit0 - 0.5,
    NordicThorn: t + 0.5,
    NbAe: z + 0.1,
    NbO: z + 0.2,
    NbA: z + 0.3,
    SvA: thorn + 0.1,
    SvAe: thorn + 0.2,
    SvO: thorn + 0.3,
  };
  const allPrimaryKeys = new Set([...rawWeights, ...Object.values(synthetic)]);
  const maxRaw = Math.max(...allPrimaryKeys);
  synthetic.UnknownStart = maxRaw + 10;
  allPrimaryKeys.add(synthetic.UnknownStart);
  const primaryKeys = [...allPrimaryKeys].sort((a, b) => a - b);
  const primaryRank = new Map(primaryKeys.map((k, i) => [k, i]));
  const primaryOfRaw = (p) => primaryRank.get(p);
  const primaryOfSynthetic = (name) => primaryRank.get(synthetic[name]);

  const secondaryValues = [...rawSecondary].sort((a, b) => a - b);
  const tertiaryValues = [...rawTertiary].sort((a, b) => a - b);
  if (!rawSecondary.has(0x20)) throw new Error("The DUCET secondary default 0x0020 is missing");
  if (secondaryValues.length > ALPHABET.length) throw new Error(`Too many secondary weights: ${secondaryValues.length}`);
  if (tertiaryValues.length > ALPHABET.length) throw new Error(`Too many tertiary weights: ${tertiaryValues.length}`);
  const secondaryRank = new Map(secondaryValues.map((v, i) => [v, i]));
  const tertiaryRank = new Map(tertiaryValues.map((v, i) => [v, i]));

  // Primary coding: a-z are one character; every other weight is two characters whose first
  // character is never one used for a single character. That keeps the code prefix-free and
  // order-preserving (all codes compare in weight order as concatenated streams).
  const letters = "abcdefghijklmnopqrstuvwxyz";
  const letterRanks = [...letters].map((c) => primaryOfRaw(raw(c)));
  if (letterRanks.some((r) => r === undefined)) throw new Error("A Latin letter has no primary weight");
  if (letterRanks.some((r, i) => i > 0 && r <= letterRanks[i - 1])) throw new Error("a-z are not in increasing primary order");
  const M = ALPHABET.length;
  const first = new Uint8Array(primaryKeys.length);
  const second = new Uint8Array(primaryKeys.length);
  let ai = 0;
  const allocate = (from, to) => {
    // Ranks [from, to) get two-character codes.
    const count = to - from;
    const prefixes = Math.ceil(count / M);
    if (ai + prefixes > M) throw new Error(`Primary code alphabet exhausted (${ai + prefixes} > ${M})`);
    for (let k = 0; k < count; k++) {
      first[from + k] = ALPHABET.charCodeAt(ai + Math.floor(k / M));
      second[from + k] = ALPHABET.charCodeAt(k % M);
    }
    ai += prefixes;
  };
  let prev = 0;
  for (let i = 0; i < letterRanks.length; i++) {
    const li = letterRanks[i];
    allocate(prev, li);
    if (ai >= M) throw new Error("Primary code alphabet exhausted at a letter");
    first[li] = ALPHABET.charCodeAt(ai);
    second[li] = 0;
    ai++;
    prev = li + 1;
  }
  allocate(prev, primaryKeys.length);
  // Verify the code is strictly ordered and prefix-free.
  const codes = primaryKeys.map((_, i) => second[i] === 0 ? String.fromCharCode(first[i]) : String.fromCharCode(first[i], second[i]));
  for (let i = 1; i < codes.length; i++) {
    if (!(codes[i - 1] < codes[i])) throw new Error(`Primary codes not increasing at rank ${i}: ${codes[i - 1]} vs ${codes[i]}`);
  }
  for (const c of codes) {
    if (c.length === 1 && codes.some((x) => x.length > 1 && x.startsWith(c))) throw new Error(`Primary code ${c} is a prefix of a longer code`);
  }

  // Rank 0 is the "no primary" marker in a packed collation element, so stored primary ranks
  // start at 1 and PrimaryFirst/PrimarySecond carry a dummy slot at index 0.
  const syntheticRanks = Object.fromEntries(Object.keys(synthetic).map((name) => [name, primaryOfSynthetic(name) + 1]));
  const yRank = primaryOfRaw(raw("y")) + 1;
  const variantSecondary = secondaryRank.get(0x11e);
  if (variantSecondary === undefined) throw new Error("The DUCET variant secondary 0x011E is missing");
  const lowerTertiary = tertiaryRank.get(rawTertiaryTertiary("a"));
  const upperTertiary = tertiaryRank.get(rawTertiaryTertiary("A"));
  function rawTertiaryTertiary(c) {
    const entry = ceOf(c.codePointAt(0)).find(([p]) => p !== 0);
    if (!entry) throw new Error(`No collation element for ${c}`);
    return entry[2];
  }
  if (lowerTertiary === undefined || upperTertiary === undefined) throw new Error("Lower/upper tertiary anchors missing");

  // Table records for every scalar that does something.
  const records = [];
  const nfdData = [];
  const ceData = [];
  for (const cp of allCps) {
    if (ignorable.has(cp)) continue;
    const u = chars.get(cp);
    const nfd = nfdOf(cp);
    const hasDecomp = nfd.length > 1;
    const els = hasDecomp ? [] : ceOfRecord(cp);
    if (!hasDecomp && els.length === 0 && (u?.ccc ?? 0) === 0) continue;
    const nfdOffset = nfdData.length;
    if (hasDecomp) nfdData.push(...nfd);
    const ceOffset = ceData.length;
    for (const [p, s, t] of els) {
      const pr = p === 0 ? 0 : primaryOfRaw(p) + 1;
      const sr = s === 0 ? 0 : secondaryRank.get(s) + 1;
      const tr = t === 0 ? 0 : tertiaryRank.get(t) + 1;
      if (pr === undefined && p !== 0) throw new Error(`Raw primary ${p} missing from U+${hex(cp)}`);
      ceData.push(pr | (sr << 12) | (tr << 18));
    }
    records.push({
      cp,
      nfd,
      nfdOffset: hasDecomp ? nfdOffset : 0,
      nfdLength: hasDecomp ? nfd.length : 0,
      ccc: u?.ccc ?? 0,
      ceOffset,
      ceLength: els.length,
    });
  }
  if (nfdData.length > 0xffff) throw new Error(`NFD data too large: ${nfdData.length}`);
  if (ceData.length > 0xffff) throw new Error(`CE data too large: ${ceData.length}`);
  if (records.length > 0xffff) throw new Error("Too many records");
  if (records.some((r) => r.nfdLength > 255 || r.ceLength > 255)) throw new Error("Record length > 255");
  const ignorableStarts = [];
  const ignorableEnds = [];
  for (const cp of [...ignorable].sort((a, b) => a - b)) {
    if (ignorableEnds.length > 0 && ignorableEnds.at(-1) + 1 === cp) {
      ignorableEnds[ignorableEnds.length - 1] = cp;
    } else {
      ignorableStarts.push(cp);
      ignorableEnds.push(cp);
    }
  }

  const license = readFileSync(licensePath, "utf8").trimEnd();
  const bytes = (arr, perLine = 24) => {
    const out = [];
    for (let i = 0; i < arr.length; i += perLine) out.push("        " + arr.slice(i, i + perLine).join(", ") + ",");
    return out.join("\n");
  };
  const ushorts = (arr, perLine = 16) => {
    const out = [];
    for (let i = 0; i < arr.length; i += perLine) out.push("        " + arr.slice(i, i + perLine).join(", ") + ",");
    return out.join("\n");
  };
  const uints = (arr, perLine = 12) => {
    const out = [];
    for (let i = 0; i < arr.length; i += perLine) out.push("        " + arr.slice(i, i + perLine).map((x) => "0x" + x.toString(16) + "u").join(", ") + ",");
    return out.join("\n");
  };
  const lines = [
    "// <auto-generated/>",
    "// Generated by scripts/sorting/generate.mjs from UnicodeData 16.0.0 and UCA allkeys 16.0.0.",
    "// Do not edit; run the script (or its --check mode) instead.",
    "//",
    ...license.split("\n").map((line) => line ? "// " + line : "//"),
    "",
    "namespace Aronia.Content;",
    "",
    "/// <summary>The generated weights and decompositions behind <see cref=\"SortKeys\"/>.</summary>",
    "internal static class SortTable",
    "{",
    `    internal const string Alphabet = "${ALPHABET}";`,
    `    internal const int TertiaryCount = ${tertiaryValues.length};`,
    `    internal const int SecondaryVariant = ${variantSecondary};`,
    `    internal const int TertiaryLower = ${lowerTertiary};`,
    `    internal const int TertiaryUpper = ${upperTertiary};`,
    `    internal const int PrimaryY = ${yRank};`,
    ...Object.entries(syntheticRanks).map(([name, rank]) => `    internal const int Primary${name} = ${rank};`),
    "",
    "    internal static readonly byte[] PrimaryFirst =",
    "    [",
    bytes([0, ...first]),
    "    ];",
    "",
    "    internal static readonly byte[] PrimarySecond =",
    "    [",
    bytes([0, ...second]),
    "    ];",
    "",
    "    internal static readonly ushort[] Cps =",
    "    [",
    ushorts(records.map((r) => r.cp)),
    "    ];",
    "",
    "    internal static readonly byte[] Ccc =",
    "    [",
    bytes(records.map((r) => r.ccc)),
    "    ];",
    "",
    "    internal static readonly ushort[] NfdOffset =",
    "    [",
    ushorts(records.map((r) => r.nfdOffset)),
    "    ];",
    "",
    "    internal static readonly byte[] NfdLength =",
    "    [",
    bytes(records.map((r) => r.nfdLength)),
    "    ];",
    "",
    "    internal static readonly ushort[] NfdData =",
    "    [",
    ushorts(nfdData),
    "    ];",
    "",
    "    internal static readonly ushort[] CeOffset =",
    "    [",
    ushorts(records.map((r) => r.ceOffset)),
    "    ];",
    "",
    "    internal static readonly byte[] CeLength =",
    "    [",
    bytes(records.map((r) => r.ceLength)),
    "    ];",
    "",
    "    internal static readonly uint[] CeData =",
    "    [",
    uints(ceData),
    "    ];",
    "",
    "    internal static readonly int[] IgnorableStart =",
    "    [",
    ...(() => {
      const out = [];
      for (let i = 0; i < ignorableStarts.length; i += 10) out.push("        " + ignorableStarts.slice(i, i + 10).join(", ") + ",");
      return out;
    })(),
    "    ];",
    "",
    "    internal static readonly int[] IgnorableEnd =",
    "    [",
    ...(() => {
      const out = [];
      for (let i = 0; i < ignorableEnds.length; i += 10) out.push("        " + ignorableEnds.slice(i, i + 10).join(", ") + ",");
      return out;
    })(),
    "    ];",
    "}",
    "",
  ];
  return {
    source: lines.join("\n"),
    stats: {
      scalars: records.length,
      primaryKeys: primaryKeys.length,
      secondaryWeights: secondaryValues.length,
      tertiaryWeights: tertiaryValues.length,
      alphabet: M,
      alphabetUsed: ai,
      nfdValues: nfdData.length,
      ceValues: ceData.length,
      ignorableRanges: ignorableStarts.length,
      bytes: Buffer.byteLength(lines.join("\n")),
    },
  };
}

const args = process.argv.slice(2);
if (args.includes("--extract")) {
  await extract();
} else {
  const table = buildTable();
  if (args.includes("--check")) {
    const current = existsSync(outputPath) ? readFileSync(outputPath, "utf8") : "";
    if (current !== table.source) {
      console.error("src/Aronia.Core/Sorting/SortTable.g.cs is stale. Run: node scripts/sorting/generate.mjs");
      process.exit(1);
    }
    console.log(`SortTable.g.cs is current (${table.stats.scalars} scalars, ${table.stats.bytes} bytes).`);
  } else {
    writeFileSync(outputPath, table.source);
    console.log(`Wrote ${outputPath}: ${JSON.stringify(table.stats)}`);
  }
}
