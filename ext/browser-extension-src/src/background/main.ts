import { STORAGE_KEYS } from "../shared/constants";
import { redactText, redactUrl, requiresExtensionConfirmation } from "../shared/redaction";
import { detectDevSiteContext } from "../shared/selectors";
import type {
  InspectProResult,
  PendingConfirmationRequest,
  RelayHostEndpoint,
  RemoteHostProfile,
  ShortcutWorkflow
} from "../shared/protocol";
import { NativeRelayClient, type NativeReverseCommand } from "./native-relay";
import {
  callHostHttp,
  discoverAllHosts,
  loadRemoteProfiles,
  pairHostWithCode,
  saveRemoteProfiles,
  toWebSocketUrl
} from "./remote-relay";
import {
  ensureTabInChatGroup,
  getGroupLabelForTab,
  getTabOwner,
  isRestrictedTabUrl,
  listOpenTabs,
  openOrFocusFullTab,
  setTabOwner
} from "./tab-groups";
import {
  animatePointerClick,
  clearOverlayNeedsYou,
  ensureOverlay,
  ensureScriptInjected,
  hideOverlayWorking,
  showOverlayNeedsYou,
  showOverlayWorking
} from "./overlay-host";
import {
  captureVisibleTabPng,
  getRunScreenshots,
  recordRunScreenshot,
  runInspectProPick,
  runRegionCapturePick
} from "./capture";
import {
  detachDebugger,
  evaluateInTabViaDebugger,
  getTabDiagnostics,
  initDebuggerListeners,
  toggleErrorCapture
} from "./debugger-host";
import {
  appendRecordedStep,
  clearTeachRecording,
  deleteShortcut,
  getTeachState,
  listShortcuts,
  saveShortcut,
  setTeachListener,
  startTeachRecording,
  stopTeachRecording,
  synthesizeShortcutPrompt
} from "./teach";
import { initScheduleListener, syncAllShortcutAlarms } from "./schedules";
import { encodeFramesToGif } from "./gif";
import { initContextMenus } from "./context-menus";
import { notifyUser } from "./notifications";

const nativeRelay = new NativeRelayClient();
const panelPorts = new Set<chrome.runtime.Port>();

let hostsCache: RelayHostEndpoint[] = [];
let selectedHostId: string | null = null;
let activeSessionId: string | null = null;
let activeProjectPath: string | null = null;

// Active WebSockets
let reverseWs: WebSocket | null = null;
let reverseWsHostId: string | null = null;
let longPollAbort: AbortController | null = null;

let sessionWs: WebSocket | null = null;
let sessionWsKey: string | null = null;
const sessionLastSeq = new Map<string, number>();

// Extension-side forced confirmation queue for Reverse Browser-Use
const pendingConfirmations = new Map<
  string,
  { request: PendingConfirmationRequest; resolve: (approved: boolean) => void; timer: ReturnType<typeof setTimeout> }
>();

chrome.sidePanel?.setPanelBehavior?.({ openPanelOnActionClick: true }).catch(() => {});

initDebuggerListeners();
initContextMenus(handleContextMenu);
initScheduleListener(handleScheduledWorkflow);

setTeachListener(() => {
  broadcastToPanels({ t: "teach:state", state: getTeachState() });
});

nativeRelay.onStateChanged = (connected, error) => {
  broadcastToPanels({ t: "native:state", connected, error });
  if (!connected) nativeRelay.scheduleReconnect(4000);
};

nativeRelay.onEvent = (ev) => {
  sessionLastSeq.set(ev.sessionId, ev.seq);
  broadcastToPanels({
    t: "relay:frame",
    sessionId: ev.sessionId,
    frame: {
      seq: ev.seq,
      t: ev.eventType,
      payload: ev.payload,
      ts: ev.timestampUtc
    }
  });
};

nativeRelay.onReverseCommand = (cmd: NativeReverseCommand) => {
  void handleInboundReverseCommand(cmd.action, cmd.arguments ?? {}, async (ok, result, error) => {
    nativeRelay.sendReverseResult(
      cmd.id,
      ok ? result : { ok: false, error: error || "执行失败" }
    );
  });
};

chrome.runtime.onConnect.addListener((port) => {
  if (port.name !== "fufucode-panel") return;
  panelPorts.add(port);
  port.onDisconnect.addListener(() => {
    panelPorts.delete(port);
  });
});

chrome.tabs.onActivated.addListener((info) => {
  chrome.tabs
    .get(info.tabId)
    .then((tab) => {
      broadcastToPanels({
        t: "tab:activeChanged",
        tab: {
          tabId: tab.id,
          title: tab.title || "",
          url: redactUrl(tab.url || ""),
          siteContext: detectDevSiteContext(tab.url)
        }
      });
    })
    .catch(() => {});
});

