import { redactHeaders, redactText, redactUrl } from "../shared/redaction";
import type { DiagnosticConsoleError, DiagnosticNetworkFailure } from "../shared/protocol";
import { recordDownloadWillBegin } from "./downloads";

export interface ConsoleEntry {
  level: string;
  text: string;
  url?: string;
  line?: number;
  timestamp: string;
}

export interface NetworkEntry {
  requestId: string;
  method: string;
  url: string;
  status?: number;
  statusText?: string;
  mimeType?: string;
  failed?: boolean;
  errorText?: string;
  durationMs?: number;
  timestamp: string;
}

export interface PendingDialogState {
  open: boolean;
  type: "alert" | "confirm" | "prompt" | "beforeunload";
  message: string;
  defaultPrompt?: string;
  url?: string;
  hasBrowserHandler?: boolean;
  timestamp: string;
}

export interface ChildCdpSession {
  sessionId: string;
  tabId: number;
  targetId: string;
  type: string;
  url: string;
}

interface TabAttachState {
  holders: Set<string>;
  autoReleaseTimer?: ReturnType<typeof setTimeout>;
  domainsEnabled: Set<string>;
  lastLifecycle: Set<string>;
}

const AUTOMATION_IDLE_MS = 90_000;
const ATTACH_ERROR_HINT = "附加调试器失败：当前标签页已被 F12 DevTools 或其他扩展占用调试权限，请关闭 F12 / 冲突扩展后重试。";

const tabs = new Map<number, TabAttachState>();
const tabQueues = new Map<number, Promise<unknown>>();
const childSessions = new Map<string, ChildCdpSession>();
const pendingDialogs = new Map<number, PendingDialogState>();
const cErrs = new Map<number, DiagnosticConsoleError[]>();
const nErrs = new Map<number, DiagnosticNetworkFailure[]>();
const consoleLog = new Map<number, ConsoleEntry[]>();
const netLog = new Map<number, NetworkEntry[]>();
const reqMap = new Map<number, Map<string, { method: string; url: string; startTs: number; entry?: NetworkEntry }>>();
const inflightReqs = new Map<number, Set<string>>();

let cdpEventCallback: ((event: { tabId: number; sessionId?: string; method: string; params: unknown }) => void) | null = null;
let detachedCallback: ((tabId: number, reason: string) => void) | null = null;

export function setDebuggerCallbacks(cb: {
  onCdpEvent?: (event: { tabId: number; sessionId?: string; method: string; params: unknown }) => void;
  onDetached?: (tabId: number, reason: string) => void;
}) {
  cdpEventCallback = cb.onCdpEvent ?? null;
  detachedCallback = cb.onDetached ?? null;
}

const pushCapped = <T>(m: Map<number, T[]>, id: number, v: T, cap = 120) => {
  const l = m.get(id) ?? [];
  l.push(v);
  if (l.length > cap) l.shift();
  m.set(id, l);
};

function serializeTab<T>(tabId: number, fn: () => Promise<T>): Promise<T> {
  const prev = tabQueues.get(tabId) ?? Promise.resolve();
  const next = prev.then(fn, fn);
  tabQueues.set(tabId, next.catch(() => {}));
  return next;
}

function cleanupTabAttachment(tabId: number) {
  const st = tabs.get(tabId);
  if (st?.autoReleaseTimer) clearTimeout(st.autoReleaseTimer);
  tabs.delete(tabId);
  for (const [sid, info] of childSessions.entries()) {
    if (info.tabId === tabId) childSessions.delete(sid);
  }
  pendingDialogs.delete(tabId);
  reqMap.delete(tabId);
  inflightReqs.delete(tabId);
}

export const isDebuggerAttached = (tabId: number) => tabs.has(tabId);

export const getTabDiagnostics = (tabId: number) => ({
  attached: tabs.has(tabId),
  consoleErrors: [...(cErrs.get(tabId) ?? [])],
  networkFailures: [...(nErrs.get(tabId) ?? [])]
});

export const getTabConsoleEntries = (tabId: number, level?: string, limit = 100): ConsoleEntry[] => {
  const list = consoleLog.get(tabId) ?? [];
  const filtered = level ? list.filter((x) => x.level.toLowerCase() === level.toLowerCase()) : list;
  return filtered.slice(-Math.max(1, Math.min(200, limit)));
};

