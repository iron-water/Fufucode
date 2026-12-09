import { redactUrl } from "../shared/redaction";

export interface TrackedDownload {
  id: number;
  tabId?: number;
  guid?: string;
  url: string;
  finalUrl?: string;
  filename: string;
  mime?: string;
  state: chrome.downloads.DownloadItem["state"] | "pending";
  totalBytes?: number;
  bytesReceived?: number;
  error?: string;
  startedAt: string;
  endedAt?: string;
}

const willBeginQueue: { tabId: number; guid: string; url: string; suggestedFilename?: string; at: number }[] = [];
const downloadsById = new Map<number, TrackedDownload>();
const downloadWaiters = new Set<{ tabId?: number; filename?: string; resolve: (d: TrackedDownload) => void; reject: (e: Error) => void; timer: ReturnType<typeof setTimeout> }>();
const pendingRenames = new Map<string, { tabId?: number; filename: string; expiresAt: number }>();
let listenersReady = false;
let onEventCallback: ((event: string, payload: unknown) => void) | null = null;

export function setDownloadEventListener(cb: ((event: string, payload: unknown) => void) | null) {
  onEventCallback = cb;
}

export function recordDownloadWillBegin(tabId: number, guid: string, url: string, suggestedFilename?: string) {
  const now = Date.now();
  while (willBeginQueue.length > 32 || (willBeginQueue[0] && now - willBeginQueue[0].at > 30_000)) willBeginQueue.shift();
  willBeginQueue.push({ tabId, guid, url, suggestedFilename, at: now });
}

function pairWillBegin(url: string, filename: string): { tabId?: number; guid?: string } {
  const now = Date.now();
  const baseName = filename.split(/[\\/]/).pop() || "";
  for (let i = willBeginQueue.length - 1; i >= 0; i--) {
    const q = willBeginQueue[i];
    if (now - q.at > 30_000) continue;
    if (q.url === url || (q.suggestedFilename && baseName && baseName === q.suggestedFilename)) {
      willBeginQueue.splice(i, 1);
      return { tabId: q.tabId, guid: q.guid };
    }
  }
  return {};
}

function resolveWaiters(item: TrackedDownload) {
  if (item.state !== "complete" && item.state !== "interrupted") return;
  for (const w of [...downloadWaiters]) {
    if (typeof w.tabId === "number" && item.tabId !== undefined && w.tabId !== item.tabId) continue;
    if (w.filename && !item.filename.toLowerCase().includes(w.filename.toLowerCase())) continue;
    clearTimeout(w.timer);
    downloadWaiters.delete(w);
    if (item.state === "interrupted") w.reject(new Error(`下载中断：${item.error || item.filename}`));
    else w.resolve(item);
  }
}

export function initDownloadListeners() {
  if (listenersReady || !chrome.downloads) return;
  listenersReady = true;

  chrome.downloads.onCreated.addListener((item) => {
    const paired = pairWillBegin(item.finalUrl || item.url, item.filename || "");
    const tracked: TrackedDownload = {
      id: item.id,
      tabId: paired.tabId,
      guid: paired.guid,
      url: redactUrl(item.finalUrl || item.url),
      finalUrl: item.finalUrl ? redactUrl(item.finalUrl) : undefined,
      filename: item.filename || "",
      mime: item.mime,
      state: item.state || "in_progress",
      totalBytes: item.totalBytes >= 0 ? item.totalBytes : undefined,
      bytesReceived: item.bytesReceived,
      error: item.error,
      startedAt: item.startTime || new Date().toISOString(),
      endedAt: item.endTime
    };
    downloadsById.set(item.id, tracked);
    if (downloadsById.size > 100) {
      const first = downloadsById.keys().next().value;
      if (first !== undefined) downloadsById.delete(first);
    }
    onEventCallback?.("download", { phase: "created", ...tracked });
  });

  chrome.downloads.onChanged.addListener((delta) => {
    const prev = downloadsById.get(delta.id);
    if (!prev) return;
    if (delta.filename?.current) prev.filename = delta.filename.current;
    if (delta.state?.current) prev.state = delta.state.current as TrackedDownload["state"];
    if (delta.error?.current) prev.error = delta.error.current;
    if (delta.endTime?.current) prev.endedAt = delta.endTime.current;
    onEventCallback?.("download", { phase: "changed", ...prev });
    resolveWaiters(prev);
  });

  if (chrome.downloads.onDeterminingFilename) {
    chrome.downloads.onDeterminingFilename.addListener((item, suggest) => {
      const now = Date.now();
      const target = pendingRenames.get(item.url) ?? pendingRenames.get("*");
      if (target && target.expiresAt > now) {
        pendingRenames.delete(item.url);
        if (target === pendingRenames.get("*")) pendingRenames.delete("*");
        const cleanName = target.filename.replace(/^([A-Za-z]:)?[\\/]+/, "").replace(/\.\.[\\/]/g, "");
        suggest({ filename: cleanName, conflictAction: "uniquify" });
        return;
      }
      suggest();
    });
  }
}