chrome.commands.onCommand.addListener(async (command) => {
  const active = await getCurrentActiveTab();
  if (command === "open-fulltab") {
    await openOrFocusFullTab();
    return;
  }
  if (!active || typeof active.id !== "number") return;
  if (command === "capture-region") {
    try {
      const cap = await runRegionCapturePick(active.id);
      if (!cap.cancelled && cap.dataUrl) {
        broadcastToPanels({
          t: "draft:attachment",
          dataUrl: cap.dataUrl,
          note: cap.note || "",
          title: active.title || "",
          url: redactUrl(active.url || "")
        });
      }
    } catch (err) {
      await notifyUser("截图失败", err instanceof Error ? err.message : String(err), 2);
    }
  } else if (command === "inspect-element") {
    try {
      const inspect = await runInspectProPick(active.id);
      if (!("cancelled" in inspect)) {
        broadcastToPanels({
          t: "draft:inspect",
          inspect,
          title: active.title || "",
          url: redactUrl(active.url || "")
        });
      }
    } catch (err) {
      await notifyUser("Inspect Pro 失败", err instanceof Error ? err.message : String(err), 2);
    }
  }
});

chrome.runtime.onMessage.addListener((msg, sender, sendResponse) => {
  if (!msg || typeof msg.t !== "string") return false;
  if (msg.target === "offscreen") return false;

  if (msg.t === "overlay:stopRequested") {
    if (activeSessionId) {
      void proxySessionRpc("POST", `/api/sessions/${encodeURIComponent(activeSessionId)}/stop`, "stop", {
        sessionId: activeSessionId
      }).catch(() => {});
    }
    sendResponse({ ok: true });
    return false;
  }

  if (msg.t === "recorder:step") {
    appendRecordedStep(msg.step);
    sendResponse({ ok: true });
    return false;
  }

  handlePanelRpc(msg, sender)
    .then((res) => sendResponse(res))
    .catch((err) => sendResponse({ ok: false, error: err instanceof Error ? err.message : String(err) }));
  return true;
});

function broadcastToPanels(payload: unknown): void {
  for (const port of panelPorts) {
    try {
      port.postMessage(payload);
    } catch {
      panelPorts.delete(port);
    }
  }
}

async function getCurrentActiveTab(): Promise<chrome.tabs.Tab | null> {
  const [tab] = await chrome.tabs.query({ active: true, lastFocusedWindow: true });
  return tab ?? null;
}

async function refreshHosts(): Promise<RelayHostEndpoint[]> {
  hostsCache = await discoverAllHosts(nativeRelay);
  if (!selectedHostId || !hostsCache.some((h) => h.id === selectedHostId)) {
    const saved = await chrome.storage.local.get(STORAGE_KEYS.activeTarget);
    const desired = saved[STORAGE_KEYS.activeTarget]?.hostId;
    selectedHostId =
      hostsCache.find((h) => h.id === desired)?.id ??
      hostsCache.find((h) => h.hostType === "app" || h.hostType === "fui")?.id ??
      hostsCache[0]?.id ??
      null;
  }
  const activeHost = getSelectedHost();
  if (activeHost && activeHost.hostType !== "native") {
    ensureReverseConnection(activeHost);
  } else {
    closeReverseConnections();
  }
  return hostsCache;
}

function getSelectedHost(): RelayHostEndpoint | null {
  if (!selectedHostId) return hostsCache[0] ?? null;
  return hostsCache.find((h) => h.id === selectedHostId) ?? hostsCache[0] ?? null;
}

async function selectHost(hostId: string): Promise<RelayHostEndpoint | null> {
  selectedHostId = hostId;
  await chrome.storage.local.set({ [STORAGE_KEYS.activeTarget]: { hostId, sessionId: activeSessionId } });
  const h = getSelectedHost();
  if (h && h.hostType !== "native") {
    ensureReverseConnection(h);
  } else {
    closeReverseConnections();
  }
  closeSessionStream();
  return h;
}

function closeReverseConnections(): void {
  reverseWsHostId = null;
  if (reverseWs) {
    try {
      reverseWs.close();
    } catch {
      // Ignore
    }
    reverseWs = null;
  }
  if (longPollAbort) {
    longPollAbort.abort();
    longPollAbort = null;
  }
}