export const clearTabConsoleEntries = (tabId: number) => {
  consoleLog.delete(tabId);
  cErrs.delete(tabId);
};

export const getTabNetworkEntries = (tabId: number, opts?: { errorsOnly?: boolean; filter?: string; limit?: number }): NetworkEntry[] => {
  let list = [...(netLog.get(tabId) ?? [])];
  if (opts?.errorsOnly) list = list.filter((x) => x.failed || (x.status !== undefined && x.status >= 400));
  if (opts?.filter) {
    const f = opts.filter.toLowerCase();
    list = list.filter((x) => x.url.toLowerCase().includes(f) || x.method.toLowerCase().includes(f));
  }
  return list.slice(-Math.max(1, Math.min(250, opts?.limit ?? 100)));
};

export const clearTabNetworkEntries = (tabId: number) => {
  netLog.delete(tabId);
  nErrs.delete(tabId);
};

export const getPendingDialog = (tabId: number): PendingDialogState | null => pendingDialogs.get(tabId) ?? null;
export const getInflightNetworkCount = (tabId: number): number => inflightReqs.get(tabId)?.size ?? 0;
export const hasLifecycleEvent = (tabId: number, name: string): boolean => tabs.get(tabId)?.lastLifecycle.has(name) ?? false;
export const resetLifecycleEvents = (tabId: number) => tabs.get(tabId)?.lastLifecycle.clear();

export function listChildCdpSessions(tabId?: number): ChildCdpSession[] {
  const all = [...childSessions.values()];
  return typeof tabId === "number" ? all.filter((s) => s.tabId === tabId) : all;
}

async function clearForeignExtensionIframes(tabId: number): Promise<number> {
  try {
    const r = await chrome.scripting.executeScript({
      target: { tabId },
      func: () => {
        let removed = 0;
        for (const el of Array.from(document.querySelectorAll("iframe"))) {
          const src = el.getAttribute("src") || "";
          if (/^chrome-extension:\/\//i.test(src)) {
            el.remove();
            removed++;
          }
        }
        return removed;
      }
    });
    return Number(r?.[0]?.result ?? 0);
  } catch {
    return 0;
  }
}

async function enableBaseCdpDomains(tabId: number, st: TabAttachState) {
  const target: chrome.debugger.Debuggee = { tabId };
  const commands: [string, Record<string, unknown>?][] = [
    ["Runtime.enable"],
    ["Log.enable"],
    ["Network.enable"],
    ["Page.enable"],
    ["Page.setLifecycleEventsEnabled", { enabled: true }],
    ["DOM.enable"]
  ];
  for (const [method, params] of commands) {
    if (st.domainsEnabled.has(method)) continue;
    await chrome.debugger.sendCommand(target, method, params).catch(() => {});
    st.domainsEnabled.add(method);
  }
  if (!st.domainsEnabled.has("Target.setAutoAttach")) {
    await chrome.debugger.sendCommand(target, "Target.setAutoAttach", {
      autoAttach: true,
      waitForDebuggerOnStart: false,
      flatten: true
    }).catch(() => {});
    st.domainsEnabled.add("Target.setAutoAttach");
  }
}

function scheduleAutomationIdleDetach(tabId: number, st: TabAttachState) {
  if (st.autoReleaseTimer) clearTimeout(st.autoReleaseTimer);
  if (!st.holders.has("automation")) return;
  st.autoReleaseTimer = setTimeout(() => {
    void detachDebuggerHolder(tabId, "automation");
  }, AUTOMATION_IDLE_MS);
}

