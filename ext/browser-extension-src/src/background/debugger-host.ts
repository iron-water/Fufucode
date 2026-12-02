import { redactHeaders, redactText, redactUrl } from "../shared/redaction";
import type { DiagnosticConsoleError, DiagnosticNetworkFailure } from "../shared/protocol";

const attached = new Set<number>();
const cErrs = new Map<number, DiagnosticConsoleError[]>();
const nErrs = new Map<number, DiagnosticNetworkFailure[]>();

const push = <T>(m: Map<number, T[]>, id: number, v: T) => { const l = m.get(id) ?? []; l.push(v); if (l.length > 80) l.shift(); m.set(id, l); };

export const getTabDiagnostics = (tabId: number) => ({ attached: attached.has(tabId), consoleErrors: [...(cErrs.get(tabId) ?? [])], networkFailures: [...(nErrs.get(tabId) ?? [])] });

async function sweepForeignIframes(tabId: number) {
  await chrome.scripting.executeScript({
    target: { tabId, allFrames: false },
    func: () => document.querySelectorAll('iframe[src^="chrome-extension://"]').forEach((f) => {
      if (!(f.getAttribute("src") || "").startsWith(location.origin)) (f as HTMLElement).style.setProperty("display", "none", "important");
    })
  }).catch(() => {});
}

export async function attachDebuggerWithSweep(tabId: number) {
  if (attached.has(tabId)) return;
  const t: chrome.debugger.Debuggee = { tabId };
  for (const ms of [50, 100, 200, 400, -1]) {
    try {
      await chrome.debugger.attach(t, "1.3");
      attached.add(tabId);
      await Promise.allSettled(["Runtime.enable", "Log.enable", "Network.enable"].map((cmd) => chrome.debugger.sendCommand(t, cmd)));
      return;
    } catch (e) {
      if (ms < 0 || !/chrome-extension:\/\/|different extension/i.test(String(e))) throw e;
      await sweepForeignIframes(tabId);
      await new Promise((r) => setTimeout(r, ms));
    }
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

export function initDebuggerListeners() {
  chrome.debugger.onDetach.addListener((s) => s.tabId && attached.delete(s.tabId));
  chrome.tabs.onRemoved.addListener((id) => { attached.delete(id); cErrs.delete(id); nErrs.delete(id); });
  chrome.debugger.onEvent.addListener((src, method, raw) => {
    const id = src.tabId; if (!id || !attached.has(id)) return;
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    const p = (raw ?? {}) as any, ts = new Date().toISOString();
    if (method === "Runtime.exceptionThrown") push(cErrs, id, { level: "exception", text: redactText(p.exceptionDetails?.exception?.description || p.exceptionDetails?.text || "Exception"), url: redactUrl(p.exceptionDetails?.url || ""), timestamp: ts });
    else if (method === "Runtime.consoleAPICalled" && (p.type === "error" || p.type === "assert")) push(cErrs, id, { level: p.type, text: redactText((p.args || []).map((a: { value?: unknown; description?: string }) => a?.value ?? a?.description ?? "").join(" ")).slice(0, 2000), timestamp: ts });
    else if (method === "Log.entryAdded" && p.entry?.level === "error") push(cErrs, id, { level: "log.error", text: redactText(String(p.entry.text || "")).slice(0, 2000), url: redactUrl(p.entry.url || ""), timestamp: ts });
    else if (method === "Network.responseReceived" && p.response?.status >= 400) push(nErrs, id, { method: "HTTP", url: redactUrl(p.response.url || ""), status: p.response.status, statusText: p.response.statusText, requestHeaders: redactHeaders(p.response.requestHeaders), timestamp: ts });
    else if (method === "Network.loadingFailed") push(nErrs, id, { method: "NETWORK", url: redactUrl(String(p.requestId || "")), status: 0, statusText: p.errorText || "Failed", timestamp: ts });
  });
}