function ensureReverseConnection(host: RelayHostEndpoint): void {
  if (host.hostType === "native") return;
  if (reverseWsHostId === host.id && reverseWs && reverseWs.readyState <= WebSocket.OPEN) return;
  closeReverseConnections();
  reverseWsHostId = host.id;

  const wsUrl = toWebSocketUrl(host.url, "/api/reverse-browser");
  const protocols = host.token ? ["fufucode", host.token] : ["fufucode"];
  try {
    const ws = new WebSocket(wsUrl, protocols);
    reverseWs = ws;

    ws.onopen = async () => {
      const tabs = await listOpenTabs().catch(() => []);
      const active = tabs.find((t) => t.active);
      ws.send(
        JSON.stringify({
          t: "handshake",
          clientId: `fufucode-ext-${chrome.runtime.id}`,
          browser: navigator.userAgent.includes("Edg/") ? "Edge" : "Chrome",
          browserVersion: "MV3",
          tabCount: tabs.length,
          activeUrl: active?.url || "",
          capabilities: ["dom", "screenshot", "debugger", "inspect-pro", "tab-groups"]
        })
      );
      broadcastToPanels({ t: "host:reverseState", connected: true, mode: "websocket", hostId: host.id });
    };

    ws.onmessage = (ev) => {
      try {
        const msg = JSON.parse(String(ev.data));
        if (msg.t === "command") {
          void handleInboundReverseCommand(msg.action, msg.arguments ?? {}, async (ok, result, error) => {
            if (ws.readyState === WebSocket.OPEN) {
              ws.send(JSON.stringify({ t: "result", id: msg.id, ok, result, error }));
            } else {
              await callHostHttp(host, "POST", "/api/result", { id: msg.id, ok, result, error }).catch(() => {});
            }
          });
        }
      } catch {
        // Ignore malformed
      }
    };

    ws.onclose = () => {
      if (reverseWs === ws) {
        reverseWs = null;
        broadcastToPanels({ t: "host:reverseState", connected: false, mode: "disconnected", hostId: host.id });
        // Fall back to HTTP long-poll when WebSocket fails
        if (reverseWsHostId === host.id) {
          startHttpLongPollFallback(host);
        }
      }
    };
  } catch {
    startHttpLongPollFallback(host);
  }
}

function startHttpLongPollFallback(host: RelayHostEndpoint): void {
  if (longPollAbort) longPollAbort.abort();
  const ac = new AbortController();
  longPollAbort = ac;

  void (async () => {
    try {
      const tabs = await listOpenTabs().catch(() => []);
      const active = tabs.find((t) => t.active);
      await callHostHttp(host, "POST", "/api/extension/handshake", {
        clientId: `fufucode-ext-${chrome.runtime.id}`,
        browser: "Chrome",
        browserVersion: "MV3",
        tabCount: tabs.length,
        activeUrl: active?.url || "",
        capabilities: ["dom", "screenshot"]
      });
    } catch {
      return;
    }

    while (!ac.signal.aborted && reverseWsHostId === host.id) {
      try {
        const res = await fetch(`${host.url}/api/next`, {
          headers: host.token ? { Authorization: `Bearer ${host.token}` } : {},
          signal: ac.signal
        });
        if (!res.ok) {
          await new Promise((r) => setTimeout(r, 2500));
          continue;
        }
        const text = await res.text();
        if (!text) continue;
        const cmd = JSON.parse(text);
        if (cmd && cmd.id && cmd.action) {
          await handleInboundReverseCommand(cmd.action, cmd.arguments ?? {}, async (ok, result, error) => {
            await callHostHttp(host, "POST", "/api/result", { id: cmd.id, ok, result, error }).catch(() => {});
          });
        }
      } catch {
        if (ac.signal.aborted) break;
        await new Promise((r) => setTimeout(r, 2000));
      }
    }
  })();
}

function closeSessionStream(): void {
  sessionWsKey = null;
  if (sessionWs) {
    try {
      sessionWs.close();
    } catch {
      // Ignore
    }
    sessionWs = null;
  }
}

function ensureSessionStream(host: RelayHostEndpoint, sessionId: string): void {
  if (host.hostType === "native") return;
  const key = `${host.id}:${sessionId}`;
  if (sessionWsKey === key && sessionWs && sessionWs.readyState <= WebSocket.OPEN) return;
  closeSessionStream();
  sessionWsKey = key;

  const lastSeq = sessionLastSeq.get(sessionId) ?? 0;
  const url = new URL(toWebSocketUrl(host.url, `/api/sessions/${encodeURIComponent(sessionId)}/events`));
  if (lastSeq > 0) url.searchParams.set("lastSeq", String(lastSeq));
  const protocols = host.token ? ["fufucode", host.token] : ["fufucode"];
  const ws = new WebSocket(url.toString(), protocols);
  sessionWs = ws;

  ws.onmessage = (ev) => {
    try {
      const data = JSON.parse(String(ev.data));
      if (typeof data.seq === "number") sessionLastSeq.set(sessionId, data.seq);
      broadcastToPanels({ t: "relay:frame", sessionId, frame: data });
    } catch {
      // Ignore
    }
  };

  ws.onclose = () => {
    if (sessionWs === ws) {
      sessionWs = null;
      setTimeout(() => {
        if (sessionWsKey === key && getSelectedHost()?.id === host.id) {
          ensureSessionStream(host, sessionId);
        }
      }, 2500);
    }
  };
}

async function getCustomSensitiveDomains(): Promise<string[]> {
  const data = await chrome.storage.local.get(STORAGE_KEYS.sensitiveDomains);
  return Array.isArray(data[STORAGE_KEYS.sensitiveDomains])
    ? (data[STORAGE_KEYS.sensitiveDomains] as string[])
    : [];
}

