import { ensureOverlay, ensureScriptInjected } from "./overlay-host";
import type { AnnotationStroke } from "../content/overlay";
import type { InspectProResult } from "../shared/protocol";

const gifFrames = new Map<string, string[]>();

export function recordRunScreenshot(sessionKey: string, dataUrl: string): void {
  const list = gifFrames.get(sessionKey) ?? [];
  list.push(dataUrl);
  if (list.length > 30) list.shift();
  gifFrames.set(sessionKey, list);
}

export function getRunScreenshots(sessionKey: string): string[] {
  return [...(gifFrames.get(sessionKey) ?? [])];
}

export function clearRunScreenshots(sessionKey: string): void {
  gifFrames.delete(sessionKey);
}

export async function withOverlayHidden<T>(tabId: number, fn: () => Promise<T>): Promise<T> {
  try {
    await ensureOverlay(tabId);
    await chrome.tabs.sendMessage(tabId, { t: "overlay:conceal" });
  } catch {
    // Proceed even if page cannot host overlay
  }
  try {
    return await fn();
  } finally {
    await chrome.tabs.sendMessage(tabId, { t: "overlay:reveal" }).catch(() => {});
  }
}

export async function captureVisibleTabPng(tabId: number): Promise<string> {
  const tab = await chrome.tabs.get(tabId);
  if (tab.windowId === undefined) throw new Error("标签页缺少所属窗口。");
  return await withOverlayHidden(tabId, () =>
    chrome.tabs.captureVisibleTab(tab.windowId!, { format: "png" })
  );
}

export async function cropAndAnnotateDataUrl(params: {
  sourceDataUrl: string;
  rect: { x: number; y: number; width: number; height: number; dpr?: number };
  strokes?: AnnotationStroke[];
}): Promise<string> {
  const resp = await fetch(params.sourceDataUrl);
  const blob = await resp.blob();
  const bmp = await createImageBitmap(blob);

  try {
    const dpr = params.rect.dpr && params.rect.dpr > 0 ? params.rect.dpr : 1;
    const sx = Math.max(0, Math.min(bmp.width - 1, Math.round(params.rect.x * dpr)));
    const sy = Math.max(0, Math.min(bmp.height - 1, Math.round(params.rect.y * dpr)));
    const sw = Math.max(1, Math.min(bmp.width - sx, Math.round(params.rect.width * dpr)));
    const sh = Math.max(1, Math.min(bmp.height - sy, Math.round(params.rect.height * dpr)));

    const canvas = new OffscreenCanvas(sw, sh);
    const ctx = canvas.getContext("2d");
    if (!ctx) throw new Error("无法创建 OffscreenCanvas 上下文。");

    ctx.drawImage(bmp, sx, sy, sw, sh, 0, 0, sw, sh);

    if (params.strokes?.length) {
      ctx.save();
      ctx.lineCap = "round";
      ctx.lineJoin = "round";
      ctx.lineWidth = Math.max(2, 3 * dpr);
      for (const stroke of params.strokes) {
        ctx.strokeStyle = stroke.color || "#4BBCE0";
        if (stroke.kind === "pen" && stroke.points.length > 0) {
          ctx.beginPath();
          stroke.points.forEach((pt, idx) => {
            const px = pt.x * dpr - sx;
            const py = pt.y * dpr - sy;
            if (idx === 0) ctx.moveTo(px, py);
            else ctx.lineTo(px, py);
          });
          ctx.stroke();
        } else if (stroke.kind === "rect" && stroke.points.length >= 2) {
          const [p1, p2] = stroke.points;
          const rx = Math.min(p1.x, p2.x) * dpr - sx;
          const ry = Math.min(p1.y, p2.y) * dpr - sy;
          const rw = Math.abs(p2.x - p1.x) * dpr;
          const rh = Math.abs(p2.y - p1.y) * dpr;
          ctx.strokeRect(rx, ry, rw, rh);
        }
      }
      ctx.restore();
    }

    const outBlob = await canvas.convertToBlob({ type: "image/png" });
    return await blobToDataUrl(outBlob);
  } finally {
    bmp.close?.();
  }
}

