import type { AnnotationStroke } from "../content/overlay";
import type { InspectProResult } from "../shared/protocol";
import { ensureOverlay, ensureScriptInjected, overlayCall } from "./tab-groups";

const GIF_FRAMES_KEY = "fufucode.gifFrames.v1";
const gifFrames = new Map<string, string[]>();
let gifHydrate: Promise<void> | null = null;
let offscreenInit: Promise<void> | null = null;

async function ensureGifHydrated() {
  if (gifHydrate) return gifHydrate;
  gifHydrate = (async () => {
    try {
      const s = (await chrome.storage.session.get(GIF_FRAMES_KEY))[GIF_FRAMES_KEY] as Record<string, string[]> | undefined;
      if (s && typeof s === "object") {
        for (const [k, arr] of Object.entries(s)) {
          if (Array.isArray(arr)) gifFrames.set(k, arr.filter((x) => typeof x === "string"));
        }
      }
    } catch { /* ignore */ }
  })();
  return gifHydrate;
}

function persistGifFrames() {
  let totalChars = 0;
  for (const arr of gifFrames.values()) for (const f of arr) totalChars += f.length;
  // Cap ~6.5M chars safely under chrome.storage.session 10MB limit
  if (totalChars > 6_500_000) {
    for (const arr of gifFrames.values()) {
      while (totalChars > 6_000_000 && arr.length > 1) totalChars -= arr.shift()!.length;
    }
  }
  void chrome.storage.session.set({ [GIF_FRAMES_KEY]: Object.fromEntries(gifFrames.entries()) }).catch(() => {});
}

export async function recordRunScreenshot(key: string, url: string) {
  await ensureGifHydrated();
  const arr = gifFrames.get(key) ?? [];
  arr.push(url);
  if (arr.length > 30) arr.shift();
  gifFrames.set(key, arr);
  persistGifFrames();
}

export async function getRunScreenshots(key: string): Promise<string[]> {
  await ensureGifHydrated();
  return [...(gifFrames.get(key) ?? [])];
}

export async function captureVisibleTabPng(tabId: number): Promise<string> {
  const tab = await chrome.tabs.get(tabId);
  if (tab.windowId === undefined) throw new Error("标签页缺少所属窗口");
  await overlayCall(tabId, { t: "overlay:conceal" });
  try { return await chrome.tabs.captureVisibleTab(tab.windowId, { format: "png" }); }
  finally { await overlayCall(tabId, { t: "overlay:reveal" }); }
}

async function cropAndAnnotate(
  srcUrl: string,
  rect: { x: number; y: number; width: number; height: number; dpr?: number; vw?: number; vh?: number },
  strokes?: AnnotationStroke[]
) {
  const bmp = await createImageBitmap(await (await fetch(srcUrl)).blob());
  try {
    const scaleX = rect.vw && rect.vw > 0 ? bmp.width / rect.vw : (rect.dpr && rect.dpr > 0 ? rect.dpr : 1);
    const scaleY = rect.vh && rect.vh > 0 ? bmp.height / rect.vh : scaleX;
    const sx = Math.max(0, Math.min(bmp.width - 1, Math.round(rect.x * scaleX)));
    const sy = Math.max(0, Math.min(bmp.height - 1, Math.round(rect.y * scaleY)));
    const sw = Math.max(1, Math.min(bmp.width - sx, Math.round(rect.width * scaleX)));
    const sh = Math.max(1, Math.min(bmp.height - sy, Math.round(rect.height * scaleY)));
    const cv = new OffscreenCanvas(sw, sh), ctx = cv.getContext("2d")!;
    ctx.drawImage(bmp, sx, sy, sw, sh, 0, 0, sw, sh);
    if (strokes?.length) {
      const avgScale = (scaleX + scaleY) / 2;
      ctx.lineCap = "round"; ctx.lineJoin = "round"; ctx.lineWidth = Math.max(2, 3 * avgScale);
      for (const s of strokes) {
        ctx.strokeStyle = s.color || "#4BBCE0";
        ctx.fillStyle = s.color || "#4BBCE0";
        if (s.kind === "pen" && s.points.length) {
          ctx.beginPath();
          s.points.forEach((p, i) => ctx[i ? "lineTo" : "moveTo"](p.x * scaleX - sx, p.y * scaleY - sy));
          ctx.stroke();
        } else if (s.kind === "rect" && s.points.length >= 2) {
          const [a, b] = s.points;
          ctx.strokeRect(
            Math.min(a.x, b.x) * scaleX - sx,
            Math.min(a.y, b.y) * scaleY - sy,
            Math.abs(b.x - a.x) * scaleX,
            Math.abs(b.y - a.y) * scaleY
          );
        } else if (s.kind === "text" && s.text && s.points.length) {
          const tx = s.points[0].x * scaleX - sx, ty = s.points[0].y * scaleY - sy;
          ctx.font = `600 ${Math.round(14 * avgScale)}px "Segoe UI", system-ui, sans-serif`;
          ctx.lineWidth = Math.max(2.5, 3.5 * avgScale);
          ctx.strokeStyle = "rgba(15, 23, 34, 0.9)";
          ctx.strokeText(s.text, tx, ty);
          ctx.fillText(s.text, tx, ty);
          ctx.lineWidth = Math.max(2, 3 * avgScale);
        }
      }
    }
    const buf = await (await cv.convertToBlob({ type: "image/png" })).arrayBuffer(), bytes = new Uint8Array(buf);
    let bin = ""; for (let i = 0; i < bytes.length; i += 0x8000) bin += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
    return `data:image/png;base64,${btoa(bin)}`;
  } finally { bmp.close?.(); }
}