async function waitForExtensionConfirmation(params: {
  tabId: number;
  url: string;
  action: string;
  reason: string;
  summary: string;
}): Promise<boolean> {
  const confirmId = `ext_conf_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 6)}`;
  let domain = "";
  try {
    domain = new URL(params.url).hostname;
  } catch {
    domain = "unknown";
  }

  const request: PendingConfirmationRequest = {
    confirmId,
    tabId: params.tabId,
    url: redactUrl(params.url),
    domain,
    action: params.action,
    reason: params.reason,
    summary: params.summary,
    createdAtMs: Date.now()
  };

  await showOverlayNeedsYou(params.tabId, `需要你在扩展侧确认：${params.action}`);
  await notifyUser("Fufucode 安全确认", `${domain}: ${params.reason}`, 2);
  broadcastToPanels({ t: "reverse:confirmRequested", request });

  try {
    return await new Promise<boolean>((resolve) => {
      const timer = setTimeout(() => {
        pendingConfirmations.delete(confirmId);
        broadcastToPanels({ t: "reverse:confirmClosed", confirmId });
        resolve(false);
      }, 60_000);
      pendingConfirmations.set(confirmId, { request, resolve, timer });
    });
  } finally {
    await clearOverlayNeedsYou(params.tabId);
  }
}

async function handleInboundReverseCommand(
  action: string,
  args: Record<string, unknown>,
  reply: (ok: boolean, result: unknown, error?: string) => Promise<void>
): Promise<void> {
  try {
    let tab: chrome.tabs.Tab | null = null;
    if (typeof args.tabId === "number") {
      tab = await chrome.tabs.get(args.tabId).catch(() => null);
    }
    if (!tab) {
      tab = await getCurrentActiveTab();
    }
    if (action === "open_url" || action === "navigate") {
      const rawUrl = String(args.url || "");
      if (!/^https?:\/\//i.test(rawUrl)) {
        await reply(false, null, "仅允许导航到 http/https 地址。");
        return;
      }
      if (!tab || typeof tab.id !== "number" || isRestrictedTabUrl(tab.url)) {
        tab = await chrome.tabs.create({ url: rawUrl, active: true });
      } else {
        tab = (await chrome.tabs.update(tab.id, { url: rawUrl })) ?? tab;
      }
      if (tab && typeof tab.id === "number") {
        await ensureTabInChatGroup(tab.id, activeSessionId || "default", activeSessionId?.slice(0, 8));
      }
      await reply(true, { ok: true, tabId: tab?.id, url: redactUrl(rawUrl) });
      return;
    }

    if (!tab || typeof tab.id !== "number") {
      await reply(false, null, "没有可操作的目标浏览器标签页。");
      return;
    }
    const tabId = tab.id;
    if (isRestrictedTabUrl(tab.url)) {
      await reply(false, null, `受保护系统页面禁止自动化控制：${tab.url}`);
      return;
    }

    const customSensitive = await getCustomSensitiveDomains();
    const riskCheck = requiresExtensionConfirmation({
      action,
      argumentsObj: args,
      url: tab.url,
      selector: typeof args.selector === "string" ? args.selector : undefined,
      targetText: typeof args.targetText === "string" ? args.targetText : undefined,
      customSensitiveDomains: customSensitive
    });

    if (riskCheck.required && args.__confirmed !== true) {
      const approved = await waitForExtensionConfirmation({
        tabId,
        url: tab.url || "",
        action,
        reason: riskCheck.reason,
        summary: `${action} ${JSON.stringify(args).slice(0, 140)}`
      });
      if (!approved) {
        await reply(false, null, `扩展侧安全闸门已拒绝操作：${riskCheck.reason}`);
        return;
      }
    }

    await ensureTabInChatGroup(tabId, activeSessionId || "default", "协同");
    const groupLabel = await getGroupLabelForTab(tabId);
    await showOverlayWorking(tabId, `Fufucode · ${action}`, groupLabel);

    try {
      if (action === "screenshot") {
        const dataUrl = await captureVisibleTabPng(tabId);
        recordRunScreenshot(activeSessionId || "default", dataUrl);
        await reply(true, {
          ok: true,
          url: redactUrl(tab.url || ""),
          title: tab.title || "",
          image: dataUrl
        });
        return;
      }

      if (action === "evaluate") {
        const expr = String(args.script || args.expression || "");
        const value = await evaluateInTabViaDebugger(tabId, expr);
        await reply(true, { ok: true, value });
        return;
      }

      await ensureScriptInjected(tabId, ["content/dom-agent.js"]);
      const resArr = await chrome.scripting.executeScript({
        target: { tabId },
        args: [action, args],
        func: async (act: string, a: Record<string, unknown>) => {
          return await window.__fufucodeDomAgent?.performAction(act, a);
        }
      });
      // eslint-disable-next-line @typescript-eslint/no-explicit-any
      const res = resArr?.[0]?.result as any;
      if (res?.point && typeof res.point.x === "number" && typeof res.point.y === "number") {
        await animatePointerClick(tabId, res.point.x, res.point.y, action);
      }
      await reply(Boolean(res?.ok !== false), res ?? { ok: true }, res?.error);
    } finally {
      await hideOverlayWorking(tabId);
    }
  } catch (err) {
    await reply(false, null, err instanceof Error ? err.message : String(err));
  }
}