export async function acquireDebuggerHolder(
  tabId: number,
  holderKey: string,
  opts?: { clearForeignFrames?: boolean; focusEmulation?: boolean; interceptFileChooser?: boolean }
) {
  return serializeTab(tabId, async () => {
    let st = tabs.get(tabId);
    const target: chrome.debugger.Debuggee = { tabId };
    if (!st) {
      try {
        await chrome.debugger.attach(target, "1.3");
      } catch (e) {
        const raw = e instanceof Error ? e.message : String(e);
        if (/Another debugger is already attached|different extension|chrome-extension:\/\//i.test(raw)) {
          if (opts?.clearForeignFrames === true && (await clearForeignExtensionIframes(tabId)) > 0) {
            await chrome.debugger.attach(target, "1.3").catch(() => {
              throw new Error(ATTACH_ERROR_HINT);
            });
          } else {
            throw new Error(ATTACH_ERROR_HINT);
          }
        } else {
          throw e instanceof Error ? e : new Error(raw);
        }
      }
      st = { holders: new Set(), domainsEnabled: new Set(), lastLifecycle: new Set() };
      tabs.set(tabId, st);
    }

    st.holders.add(holderKey);
    await enableBaseCdpDomains(tabId, st);
    if (opts?.focusEmulation && !st.domainsEnabled.has("Emulation.setFocusEmulationEnabled")) {
      await chrome.debugger.sendCommand(target, "Emulation.setFocusEmulationEnabled", { enabled: true }).catch(() => {});
      st.domainsEnabled.add("Emulation.setFocusEmulationEnabled");
    }
    if (opts?.interceptFileChooser && !st.domainsEnabled.has("Page.setInterceptFileChooserDialog")) {
      await chrome.debugger.sendCommand(target, "Page.setInterceptFileChooserDialog", { enabled: true }).catch(() => {});
      st.domainsEnabled.add("Page.setInterceptFileChooserDialog");
    }
    if (holderKey === "automation") scheduleAutomationIdleDetach(tabId, st);
    return st;
  });
}

export async function attachDebuggerWithSweep(tabId: number, clearForeignFrames = false) {
  await acquireDebuggerHolder(tabId, "manual", { clearForeignFrames });
}

export async function detachDebuggerHolder(tabId: number, holderKey: string) {
  return serializeTab(tabId, async () => {
    const st = tabs.get(tabId);
    if (!st) return;
    st.holders.delete(holderKey);
    if (holderKey === "automation" && st.autoReleaseTimer) {
      clearTimeout(st.autoReleaseTimer);
      st.autoReleaseTimer = undefined;
    }
    if (st.holders.size > 0) return;
    cleanupTabAttachment(tabId);
    await chrome.debugger.detach({ tabId }).catch(() => {});
  });
}

export async function detachDebugger(tabId: number) {
  return serializeTab(tabId, async () => {
    if (!tabs.has(tabId)) return;
    cleanupTabAttachment(tabId);
    await chrome.debugger.detach({ tabId }).catch(() => {});
  });
}

export async function detachAllHolders(holderKey: string) {
  await Promise.all([...tabs.keys()].map((id) => detachDebuggerHolder(id, holderKey)));
}

export async function toggleErrorCapture(tabId: number) {
  const st = tabs.get(tabId);
  if (st?.holders.has("manual")) {
    await detachDebuggerHolder(tabId, "manual");
    return false;
  }
  await attachDebuggerWithSweep(tabId);
  return true;
}

export async function sendCdpCommand<T = unknown>(
  tabId: number,
  method: string,
  params: Record<string, unknown> = {},
  opts?: { sessionId?: string; holderKey?: string; clearForeignFrames?: boolean; interceptFileChooser?: boolean; focusEmulation?: boolean }
): Promise<T> {
  const holder = opts?.holderKey || "automation";
  await acquireDebuggerHolder(tabId, holder, {
    clearForeignFrames: opts?.clearForeignFrames,
    interceptFileChooser: opts?.interceptFileChooser,
    focusEmulation: opts?.focusEmulation
  });
  return serializeTab(tabId, async () => {
    const st = tabs.get(tabId);
    if (st && holder === "automation") scheduleAutomationIdleDetach(tabId, st);
    const target = (opts?.sessionId ? { tabId, sessionId: opts.sessionId } : { tabId }) as chrome.debugger.Debuggee;
    return (await chrome.debugger.sendCommand(target, method, params)) as T;
  });
}

export async function evaluateInTabViaDebugger(tabId: number, expression: string, sessionId?: string) {
  const res = (await sendCdpCommand<{ result?: { value?: unknown; description?: string }; exceptionDetails?: { text?: string; exception?: { description?: string } } }>(
    tabId,
    "Runtime.evaluate",
    { expression, awaitPromise: true, returnByValue: true },
    { sessionId }
  ));
  if (res.exceptionDetails) {
    throw new Error(res.exceptionDetails.exception?.description || res.exceptionDetails.text || "evaluate 执行异常");
  }
  return res.result?.value ?? res.result?.description ?? null;
}

