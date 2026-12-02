import esbuild from "esbuild";
import { cpSync, existsSync, mkdirSync, rmSync, readdirSync, readFileSync, writeFileSync } from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const srcRoot = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(srcRoot, "..", "..");
const outDir = path.resolve(srcRoot, "..", "browser-extension-mv3");
const publicDir = path.join(srcRoot, "public");
const iconsSrcDir = path.join(repoRoot, "assets", "icon");
const minify = process.argv.includes("--minify");

function resetOutDir() {
  if (existsSync(outDir)) {
    for (const entry of readdirSync(outDir)) {
      rmSync(path.join(outDir, entry), { recursive: true, force: true });
    }
  } else {
    mkdirSync(outDir, { recursive: true });
  }
}

function copyStaticAssets() {
  if (existsSync(publicDir)) {
    cpSync(publicDir, outDir, { recursive: true });
  }
  const iconsDest = path.join(outDir, "icons");
  mkdirSync(iconsDest, { recursive: true });
  for (const size of [16, 32, 48, 128]) {
    const file = `icon-${size}.png`;
    const candidate = path.join(iconsSrcDir, file);
    if (existsSync(candidate)) {
      cpSync(candidate, path.join(iconsDest, file));
    }
  }
  const notice = buildThirdPartyNotices();
  writeFileSync(path.join(outDir, "THIRD-PARTY-NOTICES.txt"), notice, "utf8");
}

function buildThirdPartyNotices() {
  const pkg = JSON.parse(readFileSync(path.join(srcRoot, "package.json"), "utf8"));
  const deps = Object.entries(pkg.dependencies ?? {})
    .map(([name, ver]) => `- ${name} (${ver})`)
    .join("\n");
  return `Fufucode Browser Extension MV3 - Third-Party Notices\n\nBundled runtime dependencies:\n${deps}\n\nEach package retains its respective open-source license (MIT / BSD-3-Clause / Apache-2.0).\n`;
}

async function buildBundles() {
  const common = {
    bundle: true,
    minify,
    sourcemap: false,
    target: "chrome120",
    logLevel: "info",
    define: {
      "process.env.NODE_ENV": JSON.stringify(minify ? "production" : "development")
    }
  };

  // Single-file IIFE scripts (background SW, dynamically injected content scripts, offscreen, devtools entry)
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

  await Promise.all(
    iifeEntries.map(([entry, outfile]) =>
      esbuild.build({
        ...common,
        entryPoints: [path.join(srcRoot, entry)],
        outfile: path.join(outDir, outfile),
        format: "iife"
      })
    )
  );

  // UI React pages (Side Panel + Full-Tab console, Options page, DevTools Panel)
  const uiEntries = [
    ["src/panel/main.tsx", "panel"],
    ["src/options/options.tsx", "options"],
    ["src/devtools/devtools-panel.tsx", "devtools-panel"]
  ];

  await Promise.all(
    uiEntries.map(([entry, base]) =>
      esbuild.build({
        ...common,
        entryPoints: [path.join(srcRoot, entry)],
        outfile: path.join(outDir, `${base}.js`),
        format: "esm",
        loader: {
          ".woff2": "file",
          ".woff": "file",
          ".ttf": "file",
          ".svg": "dataurl",
          ".png": "dataurl"
        },
        assetNames: "assets/[name]-[hash]"
      })
    )
  );
}

resetOutDir();
copyStaticAssets();
await buildBundles();
console.log(`[fufucode-ext] Built MV3 extension into ${outDir}`);