async function proxySessionRpc<T = unknown>(
  method: "GET" | "POST" | "PATCH" | "DELETE",
  httpPath: string,
  nativeAction: string,
  nativeParams: Record<string, unknown> = {},
  httpBody?: unknown
): Promise<T> {
  await refreshHosts();
  const host = getSelectedHost();
  if (!host) throw new Error("尚未连接任何 Fufucode 宿主。请启动 Fufucode.App / FUI / CLI 或在设置中添加远程宿主。");
  if (host.hostType === "native") {
    return await nativeRelay.request<T>(nativeAction, nativeParams);
  }
  return await callHostHttp<T>(host, method, httpPath, httpBody);
}

async function handleContextMenu(menuId: string, tab: chrome.tabs.Tab, selectionText?: string): Promise<void> {
  if (typeof tab.id !== "number") return;
  try {
    if (menuId === "fufucode-send-selection" && selectionText) {
      await deliverCollect({
        title: tab.title || "选中文本",
        url: redactUrl(tab.url || ""),
        kind: "网页划词",
        content: redactText(selectionText)
      });
    } else if (menuId === "fufucode-collect-page") {
      const mdPayload = await collectTabMarkdown(tab.id);
      await deliverCollect({
        title: mdPayload.title,
        url: mdPayload.url,
        kind: "整页 Markdown",
        content: mdPayload.content
      });
    } else if (menuId === "fufucode-inspect-pro") {
      const inspect = await runInspectProPick(tab.id);
      if (!("cancelled" in inspect)) {
        broadcastToPanels({ t: "draft:inspect", inspect, title: tab.title || "", url: redactUrl(tab.url || "") });
      }
    } else if (menuId === "fufucode-capture-region") {
      const cap = await runRegionCapturePick(tab.id);
      if (!cap.cancelled && cap.dataUrl) {
        broadcastToPanels({
          t: "draft:attachment",
          dataUrl: cap.dataUrl,
          note: cap.note || "",
          title: tab.title || "",
          url: redactUrl(tab.url || "")
        });
      }
    }
  } catch (err) {
    await notifyUser("右键采集失败", err instanceof Error ? err.message : String(err), 2);
  }
}

async function collectTabMarkdown(tabId: number): Promise<{ title: string; url: string; content: string; devErrors: string[] }> {
  await ensureScriptInjected(tabId, ["content/collector.js"]);
  const res = await chrome.scripting.executeScript({
    target: { tabId },
    func: () => window.__fufucodeCollect?.() ?? null
  });
  const col = res?.[0]?.result as {
    title: string;
    url: string;
    selection: string;
    markdown: string;
    devErrors: string[];
  } | null;
  if (!col) throw new Error("页面正文采集失败。");
  const sections: string[] = [];
  if (col.devErrors.length) {
    sections.push("## 检测到的本地开发错误遮罩", ...col.devErrors);
  }
  if (col.selection) {
    sections.push("## 当前选中文本", col.selection);
  }
  if (col.markdown) {
    sections.push("## 正文提纯 (Markdown)", col.markdown);
  }
  return {
    title: col.title,
    url: col.url,
    content: sections.join("\n\n"),
    devErrors: col.devErrors
  };
}

async function deliverCollect(payload: {
  title: string;
  url: string;
  kind?: string;
  selector?: string;
  content: string;
  images?: { data: string; mimeType: string; caption?: string }[];
  metadata?: unknown;
}): Promise<{ ok: boolean; message?: string }> {
  await refreshHosts();
  const host = getSelectedHost();
  if (!host) throw new Error("当前没有可用 Fufucode 宿主。");

  if (host.hostType === "native") {
    broadcastToPanels({ t: "draft:collect", payload });
    return { ok: true, message: "已发送到侧栏草稿。" };
  }

  return await callHostHttp<{ ok: boolean; message?: string }>(host, "POST", "/api/extension/collect", {
    ...payload,
    targetSessionId: activeSessionId || undefined
  });
}

async function handleScheduledWorkflow(sc: ShortcutWorkflow): Promise<void> {
  if (!activeSessionId) {
    throw new Error("未选中可执行定时任务的会话，请在侧栏中至少打开一个会话。");
  }
  const activeTab = await getCurrentActiveTab();
  const prefix = activeTab ? `<chrome-tab id="${activeTab.id}" title="${activeTab.title || ""}" url="${redactUrl(activeTab.url || "")}" />\n\n` : "";
  await proxySessionRpc(
    "POST",
    `/api/sessions/${encodeURIComponent(activeSessionId)}/prompt`,
    "prompt",
    { sessionId: activeSessionId, text: prefix + sc.prompt },
    { text: prefix + sc.prompt }
  );
}

