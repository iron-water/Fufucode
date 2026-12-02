import { redactHeaders, redactText, redactUrl } from "../shared/redaction";
import type { DiagnosticConsoleError, DiagnosticNetworkFailure } from "../shared/protocol";

const attachedTabs = new Set<number>();
const consoleErrors = new Map<number, DiagnosticConsoleError[]>();
const networkFailures = new Map<number, DiagnosticNetworkFailure[]>();

// Pending CDP download GUIDs paired against chrome.downloads
const downloadResolvers = new Map<
  number,
  { resolve: (info: chrome.downloads.DownloadItem) => void; reject: (err: Error) => void }
>();

export function isDebuggerAttached(tabId: number): boolean {
  return attachedTabs.has(tabId);
}

export function getTabDiagnostics(tabId: number): {
  attached: boolean;
  consoleErrors: DiagnosticConsoleError[];
  networkFailures: DiagnosticNetworkFailure[];
} {
  return {
    attached: attachedTabs.has(tabId),
    consoleErrors: [...(consoleErrors.get(tabId) ?? [])],
    networkFailures: [...(networkFailures.get(tabId) ?? [])]
  };
}

export function clearTabDiagnostics(tabId: number): void {
  consoleErrors.delete(tabId);
  networkFailures.delete(tabId);
}

/**
 * OMP foreign-frames sweep: hides third-party extension iframes inside the target tab
 * that cause chrome.debugger.attach to fail with "chrome-extension:// URL of different extension".
 */
export async function sweepForeignExtensionIframes(tabId: number): Promise<number> {
  try {
    const res = await chrome.scripting.executeScript({
      target: { tabId, allFrames: false },
      func: () => {
        let hidden = 0;
        const selfOrigin = location.origin;
        document.querySelectorAll("iframe").forEach((iframe) => {
          const src = iframe.getAttribute("src") || "";
          if (src.startsWith("chrome-extension://") && !src.startsWith(selfOrigin)) {
            iframe.style.setProperty("display", "none", "important");
            iframe.setAttribute("data-fufucode-swept", "1");
            hidden++;
          }
        });
        return hidden;
      }
    });
    return Number(res?.[0]?.result ?? 0);
  } catch {
    return 0;
  }
}

export async function attachDebuggerWithSweep(tabId: number): Promise<void> {
  if (attachedTabs.has(tabId)) return;

  const target: chrome.debugger.Debuggee = { tabId };
  const backoffs = [50, 100, 200, 400];

  for (let attempt = 0; attempt <= backoffs.length; attempt++) {
    try {
      await chrome.debugger.attach(target, "1.3");
      attachedTabs.add(tabId);
      await Promise.allSettled([
        chrome.debugger.sendCommand(target, "Runtime.enable"),
        chrome.debugger.sendCommand(target, "Log.enable"),
        chrome.debugger.sendCommand(target, "Network.enable")
      ]);
      return;
    } catch (err) {
      const msg = err instanceof Error ? err.message : String(err);
      const isForeignExt = msg.includes("chrome-extension://") || msg.includes("different extension");
      if (!isForeignExt || attempt === backoffs.length) {
        throw err;
      }
      await sweepForeignExtensionIframes(tabId);
      await new Promise((r) => setTimeout(r, backoffs[attempt]));
    }
  }
}

export async function detachDebugger(tabId: number): Promise<void> {
  if (!attachedTabs.has(tabId)) return;
  attachedTabs.delete(tabId);
  try {
    await chrome.debugger.detach({ tabId });
  } catch {
    // Already detached
  }
}

export async function toggleErrorCapture(tabId: number): Promise<boolean> {
  if (attachedTabs.has(tabId)) {
    await detachDebugger(tabId);
    return false;
  }
  await attachDebuggerWithSweep(tabId);
  return true;
}

export async function evaluateInTabViaDebugger(
  tabId: number,
  expression: string
): Promise<unknown> {
  await attachDebuggerWithSweep(tabId);
  const res = (await chrome.debugger.sendCommand({ tabId }, "Runtime.evaluate", {
    expression,
    awaitPromise: true,
    returnByValue: true
  })) as { result?: { value?: unknown; description?: string }; exceptionDetails?: { text?: string } };
  if (res.exceptionDetails) {
    throw new Error(res.exceptionDetails.text || "Runtime.evaluate 执行抛出异常");
  }
  return res.result?.value ?? res.result?.description ?? null;
}