export async function adoptOrphanDebuggers(): Promise<number[]> {
  if (!chrome.debugger?.getTargets) return [];
  const targets = await chrome.debugger.getTargets().catch(() => []);
  const adopted: number[] = [];
  for (const t of targets) {
    if (t.attached && t.tabId !== undefined && !tabs.has(t.tabId)) {
      const st: TabAttachState = { holders: new Set(["automation"]), domainsEnabled: new Set(), lastLifecycle: new Set() };
      tabs.set(t.tabId, st);
      scheduleAutomationIdleDetach(t.tabId, st);
      void serializeTab(t.tabId, () => enableBaseCdpDomains(t.tabId!, st)).catch(() => {});
      adopted.push(t.tabId);
    }
  }
  return adopted;
}

async function fetchResponseSnippet(tabId: number, requestId: string, mimeType?: string): Promise<string | undefined> {
  if (mimeType && !/json|text|xml|javascript|html|x-www-form-urlencoded/i.test(mimeType)) return undefined;
  try {
    const res = (await chrome.debugger.sendCommand({ tabId }, "Network.getResponseBody", { requestId })) as { body?: string; base64Encoded?: boolean };
    if (!res?.body || res.base64Encoded) return undefined;
    return redactText(res.body.slice(0, 1200));
  } catch { return undefined; }
}

