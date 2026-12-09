import { redactHeaders, redactText, redactUrl } from "../shared/redaction";
import type { DiagnosticConsoleError, DiagnosticNetworkFailure } from "../shared/protocol";

const attached = new Set<number>();
const cErrs = new Map<number, DiagnosticConsoleError[]>();
const nErrs = new Map<number, DiagnosticNetworkFailure[]>();
const reqMap = new Map<number, Map<string, { method: string; url: string }>>();

const push = <T>(m: Map<number, T[]>, id: number, v: T) => { const l = m.get(id) ?? []; l.push(v); if (l.length > 80) l.shift(); m.set(id, l); };

export const getTabDiagnostics = (tabId: number) => ({ attached: attached.has(tabId), consoleErrors: [...(cErrs.get(tabId) ?? [])], networkFailures: [...(nErrs.get(tabId) ?? [])] });

export async function attachDebuggerWithSweep(tabId: number) {
  if (attached.has(tabId)) return;
  const t: chrome.debugger.Debuggee = { tabId };
  try {
    await chrome.debugger.attach(t, "1.3");
    attached.add(tabId);
    await Promise.allSettled(["Runtime.enable", "Log.enable", "Network.enable"].map((cmd) => chrome.debugger.sendCommand(t, cmd)));
  } catch (e) {
    const raw = e instanceof Error ? e.message : String(e);
    if (/Another debugger is already attached|different extension|chrome-extension:\/\//i.test(raw)) {
      throw new Error("附加调试器失败：当前标签页已被 F12 DevTools 或其他扩展占用调试权限，请关闭 F12 / 冲突扩展后重试。");
    }
    throw e instanceof Error ? e : new Error(raw);
  }
}

export async function detachDebugger(tabId: number) {
  if (!attached.delete(tabId)) return;
  await chrome.debugger.detach({ tabId }).catch(() => {});
}

export async function toggleErrorCapture(tabId: number) {
  if (attached.has(tabId)) { await detachDebugger(tabId); return false; }
  await attachDebuggerWithSweep(tabId); return true;
}

export async function evaluateInTabViaDebugger(tabId: number, expression: string) {
  await attachDebuggerWithSweep(tabId);
  const res = (await chrome.debugger.sendCommand({ tabId }, "Runtime.evaluate", { expression, awaitPromise: true, returnByValue: true })) as { result?: { value?: unknown; description?: string }; exceptionDetails?: { text?: string } };
  if (res.exceptionDetails) throw new Error(res.exceptionDetails.text || "evaluate 执行异常");
  return res.result?.value ?? res.result?.description ?? null;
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
  chrome.debugger.onDetach.addListener((s) => {
    if (!s.tabId) return;
    attached.delete(s.tabId);
    reqMap.delete(s.tabId);
  });
  chrome.tabs.onRemoved.addListener((id) => { attached.delete(id); cErrs.delete(id); nErrs.delete(id); reqMap.delete(id); });
  chrome.debugger.onEvent.addListener((src, method, raw) => {
    const id = src.tabId; if (!id || !attached.has(id)) return;
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    const p = (raw ?? {}) as any, ts = new Date().toISOString();
    if (method === "Network.requestWillBeSent" && p.requestId) {
      let m = reqMap.get(id);
      if (!m) { m = new Map(); reqMap.set(id, m); }
      m.set(String(p.requestId), { method: p.request?.method || "GET", url: redactUrl(p.request?.url || "") });
      if (m.size > 500) {
        const first = m.keys().next().value;
        if (first) m.delete(first);
      }
      return;
    }
    if (method === "Runtime.exceptionThrown") push(cErrs, id, { level: "exception", text: redactText(p.exceptionDetails?.exception?.description || p.exceptionDetails?.text || "Exception"), url: redactUrl(p.exceptionDetails?.url || ""), line: typeof p.exceptionDetails?.lineNumber === "number" ? p.exceptionDetails.lineNumber + 1 : undefined, timestamp: ts });
    else if (method === "Runtime.consoleAPICalled" && (p.type === "error" || p.type === "assert")) push(cErrs, id, { level: p.type, text: redactText((p.args || []).map((a: { value?: unknown; description?: string }) => a?.value ?? a?.description ?? "").join(" ")).slice(0, 2000), timestamp: ts });
    else if (method === "Log.entryAdded" && p.entry?.level === "error") push(cErrs, id, { level: "log.error", text: redactText(String(p.entry.text || "")).slice(0, 2000), url: redactUrl(p.entry.url || ""), timestamp: ts });
    else if (method === "Network.responseReceived" && p.response?.status >= 400) {
      const reqInfo = reqMap.get(id)?.get(String(p.requestId || ""));
      const item: DiagnosticNetworkFailure = {
        method: reqInfo?.method || "HTTP",
        url: redactUrl(p.response.url || reqInfo?.url || ""),
        status: p.response.status,
        statusText: p.response.statusText,
        mimeType: p.response.mimeType,
        requestHeaders: redactHeaders(p.response.requestHeaders),
        timestamp: ts
      };
      push(nErrs, id, item);
      if (p.requestId) {
        void fetchResponseSnippet(id, String(p.requestId), p.response.mimeType).then((snip) => {
          if (snip) item.responseBodySnippet = snip;
        });
      }
    }
    else if (method === "Network.loadingFailed") {
      const reqInfo = reqMap.get(id)?.get(String(p.requestId || ""));
      push(nErrs, id, {
        method: reqInfo?.method || "NETWORK",
        url: reqInfo?.url || redactUrl(String(p.requestId || "")),
        status: 0,
        statusText: p.errorText || "Failed",
        timestamp: ts
      });
    }
  });
}