async function probeMainWorldFramework(tabId: number, x: number, y: number, selector?: string): Promise<InspectProResult["framework"]> {
  try {
    const r = await chrome.scripting.executeScript({
      target: { tabId }, world: "MAIN", args: [x, y, selector || ""],
      func: (px: number, py: number, sel: string) => {
        const deepPoint = (cx: number, cy: number): Element | null => {
          let doc: Document | ShadowRoot = document;
          let lx = cx, ly = cy;
          for (let d = 0; d < 8; d++) {
            const hit: Element | null = doc.elementFromPoint(lx, ly);
            if (!hit || hit.tagName === "FUFUCODE-RELAY-OVERLAY") return null;
            if (hit.shadowRoot) {
              const inner = hit.shadowRoot.elementFromPoint(lx, ly);
              if (inner && inner !== hit) { doc = hit.shadowRoot; continue; }
            }
            if (hit.tagName === "IFRAME") {
              try {
                const idoc: Document | null = (hit as HTMLIFrameElement).contentDocument;
                if (idoc) {
                  const ir = hit.getBoundingClientRect();
                  lx -= ir.left; ly -= ir.top; doc = idoc; continue;
                }
              } catch { /* cross-origin */ }
            }
            return hit;
          }
          return null;
        };
        // Prefer exact hit coordinates first so truncated selectors don't match an earlier sibling card.
        const el = deepPoint(px, py) || (sel ? (() => { try { return document.querySelector(sel); } catch { return null; } })() : null);
        if (!el) return { kind: "unknown" as const, componentChain: [] as string[] };
        const chain: string[] = []; let sourceFile: string | undefined, lineNumber: number | undefined;
        // eslint-disable-next-line @typescript-eslint/no-explicit-any
        const fk = Object.keys(el).find((k) => k.startsWith("__reactFiber$") || k.startsWith("__reactInternalInstance$"));
        // eslint-disable-next-line @typescript-eslint/no-explicit-any
        let f: any = fk ? (el as any)[fk] : null;
        if (f) {
          for (let i = 0; i < 24 && f; i++, f = f.return) {
            const t = f.type, n = typeof t === "function" ? t.displayName || t.name : t?.displayName || t?.type?.displayName || t?.type?.name || t?.render?.displayName || t?.render?.name;
            if (n && !chain.includes(n)) chain.push(n);
            if (!sourceFile && f._debugSource) { sourceFile = f._debugSource.fileName; lineNumber = f._debugSource.lineNumber; }
            if (!sourceFile && typeof f._debugStack?.stack === "string") {
              const m = /\((?:https?:\/\/[^/]+)?([^():\s]+):(\d+):\d+\)/.exec(f._debugStack.stack);
              if (m) { sourceFile = m[1]; lineNumber = Number(m[2]); }
            }
          }
          return { kind: "react" as const, componentName: chain[0], componentChain: chain, sourceFile, lineNumber };
        }
        // eslint-disable-next-line @typescript-eslint/no-explicit-any
        let v: any = (el as any).__vueParentComponent || (el as any).__vue__;
        if (v) {
          for (let i = 0; i < 16 && v; i++, v = v.parent || v.$parent) {
            const opts = v.type || v.$options;
            const n = opts?.name || opts?.__name; if (n && !chain.includes(n)) chain.push(n);
            if (!sourceFile && opts?.__file) sourceFile = opts.__file;
          }
          return { kind: "vue" as const, componentName: chain[0], componentChain: chain, sourceFile, lineNumber };
        }
        return { kind: "unknown" as const, componentChain: [] as string[] };
      }
    });
    return (r?.[0]?.result as InspectProResult["framework"]) ?? { kind: "unknown", componentChain: [] };
  } catch { return { kind: "unknown", componentChain: [] }; }
}