export async function startTabDownload(tabId: number, url: string, opts?: { filename?: string; conflictAction?: chrome.downloads.FilenameConflictAction }): Promise<TrackedDownload> {
  initDownloadListeners();
  if (!/^https?:\/\//i.test(url)) throw new Error("下载仅允许 http/https URL");
  const cleanName = opts?.filename?.replace(/^([A-Za-z]:)?[\\/]+/, "").replace(/\.\.[\\/]/g, "");
  const id = await chrome.downloads.download({
    url,
    filename: cleanName || undefined,
    conflictAction: opts?.conflictAction || "uniquify",
    saveAs: false
  });
  const [info] = await chrome.downloads.search({ id }).catch(() => []);
  const tracked: TrackedDownload = {
    id,
    tabId,
    url: redactUrl(url),
    filename: info?.filename || cleanName || "",
    mime: info?.mime,
    state: info?.state || "in_progress",
    totalBytes: info?.totalBytes,
    bytesReceived: info?.bytesReceived,
    error: info?.error,
    startedAt: info?.startTime || new Date().toISOString(),
    endedAt: info?.endTime
  };
  downloadsById.set(id, tracked);
  return tracked;
}

export async function listTrackedDownloads(tabId?: number): Promise<TrackedDownload[]> {
  initDownloadListeners();
  const recent = await chrome.downloads.search({ limit: 30, orderBy: ["-startTime"] }).catch(() => []);
  for (const item of recent) {
    const existing = downloadsById.get(item.id);
    if (existing) {
      existing.filename = item.filename || existing.filename;
      existing.state = item.state;
      existing.totalBytes = item.totalBytes >= 0 ? item.totalBytes : existing.totalBytes;
      existing.bytesReceived = item.bytesReceived;
      existing.error = item.error;
      existing.endedAt = item.endTime || existing.endedAt;
    } else {
      downloadsById.set(item.id, {
        id: item.id,
        url: redactUrl(item.finalUrl || item.url),
        filename: item.filename || "",
        mime: item.mime,
        state: item.state,
        totalBytes: item.totalBytes >= 0 ? item.totalBytes : undefined,
        bytesReceived: item.bytesReceived,
        error: item.error,
        startedAt: item.startTime || new Date().toISOString(),
        endedAt: item.endTime
      });
    }
  }
  const all = [...downloadsById.values()];
  return typeof tabId === "number" ? all.filter((d) => d.tabId === undefined || d.tabId === tabId) : all;
}

export function armNextDownloadFilename(filename: string, url = "*") {
  pendingRenames.set(url, { filename, expiresAt: Date.now() + 60_000 });
}

export async function waitForTrackedDownload(tabId: number, opts?: { timeoutMs?: number; filename?: string }): Promise<TrackedDownload> {
  initDownloadListeners();
  const timeoutMs = Math.min(60_000, Math.max(500, opts?.timeoutMs || 15_000));
  return new Promise<TrackedDownload>((resolve, reject) => {
    const waiter = {
      tabId,
      filename: opts?.filename,
      resolve,
      reject,
      timer: setTimeout(() => {
        downloadWaiters.delete(waiter);
        reject(new Error(`等待下载超时 (${timeoutMs}ms)`));
      }, timeoutMs)
    };
    downloadWaiters.add(waiter);
  });
}

export async function allowAutomaticDownloadsForOrigin(urlOrOrigin: string, allow = true): Promise<{ ok: boolean; pattern: string; setting: string }> {
  if (!chrome.contentSettings?.automaticDownloads) {
    throw new Error("当前浏览器环境不支持 contentSettings.automaticDownloads 权限。");
  }
  const origin = new URL(urlOrOrigin).origin;
  const pattern = `${origin}/*`;
  const setting = allow ? "allow" : "ask";
  await new Promise<void>((resolve, reject) => {
    chrome.contentSettings.automaticDownloads.set({ primaryPattern: pattern, setting }, () => {
      const err = chrome.runtime.lastError;
      if (err) reject(new Error(err.message));
      else resolve();
    });
  });
  return { ok: true, pattern, setting };
}
