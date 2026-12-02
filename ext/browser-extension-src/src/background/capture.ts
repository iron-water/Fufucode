import type { AnnotationStroke } from "../content/overlay";
import type { InspectProResult } from "../shared/protocol";
import { ensureOverlay, ensureScriptInjected, overlayCall } from "./tab-groups";

const gifFrames = new Map<string, string[]>();
let offscreenInit: Promise<void> | null = null;

export const recordRunScreenshot = (key: string, url: string) => {
  const arr = gifFrames.get(key) ?? []; arr.push(url); if (arr.length > 30) arr.shift(); gifFrames.set(key, arr);
};
export const getRunScreenshots = (key: string) => [...(gifFrames.get(key) ?? [])];

export async function captureVisibleTabPng(tabId: number): Promise<string> {
  const tab = await chrome.tabs.get(tabId);
  if (tab.windowId === undefined) throw new Error("标签页缺少所属窗口");
  await overlayCall(tabId, { t: "overlay:conceal" });
  try { return await chrome.tabs.captureVisibleTab(tab.windowId, { format: "png" }); }
  finally { await overlayCall(tabId, { t: "overlay:reveal" }); }
}

async function cropAndAnnotate(srcUrl: string, rect: { x: number; y: number; width: number; height: number; dpr?: number }, strokes?: AnnotationStroke[]) {
  const bmp = await createImageBitmap(await (await fetch(srcUrl)).blob());
  try {
    const dpr = rect.dpr && rect.dpr > 0 ? rect.dpr : 1;
    const sx = Math.max(0, Math.min(bmp.width - 1, Math.round(rect.x * dpr))), sy = Math.max(0, Math.min(bmp.height - 1, Math.round(rect.y * dpr)));
    const sw = Math.max(1, Math.min(bmp.width - sx, Math.round(rect.width * dpr))), sh = Math.max(1, Math.min(bmp.height - sy, Math.round(rect.height * dpr)));
    const cv = new OffscreenCanvas(sw, sh), ctx = cv.getContext("2d")!;
    ctx.drawImage(bmp, sx, sy, sw, sh, 0, 0, sw, sh);
    if (strokes?.length) {
      ctx.lineCap = "round"; ctx.lineJoin = "round"; ctx.lineWidth = Math.max(2, 3 * dpr);
      for (const s of strokes) {
        ctx.strokeStyle = s.color || "#4BBCE0";
        if (s.kind === "pen" && s.points.length) {
          ctx.beginPath(); s.points.forEach((p, i) => ctx[i ? "lineTo" : "moveTo"](p.x * dpr - sx, p.y * dpr - sy)); ctx.stroke();
        } else if (s.kind === "rect" && s.points.length >= 2) {
          const [a, b] = s.points;
          ctx.strokeRect(Math.min(a.x, b.x) * dpr - sx, Math.min(a.y, b.y) * dpr - sy, Math.abs(b.x - a.x) * dpr, Math.abs(b.y - a.y) * dpr);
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
        const el = (sel && document.querySelector(sel)) || document.elementFromPoint(px, py);
        if (!el) return { kind: "unknown" as const, componentChain: [] as string[] };
        const chain: string[] = []; let sourceFile: string | undefined, lineNumber: number | undefined;
        // eslint-disable-next-line @typescript-eslint/no-explicit-any
        const fk = Object.keys(el).find((k) => k.startsWith("__reactFiber$") || k.startsWith("__reactInternalInstance$"));
        // eslint-disable-next-line @typescript-eslint/no-explicit-any
        let f: any = fk ? (el as any)[fk] : null;
        if (f) {
          for (let i = 0; i < 24 && f; i++, f = f.return) {
            const t = f.type, n = typeof t === "function" ? t.displayName || t.name : t?.displayName || t?.render?.name;
            if (n && !chain.includes(n)) chain.push(n);
            if (!sourceFile && f._debugSource) { sourceFile = f._debugSource.fileName; lineNumber = f._debugSource.lineNumber; }
          }
          return { kind: "react" as const, componentName: chain[0], componentChain: chain, sourceFile, lineNumber };
        }
        // eslint-disable-next-line @typescript-eslint/no-explicit-any
        let v: any = (el as any).__vueParentComponent || (el as any).__vue__;
        if (v) {
          for (let i = 0; i < 16 && v; i++, v = v.parent) {
            const n = v.type?.name || v.type?.__name; if (n && !chain.includes(n)) chain.push(n);
            if (!sourceFile && v.type?.__file) sourceFile = v.type.__file;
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
  const picked = (await chrome.tabs.sendMessage(tabId, { t: "overlay:pickElement" })) as { cancelled?: boolean; rect?: { x: number; y: number; width: number; height: number; dpr: number }; point?: { x: number; y: number }; selector?: string };
  if (!picked || picked.cancelled || !picked.rect || !picked.point) return { cancelled: true };
  await ensureScriptInjected(tabId, ["content/inspect-pro.js"]);
  const base = (await chrome.scripting.executeScript({ target: { tabId }, args: [{ x: picked.point.x, y: picked.point.y, selector: picked.selector }], func: (p) => window.__fufucodeInspectPro?.(p) ?? null }))?.[0]?.result as Omit<InspectProResult, "framework"> | null;
  if (!base) return { cancelled: true };
  const [framework, shot] = await Promise.all([probeMainWorldFramework(tabId, picked.point.x, picked.point.y, base.selector), captureVisibleTabPng(tabId)]);
  const screenshotDataUrl = await cropAndAnnotate(shot, { x: Math.max(0, picked.rect.x - 10), y: Math.max(0, picked.rect.y - 10), width: picked.rect.width + 20, height: picked.rect.height + 20, dpr: picked.rect.dpr });
  return { ...base, framework, screenshotDataUrl, screenshotMimeType: "image/png" };
}

export async function runRegionCapturePick(tabId: number) {
  await ensureOverlay(tabId);
  const picked = (await chrome.tabs.sendMessage(tabId, { t: "overlay:pickRegion" })) as { cancelled?: boolean; fullViewport?: boolean; rect?: { x: number; y: number; width: number; height: number; dpr: number }; strokes?: AnnotationStroke[]; note?: string };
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
