import esbuild from "esbuild";
import { cpSync, existsSync, mkdirSync, rmSync, readdirSync, readFileSync, writeFileSync } from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const srcRoot = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(srcRoot, "..", "..");
const outDir = path.resolve(srcRoot, "..", "browser-extension-mv3");
const publicDir = path.join(srcRoot, "public");
const iconsSrcDir = path.join(repoRoot, "assets", "icon");

if (existsSync(outDir)) {
  for (const entry of readdirSync(outDir)) rmSync(path.join(outDir, entry), { recursive: true, force: true });
} else {
  mkdirSync(outDir, { recursive: true });
}

cpSync(publicDir, outDir, { recursive: true });
const iconsDest = path.join(outDir, "icons");
mkdirSync(iconsDest, { recursive: true });
for (const size of [16, 32, 48, 128]) {
  const src = path.join(iconsSrcDir, `icon-${size}.png`);
  if (existsSync(src)) cpSync(src, path.join(iconsDest, `icon-${size}.png`));
}

const pkg = JSON.parse(readFileSync(path.join(srcRoot, "package.json"), "utf8"));
const manifestPath = path.join(outDir, "manifest.json");
const manifest = JSON.parse(readFileSync(manifestPath, "utf8"));
manifest.version = pkg.version;
writeFileSync(manifestPath, JSON.stringify(manifest, null, 2) + "\n", "utf8");
const deps = Object.entries(pkg.dependencies ?? {}).map(([k, v]) => `- ${k} (${v})`).join("\n");
writeFileSync(
  path.join(outDir, "THIRD-PARTY-NOTICES.txt"),
  `Fufucode Browser Extension MV3 - Third-Party Notices\n\nBundled runtime dependencies:\n${deps}\n`,
  "utf8"
);

const common = {
  bundle: true,
  minifySyntax: true,
  minifyWhitespace: false,
  minifyIdentifiers: false,
  legalComments: "none",
  target: "chrome120",
  logLevel: "info"
};

const iifeEntries = [
  ["src/background/main.ts", "background.js"],
  ["src/content/overlay.ts", "content/overlay.js"],
  ["src/content/recorder.ts", "content/recorder.js"],
  ["src/content/collector.ts", "content/collector.js"],
  ["src/content/inspect-pro.ts", "content/inspect-pro.js"],
  ["src/content/dom-agent.ts", "content/dom-agent.js"],
  ["src/offscreen/offscreen.ts", "offscreen.js"],
  ["src/devtools/devtools.ts", "devtools.js"]
];

await Promise.all([
  ...iifeEntries.map(([entry, outfile]) =>
    esbuild.build({ ...common, entryPoints: [path.join(srcRoot, entry)], outfile: path.join(outDir, outfile), format: "iife" })
  ),
  esbuild.build({
    ...common,
    entryPoints: [path.join(srcRoot, "src/panel/main.tsx")],
    outfile: path.join(outDir, "panel.js"),
    format: "esm"
  })
]);

console.log(`[fufucode-ext] Built lean MV3 extension into ${outDir}`);