function pushConsole(tabId: number, entry: DiagnosticConsoleError) {
  const list = consoleErrors.get(tabId) ?? [];
  list.push(entry);
  if (list.length > 80) list.shift();
  consoleErrors.set(tabId, list);
}

function pushNetwork(tabId: number, entry: DiagnosticNetworkFailure) {
  const list = networkFailures.get(tabId) ?? [];
  list.push(entry);
  if (list.length > 80) list.shift();
  networkFailures.set(tabId, list);
}

export function initDebuggerListeners(): void {
  chrome.debugger.onDetach.addListener((source) => {
    if (typeof source.tabId === "number") attachedTabs.delete(source.tabId);
  });

  chrome.tabs.onRemoved.addListener((tabId) => {
    attachedTabs.delete(tabId);
    clearTabDiagnostics(tabId);
  });

  chrome.debugger.onEvent.addListener((source, method, params) => {
    const tabId = source.tabId;
    if (typeof tabId !== "number" || !attachedTabs.has(tabId)) return;
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    const p = (params ?? {}) as any;

    if (method === "Runtime.exceptionThrown") {
      const ex = p.exceptionDetails;
      const text = redactText(ex?.exception?.description || ex?.text || "Uncaught Exception");
      pushConsole(tabId, {
        level: "exception",
        text,
        url: redactUrl(ex?.url || ""),
        line: typeof ex?.lineNumber === "number" ? ex.lineNumber + 1 : undefined,
        timestamp: new Date().toISOString()
      });
    } else if (method === "Runtime.consoleAPICalled" && (p.type === "error" || p.type === "assert")) {
      const msg = (p.args || [])
        // eslint-disable-next-line @typescript-eslint/no-explicit-any
        .map((a: any) => a?.value ?? a?.description ?? a?.type ?? "")
        .join(" ");
      pushConsole(tabId, {
        level: p.type,
        text: redactText(msg).slice(0, 2000),
        timestamp: new Date().toISOString()
      });
    } else if (method === "Log.entryAdded" && p.entry?.level === "error") {
      pushConsole(tabId, {
        level: "log.error",
        text: redactText(String(p.entry.text || "")).slice(0, 2000),
        url: redactUrl(p.entry.url || ""),
        line: p.entry.lineNumber,
        timestamp: new Date().toISOString()
      });
    } else if (method === "Network.responseReceived" && p.response?.status >= 400) {
      pushNetwork(tabId, {
        method: "HTTP",
        url: redactUrl(p.response.url || ""),
        status: p.response.status,
        statusText: p.response.statusText,
        mimeType: p.response.mimeType,
        requestHeaders: redactHeaders(p.response.requestHeaders),
        timestamp: new Date().toISOString()
      });
    } else if (method === "Network.loadingFailed") {
      pushNetwork(tabId, {
        method: "NETWORK",
        url: redactUrl(String(p.requestId || "")),
        status: 0,
        statusText: p.errorText || "Failed",
        timestamp: new Date().toISOString()
      });
    }
  });

  // Download pairing watcher
  chrome.downloads.onChanged.addListener((delta) => {
    const waiter = downloadResolvers.get(delta.id);
    if (!waiter) return;
    if (delta.state?.current === "complete") {
      downloadResolvers.delete(delta.id);
      chrome.downloads.search({ id: delta.id }).then((items) => {
        if (items[0]) waiter.resolve(items[0]);
      });
    } else if (delta.state?.current === "interrupted") {
      downloadResolvers.delete(delta.id);
      waiter.reject(new Error(delta.error?.current || "下载中断"));
    }
  });
}

export async function startTrackedDownload(url: string, filename?: string): Promise<chrome.downloads.DownloadItem> {
  const id = await chrome.downloads.download({ url, filename });
  return await new Promise<chrome.downloads.DownloadItem>((resolve, reject) => {
    const timer = setTimeout(() => {
      downloadResolvers.delete(id);
      chrome.downloads.search({ id }).then((items) => {
        if (items[0]) resolve(items[0]);
        else reject(new Error("等待下载完成超时"));
      });
    }, 30_000);
    downloadResolvers.set(id, {
      resolve: (item) => {
        clearTimeout(timer);
        resolve(item);
      },
      reject: (err) => {
        clearTimeout(timer);
        reject(err);
      }
    });
  });
}