export async function probeMainWorldFramework(
  tabId: number,
  x: number,
  y: number,
  selector?: string
): Promise<InspectProResult["framework"]> {
  try {
    const res = await chrome.scripting.executeScript({
      target: { tabId },
      world: "MAIN",
      args: [x, y, selector || ""],
      func: (px: number, py: number, sel: string) => {
        let el: Element | null = null;
        if (sel) {
          try {
            el = document.querySelector(sel);
          } catch {
            el = null;
          }
        }
        if (!el) el = document.elementFromPoint(px, py);
        if (!el) return { kind: "unknown" as const, componentChain: [] as string[] };

        const chain: string[] = [];
        let sourceFile: string | undefined;
        let lineNumber: number | undefined;

        const keys = Object.keys(el);
        const fiberKey = keys.find((k) => k.startsWith("__reactFiber$") || k.startsWith("__reactInternalInstance$"));
        if (fiberKey) {
          // eslint-disable-next-line @typescript-eslint/no-explicit-any
          let fiber: any = (el as any)[fiberKey];
          for (let i = 0; i < 24 && fiber; i++, fiber = fiber.return) {
            const t = fiber.type;
            const name =
              typeof t === "function"
                ? t.displayName || t.name
                : typeof t === "object" && t
                  ? t.displayName || t.render?.name
                  : null;
            if (name && !chain.includes(name)) chain.push(name);
            if (!sourceFile && fiber._debugSource) {
              sourceFile = fiber._debugSource.fileName;
              lineNumber = fiber._debugSource.lineNumber;
            }
          }
          return {
            kind: "react" as const,
            componentName: chain[0],
            componentChain: chain,
            sourceFile,
            lineNumber
          };
        }

        // eslint-disable-next-line @typescript-eslint/no-explicit-any
        let vueInst: any = (el as any).__vueParentComponent || (el as any).__vue__;
        if (vueInst) {
          for (let i = 0; i < 16 && vueInst; i++, vueInst = vueInst.parent) {
            const n = vueInst.type?.name || vueInst.type?.__name;
            if (n && !chain.includes(n)) chain.push(n);
            if (!sourceFile && vueInst.type?.__file) sourceFile = vueInst.type.__file;
          }
          return {
            kind: "vue" as const,
            componentName: chain[0],
            componentChain: chain,
            sourceFile,
            lineNumber
          };
        }

        return { kind: "unknown" as const, componentChain: [] as string[] };
      }
    });
    return (res?.[0]?.result as InspectProResult["framework"]) ?? { kind: "unknown", componentChain: [] };
  } catch {
    return { kind: "unknown", componentChain: [] };
  }
}

export async function runInspectProPick(tabId: number): Promise<InspectProResult | { cancelled: true }> {
  await ensureOverlay(tabId);
  const picked = (await chrome.tabs.sendMessage(tabId, { t: "overlay:pickElement" })) as {
    cancelled?: boolean;
    rect?: { x: number; y: number; width: number; height: number; dpr: number };
    point?: { x: number; y: number };
    selector?: string;
  };
  if (!picked || picked.cancelled || !picked.rect || !picked.point) {
    return { cancelled: true };
  }

  await ensureScriptInjected(tabId, ["content/inspect-pro.js"]);
  const inspectExec = await chrome.scripting.executeScript({
    target: { tabId },
    args: [{ x: picked.point.x, y: picked.point.y, selector: picked.selector }],
    func: (p: { x: number; y: number; selector?: string }) => window.__fufucodeInspectPro?.(p) ?? null
  });
  const base = inspectExec?.[0]?.result as Omit<InspectProResult, "framework"> | null;
  if (!base) return { cancelled: true };

  const framework = await probeMainWorldFramework(tabId, picked.point.x, picked.point.y, base.selector);
  const fullShot = await captureVisibleTabPng(tabId);
  const padRect = {
    x: Math.max(0, picked.rect.x - 10),
    y: Math.max(0, picked.rect.y - 10),
    width: picked.rect.width + 20,
    height: picked.rect.height + 20,
    dpr: picked.rect.dpr
  };
  const screenshotDataUrl = await cropAndAnnotateDataUrl({ sourceDataUrl: fullShot, rect: padRect });

  return {
    ...base,
    framework,
    screenshotDataUrl,
    screenshotMimeType: "image/png"
  };
}

export async function runRegionCapturePick(tabId: number): Promise<{
  cancelled?: boolean;
  dataUrl?: string;
  note?: string;
  rect?: { x: number; y: number; width: number; height: number };
}> {
  await ensureOverlay(tabId);
  const picked = (await chrome.tabs.sendMessage(tabId, { t: "overlay:pickRegion" })) as {
    cancelled?: boolean;
    fullViewport?: boolean;
    rect?: { x: number; y: number; width: number; height: number; dpr: number };
    strokes?: AnnotationStroke[];
    note?: string;
  };
  if (!picked || picked.cancelled || !picked.rect) {
    return { cancelled: true };
  }
  const fullShot = await captureVisibleTabPng(tabId);
  const cropped =
    picked.fullViewport && (!picked.strokes || picked.strokes.length === 0)
      ? fullShot
      : await cropAndAnnotateDataUrl({
          sourceDataUrl: fullShot,
          rect: picked.rect,
          strokes: picked.strokes
        });
  return {
    dataUrl: cropped,
    note: picked.note,
    rect: picked.rect
  };
}

async function blobToDataUrl(blob: Blob): Promise<string> {
  const buf = await blob.arrayBuffer();
  const bytes = new Uint8Array(buf);
  let bin = "";
  const chunk = 0x8000;
  for (let i = 0; i < bytes.length; i += chunk) {
    bin += String.fromCharCode(...bytes.subarray(i, i + chunk));
  }
  return `data:${blob.type || "image/png"};base64,${btoa(bin)}`;
}