// eslint-disable-next-line @typescript-eslint/no-explicit-any
async function handlePanelRpc(msg: any, _sender: chrome.runtime.MessageSender): Promise<unknown> {
  switch (msg.t) {
    case "panel:init": {
      const hosts = await refreshHosts();
      const [tabs, activeTab, shortcuts, customSensitive] = await Promise.all([
        listOpenTabs(),
        getCurrentActiveTab(),
        listShortcuts(),
        getCustomSensitiveDomains()
      ]);
      const host = getSelectedHost();
      if (host && host.hostType !== "native" && activeSessionId) {
        ensureSessionStream(host, activeSessionId);
      }
      return {
        ok: true,
        hosts,
        selectedHostId: host?.id ?? null,
        activeSessionId,
        activeProjectPath,
        nativeConnected: nativeRelay.isConnected,
        nativeError: nativeRelay.error,
        tabs,
        activeTab: activeTab
          ? {
              tabId: activeTab.id,
              title: activeTab.title || "",
              url: redactUrl(activeTab.url || ""),
              siteContext: detectDevSiteContext(activeTab.url)
            }
          : null,
        teachState: getTeachState(),
        shortcuts,
        customSensitiveDomains: customSensitive,
        pendingConfirmations: Array.from(pendingConfirmations.values()).map((x) => x.request)
      };
    }

    case "hosts:refresh":
      return { ok: true, hosts: await refreshHosts(), selectedHostId: getSelectedHost()?.id ?? null };

    case "hosts:select": {
      const h = await selectHost(String(msg.hostId || ""));
      return { ok: true, host: h };
    }

    case "hosts:pairRemote": {
      const url = String(msg.url || "").trim().replace(/\/+$/, "");
      const code = String(msg.code || "").trim();
      const label = String(msg.label || url).trim();
      const paired = await pairHostWithCode({ url, code, label });
      if (!paired.ok || !paired.token) return { ok: false, error: paired.error || "配对失败" };
      const list = await loadRemoteProfiles();
      const profile: RemoteHostProfile = {
        id: `remote:${paired.deviceId || Date.now()}`,
        label,
        url,
        token: paired.token,
        deviceId: paired.deviceId,
        createdAtUtc: new Date().toISOString()
      };
      await saveRemoteProfiles([profile, ...list.filter((x) => x.url !== url)]);
      await refreshHosts();
      await selectHost(profile.id);
      return { ok: true, profile };
    }

    case "hosts:removeRemote": {
      const list = await loadRemoteProfiles();
      await saveRemoteProfiles(list.filter((x) => x.id !== msg.id));
      await refreshHosts();
      return { ok: true };
    }

    case "session:workspaceTree":
      return { ok: true, tree: await proxySessionRpc("GET", "/api/workspace/tree", "workspaceTree") };

    case "session:registerProject":
      return {
        ok: true,
        project: await proxySessionRpc("POST", "/api/projects", "registerProject", { path: msg.path }, { path: msg.path })
      };

    case "session:create": {
      const snap = await proxySessionRpc(
        "POST",
        "/api/sessions",
        "createSession",
        { project: msg.project, backend: msg.backend, name: msg.name },
        { project: msg.project, backend: msg.backend, name: msg.name }
      );
      // eslint-disable-next-line @typescript-eslint/no-explicit-any
      const sid = (snap as any)?.session?.id;
      if (sid) {
        activeSessionId = sid;
        // eslint-disable-next-line @typescript-eslint/no-explicit-any
        activeProjectPath = (snap as any)?.session?.projectPath ?? null;
        const h = getSelectedHost();
        if (h && h.hostType !== "native") ensureSessionStream(h, sid);
      }
      return { ok: true, snapshot: snap };
    }

    case "session:open": {
      const sid = String(msg.sessionId || "");
      const snap = await proxySessionRpc(
        "GET",
        `/api/sessions/${encodeURIComponent(sid)}/snapshot`,
        "openSession",
        { sessionId: sid }
      );
      activeSessionId = sid;
      // eslint-disable-next-line @typescript-eslint/no-explicit-any
      activeProjectPath = (snap as any)?.session?.projectPath ?? null;
      await chrome.storage.local.set({ [STORAGE_KEYS.activeTarget]: { hostId: selectedHostId, sessionId: sid } });
      const h = getSelectedHost();
      if (h && h.hostType !== "native") ensureSessionStream(h, sid);
      return { ok: true, snapshot: snap };
    }

    case "session:getEntries":
      return {
        ok: true,
        data: await proxySessionRpc(
          "GET",
          `/api/sessions/${encodeURIComponent(msg.sessionId)}/entries?before=${encodeURIComponent(msg.before || "")}&limit=${msg.limit || 30}`,
          "getEntries",
          { sessionId: msg.sessionId, before: msg.before, limit: msg.limit || 30 }
        )
      };

    case "session:patch":
      return {
        ok: true,
        snapshot: await proxySessionRpc(
          "PATCH",
          `/api/sessions/${encodeURIComponent(msg.sessionId)}`,
          "patchSession",
          { sessionId: msg.sessionId, name: msg.name, archived: msg.archived },
          { name: msg.name, archived: msg.archived }
        )
      };

    case "session:fork":
      return {
        ok: true,
        snapshot: await proxySessionRpc(
          "POST",
          `/api/sessions/${encodeURIComponent(msg.sessionId)}/fork`,
          "forkSession",
          { sessionId: msg.sessionId, entryId: msg.entryId },
          { entryId: msg.entryId }
        )
      };

    case "session:delete":
      await proxySessionRpc(
        "DELETE",
        `/api/sessions/${encodeURIComponent(msg.sessionId)}`,
        "deleteSession",
        { sessionId: msg.sessionId }
      );
      if (activeSessionId === msg.sessionId) activeSessionId = null;
      return { ok: true };

    case "session:prompt": {
      const sid = String(msg.sessionId || activeSessionId || "");
      return await proxySessionRpc(
        "POST",
        `/api/sessions/${encodeURIComponent(sid)}/${msg.steer ? "steer" : "prompt"}`,
        msg.steer ? "steer" : "prompt",
        { sessionId: sid, text: msg.text, steer: Boolean(msg.steer), followUp: Boolean(msg.followUp), images: msg.images },
        { text: msg.text, steer: Boolean(msg.steer), followUp: Boolean(msg.followUp), images: msg.images }
      );
    }

    case "session:stop":
      return await proxySessionRpc(
        "POST",
        `/api/sessions/${encodeURIComponent(msg.sessionId)}/stop`,
        "stop",
        { sessionId: msg.sessionId }
      );

    case "session:dequeueLast":
      return await proxySessionRpc(
        "DELETE",
        `/api/sessions/${encodeURIComponent(msg.sessionId)}/queue/last`,
        "dequeueLast",
        { sessionId: msg.sessionId }
      );

    case "session:getModels":
      return {
        ok: true,
        data: await proxySessionRpc(
          "GET",
          `/api/models?sessionId=${encodeURIComponent(msg.sessionId || "")}`,
          "getModels",
          { sessionId: msg.sessionId }
        )
      };

    case "session:setModel":
      return {
        ok: true,
        snapshot: await proxySessionRpc(
          "POST",
          `/api/sessions/${encodeURIComponent(msg.sessionId)}/model`,
          "setModel",
          { sessionId: msg.sessionId, provider: msg.provider, modelId: msg.modelId },
          { provider: msg.provider, modelId: msg.modelId }
        )
      };

    case "session:setThinking":
      return {
        ok: true,
        snapshot: await proxySessionRpc(
          "POST",
          `/api/sessions/${encodeURIComponent(msg.sessionId)}/thinking`,
          "setThinking",
          { sessionId: msg.sessionId, level: msg.level },
          { level: msg.level }
        )
      };

    case "session:setMode":
      return {
        ok: true,
        snapshot: await proxySessionRpc(
          "POST",
          `/api/sessions/${encodeURIComponent(msg.sessionId)}/mode`,
          "setMode",
          { sessionId: msg.sessionId, mode: msg.mode },
          { mode: msg.mode }
        )
      };

    case "session:compact":
      return await proxySessionRpc(
        "POST",
        `/api/sessions/${encodeURIComponent(msg.sessionId)}/compact`,
        "compact",
        { sessionId: msg.sessionId, force: Boolean(msg.force) },
        { force: Boolean(msg.force) }
      );

    case "session:uiResponse":
      return await proxySessionRpc(
        "POST",
        `/api/sessions/${encodeURIComponent(msg.sessionId)}/ui-response`,
        "uiResponse",
        {
          sessionId: msg.sessionId,
          requestId: msg.requestId,
          decision: msg.decision,
          value: msg.value,
          cancelled: Boolean(msg.cancelled)
        },
        {
          requestId: msg.requestId,
          decision: msg.decision,
          value: msg.value,
          cancelled: Boolean(msg.cancelled)
        }
      );

    case "git:changes":
      return {
        ok: true,
        data: await proxySessionRpc(
          "GET",
          `/api/git/changes?project=${encodeURIComponent(msg.project || "")}`,
          "gitChanges",
          { project: msg.project }
        )
      };

    case "git:diff":
      return {
        ok: true,
        data: await proxySessionRpc(
          "GET",
          `/api/git/diff?project=${encodeURIComponent(msg.project || "")}&file=${encodeURIComponent(msg.file || "")}`,
          "gitDiff",
          { project: msg.project, file: msg.file }
        )
      };

    case "tab:list":
      return { ok: true, tabs: await listOpenTabs() };

    case "tab:takeOver": {
      const chatKey = String(msg.chatKey || activeSessionId || "default");
      setTabOwner(msg.tabId, chatKey);
      await ensureTabInChatGroup(msg.tabId, chatKey, msg.label);
      return { ok: true, tabs: await listOpenTabs() };
    }

    case "tab:inspectPro": {
      const tab = msg.tabId ? await chrome.tabs.get(msg.tabId) : await getCurrentActiveTab();
      if (!tab?.id) throw new Error("未找到可用标签页。");
      const inspect = await runInspectProPick(tab.id);
      return { ok: true, inspect };
    }

    case "tab:captureRegion": {
      const tab = msg.tabId ? await chrome.tabs.get(msg.tabId) : await getCurrentActiveTab();
      if (!tab?.id) throw new Error("未找到可用标签页。");
      const cap = await runRegionCapturePick(tab.id);
      return { ok: true, capture: cap };
    }

    case "tab:collectMarkdown": {
      const tab = msg.tabId ? await chrome.tabs.get(msg.tabId) : await getCurrentActiveTab();
      if (!tab?.id) throw new Error("未找到可用标签页。");
      return { ok: true, collected: await collectTabMarkdown(tab.id) };
    }

    case "debugger:toggleErrorCapture": {
      const tab = msg.tabId ? await chrome.tabs.get(msg.tabId) : await getCurrentActiveTab();
      if (!tab?.id) throw new Error("未找到目标标签页。");
      const attached = await toggleErrorCapture(tab.id);
      return { ok: true, attached, diagnostics: getTabDiagnostics(tab.id) };
    }

    case "debugger:getDiagnostics": {
      const tab = msg.tabId ? await chrome.tabs.get(msg.tabId) : await getCurrentActiveTab();
      if (!tab?.id) return { ok: true, diagnostics: { attached: false, consoleErrors: [], networkFailures: [] } };
      return { ok: true, diagnostics: getTabDiagnostics(tab.id) };
    }

    case "debugger:detach": {
      if (msg.tabId) await detachDebugger(msg.tabId);
      return { ok: true };
    }

    case "panel:collect":
      return await deliverCollect({
        title: msg.title || "网页引用",
        url: msg.url || "",
        kind: msg.kind,
        selector: msg.selector,
        content: msg.content || "",
        images: msg.images
      });

    case "teach:start": {
      const tab = msg.tabId ? await chrome.tabs.get(msg.tabId) : await getCurrentActiveTab();
      if (!tab?.id) throw new Error("请先打开要录制的网页标签页。");
      await startTeachRecording(tab.id);
      return { ok: true, state: getTeachState() };
    }

    case "teach:stop": {
      const steps = await stopTeachRecording();
      return { ok: true, steps, state: getTeachState() };
    }

    case "teach:clear":
      clearTeachRecording();
      return { ok: true, state: getTeachState() };

    case "teach:saveShortcut": {
      const workflow: ShortcutWorkflow = {
        id: msg.id || `sc_${Date.now().toString(36)}`,
        slash: String(msg.slash || "workflow").replace(/^\/+/, ""),
        title: String(msg.title || "自定义工作流"),
        domain: String(msg.domain || "*"),
        prompt: msg.prompt || synthesizeShortcutPrompt(msg.steps || [], msg.narration || ""),
        steps: msg.steps,
        narration: msg.narration,
        schedule: msg.schedule,
        createdAtMs: msg.createdAtMs || Date.now(),
        updatedAtMs: Date.now()
      };
      const shortcuts = await saveShortcut(workflow);
      await syncAllShortcutAlarms();
      return { ok: true, shortcuts };
    }

    case "teach:deleteShortcut": {
      const shortcuts = await deleteShortcut(String(msg.id || ""));
      await syncAllShortcutAlarms();
      return { ok: true, shortcuts };
    }

    case "gif:export": {
      const frames = getRunScreenshots(String(msg.sessionKey || activeSessionId || "default"));
      const dataUrl = await encodeFramesToGif(frames, msg.delayMs ?? 700, msg.maxWidth ?? 960);
      return { ok: true, dataUrl, frameCount: frames.length };
    }

    case "reverse:decideConfirm": {
      const pending = pendingConfirmations.get(String(msg.confirmId || ""));
      if (!pending) return { ok: false, error: "确认请求已超时或不存在" };
      clearTimeout(pending.timer);
      pendingConfirmations.delete(msg.confirmId);
      broadcastToPanels({ t: "reverse:confirmClosed", confirmId: msg.confirmId });
      pending.resolve(Boolean(msg.approved));
      return { ok: true };
    }

    case "settings:setSensitiveDomains": {
      const patterns = Array.isArray(msg.patterns) ? msg.patterns.map(String) : [];
      await chrome.storage.local.set({ [STORAGE_KEYS.sensitiveDomains]: patterns });
      return { ok: true, patterns };
    }

    case "ui:openFullTab":
      await openOrFocusFullTab();
      return { ok: true };

    case "ui:openOptions":
      await chrome.runtime.openOptionsPage();
      return { ok: true };

    default:
      return { ok: false, error: `未知后台指令：${msg.t}` };
  }
}

void syncAllShortcutAlarms();
void refreshHosts();