export async function runInspectProPick(tabId: number): Promise<InspectProResult | { cancelled: true }> {
  await ensureOverlay(tabId);
  const picked = (await chrome.tabs.sendMessage(tabId, { t: "overlay:pickElement" })) as {
    cancelled?: boolean;
    rect?: { x: number; y: number; width: number; height: number; dpr: number; vw?: number; vh?: number };
    point?: { x: number; y: number };
    selector?: string;
  };
  if (!picked || picked.cancelled || !picked.rect || !picked.point) return { cancelled: true };
  await ensureScriptInjected(tabId, ["content/inspect-pro.js"]);
  const base = (await chrome.scripting.executeScript({ target: { tabId }, args: [{ x: picked.point.x, y: picked.point.y, selector: picked.selector }], func: (p) => window.__fufucodeInspectPro?.(p) ?? null }))?.[0]?.result as Omit<InspectProResult, "framework"> | null;
  if (!base) return { cancelled: true };
  const [framework, shot] = await Promise.all([probeMainWorldFramework(tabId, picked.point.x, picked.point.y, base.selector), captureVisibleTabPng(tabId)]);
  const screenshotDataUrl = await cropAndAnnotate(shot, {
    x: Math.max(0, picked.rect.x - 10),
    y: Math.max(0, picked.rect.y - 10),
    width: picked.rect.width + 20,
    height: picked.rect.height + 20,
    dpr: picked.rect.dpr,
    vw: picked.rect.vw,
    vh: picked.rect.vh
  });
  return { ...base, framework, screenshotDataUrl, screenshotMimeType: "image/png" };
}

export async function runRegionCapturePick(tabId: number) {
  await ensureOverlay(tabId);
  const picked = (await chrome.tabs.sendMessage(tabId, { t: "overlay:pickRegion" })) as {
    cancelled?: boolean;
    fullViewport?: boolean;
    rect?: { x: number; y: number; width: number; height: number; dpr: number; vw?: number; vh?: number };
    strokes?: AnnotationStroke[];
    note?: string;
  };
  if (!picked || picked.cancelled || !picked.rect) return { cancelled: true as const };
  const shot = await captureVisibleTabPng(tabId);
  const dataUrl = picked.fullViewport && !picked.strokes?.length ? shot : await cropAndAnnotate(shot, picked.rect, picked.strokes);
  return { dataUrl, note: picked.note, rect: picked.rect };
}

export async function encodeFramesToGif(frames: string[], delayMs = 700, maxWidth = 960): Promise<string> {
  if (!frames.length) throw new Error("暂无运行截图可生成 GIF");
  if (!(await chrome.offscreen.hasDocument())) {
    await (offscreenInit ??= chrome.offscreen.createDocument({ url: "offscreen.html", reasons: [chrome.offscreen.Reason.DOM_SCRAPING], justification: "GIF encode" }).finally(() => { offscreenInit = null; }));
  }
  const r = await chrome.runtime.sendMessage({ target: "offscreen", t: "gif:encode", frames, delayMs, maxWidth });
  if (!r?.ok || !r.dataUrl) throw new Error(r?.error || "GIF 编码失败");
  return r.dataUrl;
}