export function initDebuggerListeners() {
  chrome.debugger.onDetach.addListener((s, reason) => {
    if (!s.tabId) return;
    cleanupTabAttachment(s.tabId);
    detachedCallback?.(s.tabId, reason || "detached");
  });
  chrome.tabs.onRemoved.addListener((id) => {
    cleanupTabAttachment(id);
    cErrs.delete(id); nErrs.delete(id); consoleLog.delete(id); netLog.delete(id);
  });
  chrome.debugger.onEvent.addListener((src, method, raw) => {
    const id = src.tabId;
    if (!id || !tabs.has(id)) return;
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    const p = (raw ?? {}) as any;
    const ts = new Date().toISOString();
    const sessionId = (src as chrome.debugger.Debuggee & { sessionId?: string }).sessionId;

    if (method === "Target.attachedToTarget" && p.sessionId) {
      childSessions.set(String(p.sessionId), {
        sessionId: String(p.sessionId),
        tabId: id,
        targetId: String(p.targetInfo?.targetId || ""),
        type: String(p.targetInfo?.type || "iframe"),
        url: redactUrl(String(p.targetInfo?.url || ""))
      });
      if (p.targetInfo?.type === "iframe" || p.targetInfo?.type === "page") {
        void chrome.debugger.sendCommand({ tabId: id, sessionId: String(p.sessionId) }, "Runtime.enable").catch(() => {});
        void chrome.debugger.sendCommand({ tabId: id, sessionId: String(p.sessionId) }, "DOM.enable").catch(() => {});
      }
    } else if (method === "Target.detachedFromTarget" && p.sessionId) {
      childSessions.delete(String(p.sessionId));
    } else if (method === "Page.javascriptDialogOpening") {
      pendingDialogs.set(id, {
        open: true,
        type: p.type || "alert",
        message: redactText(String(p.message || "")),
        defaultPrompt: typeof p.defaultPrompt === "string" ? p.defaultPrompt : undefined,
        url: redactUrl(String(p.url || "")),
        hasBrowserHandler: Boolean(p.hasBrowserHandler),
        timestamp: ts
      });
    } else if (method === "Page.javascriptDialogClosed") {
      pendingDialogs.delete(id);
    } else if (method === "Page.downloadWillBegin" && p.guid) {
      recordDownloadWillBegin(id, String(p.guid), String(p.url || ""), typeof p.suggestedFilename === "string" ? p.suggestedFilename : undefined);
    } else if (method === "Page.lifecycleEvent" && p.name) {
      tabs.get(id)?.lastLifecycle.add(String(p.name));
    } else if (method === "Page.frameStartedNavigating" || method === "Page.frameNavigated") {
      if (!p.frameId || p.frame?.parentId === undefined) tabs.get(id)?.lastLifecycle.clear();
    }

    if (method === "Network.requestWillBeSent" && p.requestId) {
      const rid = String(p.requestId);
      let m = reqMap.get(id);
      if (!m) { m = new Map(); reqMap.set(id, m); }
      const entry: NetworkEntry = { requestId: rid, method: p.request?.method || "GET", url: redactUrl(p.request?.url || ""), timestamp: ts };
      m.set(rid, { method: entry.method, url: entry.url, startTs: Date.now(), entry });
      pushCapped(netLog, id, entry, 250);
      let inf = inflightReqs.get(id);
      if (!inf) { inf = new Set(); inflightReqs.set(id, inf); }
      inf.add(rid);
      if (m.size > 500) {
        const first = m.keys().next().value;
        if (first) m.delete(first);
      }
    } else if (method === "Network.loadingFinished" && p.requestId) {
      const rid = String(p.requestId);
      inflightReqs.get(id)?.delete(rid);
      const tracked = reqMap.get(id)?.get(rid);
      if (tracked?.entry) tracked.entry.durationMs = Date.now() - tracked.startTs;
    } else if (method === "Runtime.exceptionThrown") {
      const text = redactText(p.exceptionDetails?.exception?.description || p.exceptionDetails?.text || "Exception");
      const url = redactUrl(p.exceptionDetails?.url || "");
      const line = typeof p.exceptionDetails?.lineNumber === "number" ? p.exceptionDetails.lineNumber + 1 : undefined;
      pushCapped(consoleLog, id, { level: "exception", text, url, line, timestamp: ts }, 200);
      pushCapped(cErrs, id, { level: "exception", text, url, line, timestamp: ts }, 80);
    } else if (method === "Runtime.consoleAPICalled") {
      const text = redactText((p.args || []).map((a: { value?: unknown; description?: string }) => a?.value ?? a?.description ?? "").join(" ")).slice(0, 2000);
      const level = String(p.type || "log");
      pushCapped(consoleLog, id, { level, text, timestamp: ts }, 200);
      if (level === "error" || level === "assert") pushCapped(cErrs, id, { level, text, timestamp: ts }, 80);
    } else if (method === "Log.entryAdded" && p.entry) {
      const level = String(p.entry.level || "log");
      const text = redactText(String(p.entry.text || "")).slice(0, 2000);
      const url = redactUrl(p.entry.url || "");
      pushCapped(consoleLog, id, { level: `log.${level}`, text, url, timestamp: ts }, 200);
      if (level === "error") pushCapped(cErrs, id, { level: "log.error", text, url, timestamp: ts }, 80);
    } else if (method === "Network.responseReceived" && p.requestId) {
      const rid = String(p.requestId);
      const reqInfo = reqMap.get(id)?.get(rid);
      if (reqInfo?.entry) {
        reqInfo.entry.status = p.response?.status;
        reqInfo.entry.statusText = p.response?.statusText;
        reqInfo.entry.mimeType = p.response?.mimeType;
        reqInfo.entry.failed = (p.response?.status ?? 0) >= 400;
      }
      if ((p.response?.status ?? 0) >= 400) {
        const item: DiagnosticNetworkFailure = {
          method: reqInfo?.method || "HTTP",
          url: redactUrl(p.response.url || reqInfo?.url || ""),
          status: p.response.status,
          statusText: p.response.statusText,
          mimeType: p.response.mimeType,
          requestHeaders: redactHeaders(p.response.requestHeaders),
          timestamp: ts
        };
        pushCapped(nErrs, id, item, 80);
        void fetchResponseSnippet(id, rid, p.response.mimeType).then((snip) => {
          if (snip) item.responseBodySnippet = snip;
        });
      }
    } else if (method === "Network.loadingFailed" && p.requestId) {
      const rid = String(p.requestId);
      inflightReqs.get(id)?.delete(rid);
      const reqInfo = reqMap.get(id)?.get(rid);
      if (reqInfo?.entry) {
        reqInfo.entry.failed = true;
        reqInfo.entry.errorText = p.errorText || "Failed";
        reqInfo.entry.durationMs = Date.now() - reqInfo.startTs;
      }
      pushCapped(nErrs, id, {
        method: reqInfo?.method || "NETWORK",
        url: reqInfo?.url || redactUrl(rid),
        status: 0,
        statusText: p.errorText || "Failed",
        timestamp: ts
      }, 80);
    }

    cdpEventCallback?.({ tabId: id, sessionId, method, params: p });
  });
}
