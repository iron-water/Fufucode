import { STORAGE_KEYS } from "../shared/constants";
import { redactText, redactUrl, requiresExtensionConfirmation } from "../shared/redaction";
import { detectDevSiteContext } from "../shared/selectors";
import { attachRpcServer } from "../shared/rpc";
import type { InspectProResult, PendingConfirmationRequest, RelayHostEndpoint, ShortcutWorkflow } from "../shared/protocol";
import type { TabGroupColor } from "./tab-groups";
import { NativeRelayClient } from "./native-relay";
import { callHostHttp, discoverAllHosts, loadRemoteProfiles, pairHostWithCode, saveRemoteProfiles, toWebSocketUrl } from "./remote-relay";
import {
  clearWorkingTab,
  ensureScriptInjected,
  ensureTabInChatGroup,
  ensureTabStateHydrated,
  findSessionTab,
  getTabOwner,
  groupTabsExplicit,
  isRestrictedTabUrl,
  listOpenTabs,
  notifyUser,
  openOrFocusFullTab,
  overlayCall,
  removeTabClean,
  restoreWorkingOverlayIfNeeded,
  setTabOwner,
  setWorkingTab,
  tabToBrief,
  ungroupTabsExplicit
} from "./tab-groups";
import { encodeFramesToGif, getRunScreenshots, runInspectProPick, runRegionCapturePick } from "./capture";
import { adoptOrphanDebuggers, detachDebugger, evaluateInTabViaDebugger, getTabDiagnostics, initDebuggerListeners, setDebuggerCallbacks, toggleErrorCapture } from "./debugger-host";
import { initDownloadListeners, setDownloadEventListener } from "./downloads";
import { runCdpEnhancedAction, waitForTabNavigation } from "./cdp-actions";
import { appendRecordedStep, clearTeachRecording, deleteShortcut, ensureTeachHydrated, getTeachState, initScheduleListener, listShortcuts, saveShortcut, setTeachListener, startTeachRecording, stopTeachRecording, syncAllShortcutAlarms, synthesizeShortcutPrompt } from "./teach";

const PENDING_DRAFTS_KEY = "fufucode.pendingDrafts.v1";
const KEEPALIVE_ALARM = "fufucode-relay-keepalive";
const RELAY_CAPS = ["dom", "cdp", "aria", "screenshot", "debugger", "downloads", "emulation", "cookies", "inspect-pro", "tab-groups", "tabs"];

const nativeRelay = new NativeRelayClient();
const panelPorts = new Set<chrome.runtime.Port>();
let hostsCache: RelayHostEndpoint[] = [], selectedHostId: string | null = null, activeSessionId: string | null = null, activeProjectPath: string | null = null;
let reverseWs: WebSocket | null = null, reverseHostId: string | null = null, lpAbort: AbortController | null = null;
let reverseReconnectTimer: ReturnType<typeof setTimeout> | null = null, reverseBackoffMs = 1000;
let sessionWs: WebSocket | null = null, sessionWsKey: string | null = null;
let hydrateOnce: Promise<void> | null = null;
const lastSeqMap = new Map<string, number>();
const pendingConfirms = new Map<string, { request: PendingConfirmationRequest; resolve: (ok: boolean) => void; timer: ReturnType<typeof setTimeout> }>();
const notifActions = new Map<string, { windowId?: number; tabId?: number }>();

const broadcast = (p: unknown) => { for (const port of panelPorts) try { port.postMessage(p); } catch { panelPorts.delete(port); } };
const activeTab = async () => (await chrome.tabs.query({ active: true, lastFocusedWindow: true }))[0] ?? null;
const getHost = () => hostsCache.find((h) => h.id === selectedHostId) ?? hostsCache[0] ?? null;
const getSensitiveDomains = async (): Promise<string[]> => ((await chrome.storage.local.get(STORAGE_KEYS.sensitiveDomains))[STORAGE_KEYS.sensitiveDomains] as string[]) ?? [];

interface PendingDraftQueue {
  attachments: { dataUrl: string; note?: string; title?: string; url?: string }[];
  inspect?: InspectProResult | null;
}

async function enqueuePendingDraft(patch: { attachment?: { dataUrl: string; note?: string; title?: string; url?: string }; inspect?: InspectProResult }) {
  try {
    const cur = ((await chrome.storage.session.get(PENDING_DRAFTS_KEY))[PENDING_DRAFTS_KEY] as PendingDraftQueue | undefined) ?? { attachments: [] };
    if (patch.attachment) cur.attachments = [...(cur.attachments ?? []), patch.attachment].slice(-8);
    if (patch.inspect) cur.inspect = patch.inspect;
    await chrome.storage.session.set({ [PENDING_DRAFTS_KEY]: cur });
  } catch { /* ignore */ }
}

async function drainPendingDrafts(): Promise<PendingDraftQueue> {
  try {
    const cur = ((await chrome.storage.session.get(PENDING_DRAFTS_KEY))[PENDING_DRAFTS_KEY] as PendingDraftQueue | undefined) ?? { attachments: [] };
    if ((cur.attachments?.length ?? 0) > 0 || cur.inspect) await chrome.storage.session.remove(PENDING_DRAFTS_KEY);
    return cur;
  } catch { return { attachments: [] }; }
}

async function getClientInstanceId(): Promise<string> {
  const existing = (await chrome.storage.local.get(STORAGE_KEYS.clientId))[STORAGE_KEYS.clientId];
  if (typeof existing === "string" && existing.length >= 6) return existing;
  const browserPrefix = navigator.userAgent.includes("Edg/") ? "edge" : "chrome";
  const generated = `${browserPrefix}-${crypto.randomUUID().slice(0, 8)}`;
  await chrome.storage.local.set({ [STORAGE_KEYS.clientId]: generated });
  return generated;
}

function persistActiveTarget() {
  void chrome.storage.local.set({
    [STORAGE_KEYS.activeTarget]: { hostId: selectedHostId, sessionId: activeSessionId, projectPath: activeProjectPath }
  }).catch(() => {});
}

async function ensureHydrated() {
  if (!hydrateOnce) {
    hydrateOnce = (async () => {
      await Promise.all([ensureTabStateHydrated(), ensureTeachHydrated()]);
      try {
        const saved = (await chrome.storage.local.get(STORAGE_KEYS.activeTarget))[STORAGE_KEYS.activeTarget] as {
          hostId?: string | null; sessionId?: string | null; projectPath?: string | null;
        } | undefined;
        if (saved) {
          if (selectedHostId === null && saved.hostId) selectedHostId = saved.hostId;
          if (activeSessionId === null && saved.sessionId) activeSessionId = saved.sessionId;
          if (activeProjectPath === null && saved.projectPath) activeProjectPath = saved.projectPath;
        }
      } catch { /* ignore */ }
      if (!hostsCache.length) await refreshHosts();
    })().finally(() => { hydrateOnce = null; });
  }
  await hydrateOnce;
}

async function proxyRpcWithHost<T = unknown>(host: RelayHostEndpoint | null, method: string, httpPath: string, nativeAction: string, nativeParams: Record<string, unknown> = {}, httpBody?: unknown): Promise<T> {
  if (!host) throw new Error("尚未连接 FuFuCode 宿主");
  return host.hostType === "native" ? nativeRelay.request<T>(nativeAction, nativeParams) : callHostHttp<T>(host, method, httpPath, httpBody);
}

async function proxyRpc<T = unknown>(method: string, httpPath: string, nativeAction: string, nativeParams: Record<string, unknown> = {}, httpBody?: unknown): Promise<T> {
  await ensureHydrated();
  if (!hostsCache.length) await refreshHosts();
  return proxyRpcWithHost<T>(getHost(), method, httpPath, nativeAction, nativeParams, httpBody);
}

async function refreshHosts() {
  hostsCache = await discoverAllHosts(nativeRelay);
  const desired = (await chrome.storage.local.get(STORAGE_KEYS.activeTarget))[STORAGE_KEYS.activeTarget] as { hostId?: string; sessionId?: string; projectPath?: string } | undefined;
  if (!selectedHostId || !hostsCache.some((h) => h.id === selectedHostId)) {
    selectedHostId = hostsCache.find((h) => h.id === desired?.hostId)?.id ?? hostsCache.find((h) => h.hostType === "app" || h.hostType === "fui")?.id ?? hostsCache[0]?.id ?? null;
  }
  if (!activeSessionId && desired?.sessionId) activeSessionId = desired.sessionId;
  if (!activeProjectPath && desired?.projectPath) activeProjectPath = desired.projectPath;
  const h = getHost();
  if (h && h.hostType !== "native") void connectReverse(h); else closeReverse();
  return hostsCache;
}

const closeReverse = () => {
  reverseHostId = null;
  if (reverseReconnectTimer) { clearTimeout(reverseReconnectTimer); reverseReconnectTimer = null; }
  reverseBackoffMs = 1000;
  try { reverseWs?.close(); } catch {}
  reverseWs = null;
  lpAbort?.abort(); lpAbort = null;
};
const closeSessionWs = () => { sessionWsKey = null; try { sessionWs?.close(); } catch {} sessionWs = null; };

function pushReverseTelemetry(t: string, payload: Record<string, unknown>) {
  if (reverseWs?.readyState === WebSocket.OPEN) {
    try { reverseWs.send(JSON.stringify({ t, ...payload })); } catch { /* ignore */ }
  }
}

function scheduleReverseReconnect(host: RelayHostEndpoint) {
  if (reverseHostId !== host.id || reverseReconnectTimer) return;
  const delay = reverseBackoffMs;
  reverseBackoffMs = Math.min(10_000, reverseBackoffMs * 2);
  reverseReconnectTimer = setTimeout(() => {
    reverseReconnectTimer = null;
    if (reverseHostId === host.id && (!reverseWs || reverseWs.readyState > WebSocket.OPEN)) {
      void connectReverse(host);
    }
  }, delay);
}

async function connectReverse(host: RelayHostEndpoint) {
  if (reverseHostId === host.id && reverseWs && reverseWs.readyState <= WebSocket.OPEN) return;
  const keepBackoff = reverseHostId === host.id;
  if (!keepBackoff) reverseBackoffMs = 1000;
  if (reverseReconnectTimer) { clearTimeout(reverseReconnectTimer); reverseReconnectTimer = null; }
  try { reverseWs?.close(); } catch {}
  reverseHostId = host.id;
  lpAbort?.abort(); lpAbort = null;
  try {
    const clientId = await getClientInstanceId();
    if (reverseHostId !== host.id) return;
    const ws = new WebSocket(toWebSocketUrl(host.url, "/api/reverse-browser"), host.token ? ["fufucode", host.token] : ["fufucode"]);
    reverseWs = ws;
    ws.onopen = async () => {
      reverseBackoffMs = 1000;
      const tabs = await listOpenTabs().catch(() => []);
      ws.send(JSON.stringify({
        t: "handshake",
        clientId,
        browser: navigator.userAgent.includes("Edg/") ? "Edge" : "Chrome",
        browserVersion: "MV3",
        tabCount: tabs.length,
        activeUrl: tabs.find((t) => t.active)?.url || "",
        capabilities: RELAY_CAPS,
        tabs
      }));
      broadcast({ t: "host:reverseState", connected: true });
    };
    ws.onmessage = (e) => {
      const m = JSON.parse(String(e.data));
      if (m?.t === "command") void runReverseCommand(m.action, m.arguments ?? {}, async (ok, result, error) => {
        if (ws.readyState === WebSocket.OPEN) ws.send(JSON.stringify({ t: "result", id: m.id, ok, result, error }));
        else await callHostHttp(host, "POST", "/api/result", { id: m.id, ok, result, error }).catch(() => {});
      });
    };
    ws.onclose = () => {
      if (reverseWs === ws) {
        reverseWs = null;
        broadcast({ t: "host:reverseState", connected: false });
        if (reverseHostId === host.id) {
          scheduleReverseReconnect(host);
          void startLongPoll(host);
        }
      }
    };
  } catch {
    scheduleReverseReconnect(host);
    void startLongPoll(host);
  }
}

async function startLongPoll(host: RelayHostEndpoint) {
  lpAbort?.abort(); const ac = (lpAbort = new AbortController());
  const clientId = await getClientInstanceId();
  const browserName = navigator.userAgent.includes("Edg/") ? "Edge" : "Chrome";
  try { await callHostHttp(host, "POST", "/api/extension/handshake", { clientId, browser: browserName, browserVersion: "MV3", capabilities: RELAY_CAPS }); } catch { return; }
  while (!ac.signal.aborted && reverseHostId === host.id && reverseWs?.readyState !== WebSocket.OPEN) {
    try {
      const r = await fetch(`${host.url}/api/next`, { headers: host.token ? { Authorization: `Bearer ${host.token}` } : {}, signal: ac.signal });
      const cmd = r.ok ? JSON.parse((await r.text()) || "null") : null;
      if (cmd?.id) await runReverseCommand(cmd.action, cmd.arguments ?? {}, async (ok, result, error) => { await callHostHttp(host, "POST", "/api/result", { id: cmd.id, ok, result, error }).catch(() => {}); });
    } catch { if (ac.signal.aborted) break; await new Promise((r) => setTimeout(r, 2000)); }
  }
}

function connectSessionWs(host: RelayHostEndpoint, sid: string) {
  if (host.hostType === "native") return;
  const key = `${host.id}:${sid}`; if (sessionWsKey === key && sessionWs && sessionWs.readyState <= WebSocket.OPEN) return;
  closeSessionWs(); sessionWsKey = key;
  const u = new URL(toWebSocketUrl(host.url, `/api/sessions/${encodeURIComponent(sid)}/events`));
  const seq = lastSeqMap.get(sid); if (seq) u.searchParams.set("lastSeq", String(seq));
  const ws = new WebSocket(u.toString(), host.token ? ["fufucode", host.token] : ["fufucode"]);
  sessionWs = ws;
  ws.onmessage = (e) => { const d = JSON.parse(String(e.data)); if (typeof d.seq === "number") lastSeqMap.set(sid, d.seq); broadcast({ t: "relay:frame", sessionId: sid, frame: d }); };
  ws.onclose = () => { if (sessionWs === ws) { sessionWs = null; setTimeout(() => sessionWsKey === key && getHost()?.id === host.id && connectSessionWs(host, sid), 2500); } };
}

async function openPanelOrFocus(windowId?: number, tabId?: number) {
  try {
    if (typeof tabId === "number") {
      const t = await chrome.tabs.update(tabId, { active: true }).catch(() => null);
      if (t?.windowId !== undefined) await chrome.windows.update(t.windowId, { focused: true }).catch(() => {});
    }
    if (typeof windowId === "number" && chrome.sidePanel?.open) {
      await chrome.sidePanel.open({ windowId });
      return;
    }
  } catch { /* fallback below */ }
  await openOrFocusFullTab();
}

async function waitConfirm(tabId: number, windowId: number | undefined, url: string, action: string, reason: string, summary: string) {
  const confirmId = `c_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 6)}`;
  const domain = (() => { try { return new URL(url).hostname; } catch { return "unknown"; } })();
  const request: PendingConfirmationRequest = { confirmId, tabId, url: redactUrl(url), domain, action, reason, summary, createdAtMs: Date.now() };
  await overlayCall(tabId, { t: "overlay:needsYou", label: `需要确认：${action}` });
  const notifId = await notifyUser("FuFuCode 安全确认", `${domain}: ${reason}（点击打开侧栏确认）`, 2);
  if (notifId) notifActions.set(notifId, { windowId, tabId });
  broadcast({ t: "reverse:confirmRequested", request });
  try {
    return await new Promise<boolean>((resolve) => {
      const timer = setTimeout(() => { pendingConfirms.delete(confirmId); broadcast({ t: "reverse:confirmClosed", confirmId }); resolve(false); }, 60_000);
      pendingConfirms.set(confirmId, { request, resolve, timer });
    });
  } finally {
    if (notifId) notifActions.delete(notifId);
    await overlayCall(tabId, { t: "overlay:clearNeedsYou" });
  }
}

async function runReverseCommand(action: string, rawArgs: Record<string, unknown>, reply: (ok: boolean, res: unknown, err?: string) => Promise<void>) {
  try {
    await ensureHydrated();
    const args: Record<string, unknown> = { ...(rawArgs || {}) };
    const owner = typeof args.__owner === "string" ? args.__owner : undefined;
    const preApproved = args.__preApproved === true;
    const hostConfirmed = args.__confirmed === true || args.confirmed === true;
    delete args.__owner; delete args.__preApproved; delete args.__confirmed; delete args.confirmed;

    const act = action.toLowerCase();
    const sessionKey = activeSessionId || "default";

    // Tab management actions operate across tabs without requiring non-restricted activeTab first.
    if (act === "tabs") {
      return reply(true, { ok: true, tabs: await listOpenTabs() });
    }
    if (act === "group_tabs") {
      const ids = Array.isArray(args.tabIds) ? args.tabIds.map(Number) : [];
      return reply(true, await groupTabsExplicit(ids, typeof args.title === "string" ? args.title : undefined, typeof args.color === "string" ? (args.color as TabGroupColor) : undefined));
    }
    if (act === "ungroup_tabs") {
      const ids = Array.isArray(args.tabIds) ? args.tabIds.map(Number) : [];
      return reply(true, await ungroupTabsExplicit(ids));
    }
    if (act === "open_tab") {
      const url = String(args.url || "");
      if (!/^https?:\/\//i.test(url)) return reply(false, null, "仅允许 http/https 地址");
      const created = await chrome.tabs.create({ url, active: args.active !== false });
      if (created.id) {
        await ensureTabInChatGroup(created.id, sessionKey);
        if (args.wait !== false) await waitForTabNavigation(created.id, String(args.waitUntil || "load"), Number(args.timeoutMs) || 8000);
      }
      const finalTab = created.id ? await chrome.tabs.get(created.id).catch(() => created) : created;
      return reply(true, { ok: true, tabId: finalTab?.id, url: redactUrl(finalTab?.url || url), title: finalTab?.title || "" });
    }
    if (act === "activate_tab") {
      const tid = Number(args.tabId);
      if (!Number.isFinite(tid)) return reply(false, null, "缺少有效的 tabId");
      const tabOwner = getTabOwner(tid);
      if (tabOwner && tabOwner !== sessionKey) return reply(false, null, `标签页正被另一会话 (${tabOwner}) 占用`);
      const t = await chrome.tabs.update(tid, { active: true }).catch(() => null);
      if (!t) return reply(false, null, `未找到标签页 ${tid}`);
      if (t.windowId !== undefined) await chrome.windows.update(t.windowId, { focused: true }).catch(() => {});
      return reply(true, { ok: true, tabId: t.id, title: t.title || "", url: redactUrl(t.url || "") });
    }
    if (act === "close_tab") {
      const tid = Number(args.tabId);
      if (!Number.isFinite(tid)) return reply(false, null, "缺少有效的 tabId");
      const tabOwner = getTabOwner(tid);
      if (tabOwner && tabOwner !== sessionKey) return reply(false, null, `标签页正被另一会话 (${tabOwner}) 占用`);
      await detachDebugger(tid).catch(() => {});
      await removeTabClean(tid);
      return reply(true, { ok: true, closedTabId: tid });
    }

    let tab = typeof args.tabId === "number" ? await chrome.tabs.get(args.tabId).catch(() => null) : await activeTab();
    if (typeof args.tabId !== "number" && (!tab?.id || isRestrictedTabUrl(tab.url) || (getTabOwner(tab.id) && getTabOwner(tab.id) !== sessionKey))) {
      const ownTab = await findSessionTab(sessionKey);
      if (ownTab) tab = ownTab;
    }

    if (act === "open_url" || act === "navigate") {
      const navDir = String(args.direction || args.action || (args.url ? "goto" : "")).toLowerCase();
      if (navDir === "back" || navDir === "forward" || navDir === "reload") {
        if (!tab?.id || isRestrictedTabUrl(tab.url)) return reply(false, null, "无可用的非受保护标签页");
        const activeOwner = getTabOwner(tab.id);
        if (activeOwner && activeOwner !== sessionKey) return reply(false, null, `目标标签页正被另一会话 (${activeOwner}) 占用`);
        const gLabel = await ensureTabInChatGroup(tab.id, sessionKey);
        await setWorkingTab(tab.id, `FuFuCode · ${navDir}`, gLabel);
        try {
          const res = await runCdpEnhancedAction(tab as chrome.tabs.Tab & { id: number }, navDir, args, sessionKey);
          return reply(res.ok !== false, res, res.error);
        } finally { await clearWorkingTab(tab.id); }
      }
      const url = String(args.url || "");
      if (!/^https?:\/\//i.test(url)) return reply(false, null, "仅允许 http/https 地址");
      const activeOwner = tab?.id ? getTabOwner(tab.id) : null;
      const shouldCreate = !tab?.id || isRestrictedTabUrl(tab.url) || (activeOwner && activeOwner !== sessionKey);
      tab = shouldCreate ? await chrome.tabs.create({ url, active: true }) : ((await chrome.tabs.update(tab!.id!, { url })) ?? tab);
      if (tab?.id) {
        const navTabId = tab.id;
        const gLabel = await ensureTabInChatGroup(navTabId, sessionKey);
        await setWorkingTab(navTabId, `FuFuCode · navigate`, gLabel);
        try {
          await waitForTabNavigation(navTabId, String(args.waitUntil || "load"), Number(args.timeoutMs) || 12_000);
          tab = await chrome.tabs.get(navTabId).catch(() => tab);
        } finally {
          await clearWorkingTab(navTabId);
        }
      }
      return reply(true, { ok: true, tabId: tab?.id, url: redactUrl(tab?.url || url), title: tab?.title || "" });
    }

    if (!tab?.id || isRestrictedTabUrl(tab.url)) return reply(false, null, "无可用的非受保护标签页");
    const existingOwner = getTabOwner(tab.id);
    if (existingOwner && existingOwner !== sessionKey) {
      return reply(false, null, `目标标签页正被另一会话 (${existingOwner}) 占用，请使用 open_tab 新建标签页或在面板点击「接管」。`);
    }

    // Pre-inspect resolved DOM target (e.g. { ref } / (x,y) / aria-ref / text/ selector) so dangerous buttons cannot bypass keyword/submit checks.
    let peek: { found: boolean; selector?: string; text?: string; type?: string; isSubmitLike?: boolean } | undefined;
    if (["click", "dblclick", "rightclick", "drag", "type", "fill", "input", "press_key", "key", "submit"].includes(act)) {
      await ensureScriptInjected(tab.id, ["content/dom-agent.js"]);
      const targetArgs = act === "drag" ? { selector: args.fromSelector ?? args.toSelector, ref: args.fromRef ?? args.toRef, x: args.fromX ?? args.toX, y: args.fromY ?? args.toY } : args;
      peek = (await chrome.scripting.executeScript({ target: { tabId: tab.id }, args: [targetArgs], func: (b: Record<string, unknown>) => window.__fufucodeDomAgent?.peekTarget(b) ?? { found: false } }))?.[0]?.result as typeof peek;
    }

    const risk = requiresExtensionConfirmation({
      action,
      argumentsObj: args,
      url: tab.url,
      selector: (args.selector as string) || peek?.selector,
      targetText: (args.targetText as string) || peek?.text,
      targetType: peek?.type,
      isSubmitLike: peek?.isSubmitLike,
      customSensitiveDomains: await getSensitiveDomains()
    });

    if (risk.required && !hostConfirmed) {
      if (owner && owner !== "browser-extension") {
        // Turn belongs to Desktop App or FUI: escalate back so ONLY the owning host UI pops up.
        return reply(true, { ok: false, needsConfirmation: true, reason: risk.reason, text: peek?.text || risk.reason, url: redactUrl(tab.url || "") });
      }
      if (!preApproved || risk.highRisk) {
        const summary = typeof args.method === "string"
          ? `${action} ${args.method} ${JSON.stringify(args.params ?? {}).slice(0, 80)}`
          : Array.isArray(args.files)
            ? `${action} ${(args.files as unknown[]).join(", ").slice(0, 100)}`
            : `${action} ${JSON.stringify(args).slice(0, 120)}`;
        const approved = await waitConfirm(tab.id, tab.windowId, tab.url || "", action, risk.reason, summary);
        if (!approved) return reply(false, null, `扩展侧安全拦截：${risk.reason}`);
      }
    }

    const gLabel = await ensureTabInChatGroup(tab.id, sessionKey);
    await setWorkingTab(tab.id, `FuFuCode · ${action}`, gLabel);
    try {
      if (act === "evaluate") return reply(true, { ok: true, value: await evaluateInTabViaDebugger(tab.id, String(args.script || args.expression || ""), typeof args.sessionId === "string" ? args.sessionId : undefined) });
      const res = await runCdpEnhancedAction(tab as chrome.tabs.Tab & { id: number }, action, args, sessionKey);
      return reply(res.ok !== false, res, res.error);
    } finally { await clearWorkingTab(tab.id); }
  } catch (e) { await reply(false, null, e instanceof Error ? e.message : String(e)); }
}

async function collectTabMd(tabId: number) {
  await ensureScriptInjected(tabId, ["content/collector.js"]);
  const col = (await chrome.scripting.executeScript({ target: { tabId }, func: () => window.__fufucodeCollect?.() ?? null }))?.[0]?.result;
  if (!col) throw new Error("页面提纯失败");
  const content = [col.devErrors.length ? "## 开发服务器报错\n" + col.devErrors.join("\n") : "", col.selection ? "## 选中文本\n" + col.selection : "", col.markdown ? "## 正文 Markdown\n" + col.markdown : ""].filter(Boolean).join("\n\n");
  return { title: col.title, url: col.url, content, devErrors: col.devErrors };
}

async function deliverCollect(p: { tabId?: number; title: string; url?: string; kind?: string; selector?: string; content: string; images?: { data: string; mimeType: string; caption?: string }[] }) {
  await ensureHydrated();
  if (!hostsCache.length) await refreshHosts();
  const h = getHost(); if (!h) throw new Error("当前无可用宿主");
  if (h.hostType === "native") { broadcast({ t: "draft:collect", payload: { ...p, url: p.url || "" } }); return { ok: true, message: "已投入侧栏草稿" }; }
  return callHostHttp<{ ok: boolean; message?: string }>(h, "POST", "/api/extension/collect", { ...p, url: p.url || "", targetSessionId: activeSessionId || undefined });
}

/** Declarative Proxy RPC surface directly called from Side Panel / Full-Tab / Options / DevTools. */
export const rpcHandlers = {
  initPanel: async () => {
    await ensureHydrated();
    const hosts = await refreshHosts(), [tabs, tab, shortcuts, sensitiveDomains, pendingDrafts] = await Promise.all([listOpenTabs(), activeTab(), listShortcuts(), getSensitiveDomains(), drainPendingDrafts()]);
    const h = getHost(); if (h && h.hostType !== "native" && activeSessionId) connectSessionWs(h, activeSessionId);
    return { hosts, selectedHostId: h?.id ?? null, activeSessionId, activeProjectPath, nativeConnected: nativeRelay.isConnected, nativeError: nativeRelay.error, tabs, activeTab: tab ? { tabId: tab.id, title: tab.title || "", url: redactUrl(tab.url || ""), siteContext: detectDevSiteContext(tab.url) } : null, teachState: getTeachState(), shortcuts, customSensitiveDomains: sensitiveDomains, pendingConfirmations: [...pendingConfirms.values()].map((x) => x.request), pendingDrafts };
  },
  refreshHosts: async () => { await ensureHydrated(); return refreshHosts(); },
  selectHost: async (hostId: string) => {
    await ensureHydrated();
    selectedHostId = hostId; persistActiveTarget();
    const h = getHost(); if (h && h.hostType !== "native") void connectReverse(h); else closeReverse(); closeSessionWs(); return h;
  },
  pairRemote: async (url: string, code: string, label: string): Promise<{ ok: boolean; error?: string; profile?: unknown }> => {
    const clean = url.trim().replace(/\/+$/, ""), r = await pairHostWithCode({ url: clean, code, label });
    if (!r.ok || !r.token) return { ok: false, error: r.error || "配对失败" };
    const prof = { id: `remote:${r.deviceId || Date.now()}`, label: label || clean, url: clean, token: r.token, deviceId: r.deviceId, createdAtUtc: new Date().toISOString() };
    await saveRemoteProfiles([prof, ...(await loadRemoteProfiles()).filter((x) => x.url !== clean)]);
    await refreshHosts(); selectedHostId = prof.id; persistActiveTarget(); return { ok: true, profile: prof };
  },
  removeRemote: async (id: string) => { await saveRemoteProfiles((await loadRemoteProfiles()).filter((x) => x.id !== id)); await refreshHosts(); },
  workspaceTree: () => proxyRpc("GET", "/api/workspace/tree", "workspaceTree"),
  getModels: (sessionId?: string) => proxyRpc("GET", `/api/models?sessionId=${encodeURIComponent(sessionId || "")}`, "getModels", { sessionId }),
  createSession: async (project: string, name?: string, backend?: string) => {
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    const snap = await proxyRpc<any>("POST", "/api/sessions", "createSession", { project, backend, name }, { project, backend, name });
    if (snap?.session?.id) {
      activeSessionId = snap.session.id; activeProjectPath = snap.session.projectPath ?? null;
      persistActiveTarget();
      const h = getHost(); if (h && h.hostType !== "native") connectSessionWs(h, activeSessionId!);
    }
    return snap;
  },
  openSession: async (sessionId: string) => {
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    const snap = await proxyRpc<any>("GET", `/api/sessions/${encodeURIComponent(sessionId)}/snapshot`, "openSession", { sessionId });
    activeSessionId = sessionId; activeProjectPath = snap?.session?.projectPath ?? null;
    persistActiveTarget();
    const h = getHost(); if (h && h.hostType !== "native") connectSessionWs(h, sessionId);
    return snap;
  },
  getEntries: (sessionId: string, before = "", limit = 30) => proxyRpc("GET", `/api/sessions/${encodeURIComponent(sessionId)}/entries?before=${encodeURIComponent(before)}&limit=${limit}`, "getEntries", { sessionId, before, limit }),
  patchSession: (sessionId: string, name?: string, archived?: boolean) => proxyRpc("PATCH", `/api/sessions/${encodeURIComponent(sessionId)}`, "patchSession", { sessionId, name, archived }, { name, archived }),
  forkSession: (sessionId: string, entryId?: string) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/fork`, "forkSession", { sessionId, entryId }, { entryId }),
  deleteSession: async (sessionId: string) => { await proxyRpc("DELETE", `/api/sessions/${encodeURIComponent(sessionId)}`, "deleteSession", { sessionId }); if (activeSessionId === sessionId) { activeSessionId = null; persistActiveTarget(); } },
  sendPrompt: (sessionId: string, text: string, images: unknown[] = [], steer = false, followUp = false) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/${steer ? "steer" : "prompt"}`, steer ? "steer" : "prompt", { sessionId, text, images, steer, followUp }, { text, images, steer, followUp }),
  stopSession: (sessionId: string) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/stop`, "stop", { sessionId }),
  dequeueLast: (sessionId: string) => proxyRpc("DELETE", `/api/sessions/${encodeURIComponent(sessionId)}/queue/last`, "dequeueLast", { sessionId }),
  setModel: (sessionId: string, provider: string, modelId: string) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/model`, "setModel", { sessionId, provider, modelId }, { provider, modelId }),
  setThinking: (sessionId: string, level: string) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/thinking`, "setThinking", { sessionId, level }, { level }),
  setMode: (sessionId: string, mode: string) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/mode`, "setMode", { sessionId, mode }, { mode }),
  compactSession: (sessionId: string, force = false) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/compact`, "compact", { sessionId, force }, { force }),
  uiResponse: (sessionId: string, requestId: string, decision?: string, value?: string, cancelled = false) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/ui-response`, "uiResponse", { sessionId, requestId, decision, value, cancelled }, { requestId, decision, value, cancelled }),
  gitChanges: (project: string) => proxyRpc("GET", `/api/git/changes?project=${encodeURIComponent(project)}`, "gitChanges", { project }),
  gitDiff: (project: string, file: string) => proxyRpc("GET", `/api/git/diff?project=${encodeURIComponent(project)}&file=${encodeURIComponent(file)}`, "gitDiff", { project, file }),
  listTabs: listOpenTabs,
  takeOverTab: async (tabId: number, chatKey: string, label?: string) => { setTabOwner(tabId, chatKey); await ensureTabInChatGroup(tabId, chatKey, label); return listOpenTabs(); },
  inspectPro: async (tabId?: number) => runInspectProPick(tabId ?? (await activeTab())?.id ?? (() => { throw new Error("无活动标签页"); })()),
  captureRegion: async (tabId?: number) => runRegionCapturePick(tabId ?? (await activeTab())?.id ?? (() => { throw new Error("无活动标签页"); })()),
  collectMarkdown: async (tabId?: number) => collectTabMd(tabId ?? (await activeTab())?.id ?? (() => { throw new Error("无活动标签页"); })()),
  toggleErrorCapture: async (tabId?: number) => { const id = tabId ?? (await activeTab())?.id; if (!id) throw new Error("无活动标签页"); return { attached: await toggleErrorCapture(id), diagnostics: getTabDiagnostics(id) }; },
  getDiagnostics: async (tabId?: number) => getTabDiagnostics(tabId ?? (await activeTab())?.id ?? -1),
  panelCollect: deliverCollect,
  startTeach: async () => { const t = await activeTab(); if (!t?.id) throw new Error("请打开目标网页"); await startTeachRecording(t.id); return getTeachState(); },
  stopTeach: stopTeachRecording,
  clearTeach: clearTeachRecording,
  saveShortcut: async (sc: Partial<ShortcutWorkflow>) => {
    await ensureHydrated();
    return saveShortcut({
      id: sc.id || `sc_${Date.now().toString(36)}`,
      slash: String(sc.slash || "workflow").replace(/^\/+/, ""),
      title: sc.title || "工作流",
      domain: sc.domain || "*",
      prompt: sc.prompt || synthesizeShortcutPrompt(sc.steps || [], sc.narration || ""),
      hostId: sc.hostId ?? selectedHostId ?? undefined,
      projectPath: sc.projectPath ?? activeProjectPath ?? undefined,
      sessionId: sc.sessionId ?? activeSessionId ?? undefined,
      steps: sc.steps,
      narration: sc.narration,
      schedule: sc.schedule,
      createdAtMs: sc.createdAtMs || Date.now(),
      updatedAtMs: Date.now()
    });
  },
  deleteShortcut,
  exportGif: async (sessionKey: string) => { const frames = await getRunScreenshots(sessionKey || "default"); return { dataUrl: await encodeFramesToGif(frames), frameCount: frames.length }; },
  decideConfirm: (confirmId: string, approved: boolean) => {
    const p = pendingConfirms.get(confirmId); if (!p) return false;
    clearTimeout(p.timer); pendingConfirms.delete(confirmId); broadcast({ t: "reverse:confirmClosed", confirmId }); p.resolve(approved); return true;
  },
  setSensitiveDomains: (patterns: string[]) => chrome.storage.local.set({ [STORAGE_KEYS.sensitiveDomains]: patterns }),
  openFullTab: openOrFocusFullTab
};

export type BackgroundRpc = typeof rpcHandlers;

chrome.sidePanel?.setPanelBehavior?.({ openPanelOnActionClick: true }).catch(() => {});
initDebuggerListeners();
initDownloadListeners();
setDebuggerCallbacks({
  onCdpEvent: (ev) => pushReverseTelemetry("cdpEvent", ev),
  onDetached: (tabId, reason) => pushReverseTelemetry("cdpDetached", { tabId, reason })
});
setDownloadEventListener((event, payload) => pushReverseTelemetry(event, { payload }));
void adoptOrphanDebuggers();

chrome.alarms?.create?.(KEEPALIVE_ALARM, { periodInMinutes: 0.5 });
chrome.alarms?.onAlarm?.addListener((alarm) => {
  if (alarm.name !== KEEPALIVE_ALARM) return;
  void ensureHydrated().then(() => {
    const h = getHost();
    if (h && h.hostType !== "native") {
      if (reverseWs?.readyState === WebSocket.OPEN) {
        pushReverseTelemetry("ping", { ts: Date.now() });
      } else {
        void connectReverse(h);
      }
    }
  });
});

setTeachListener(() => broadcast({ t: "teach:state", state: getTeachState() }));
nativeRelay.onStateChanged = (connected, error) => broadcast({ t: "native:state", connected, error });
nativeRelay.onEvent = (ev) => { lastSeqMap.set(ev.sessionId, ev.seq); broadcast({ t: "relay:frame", sessionId: ev.sessionId, frame: { seq: ev.seq, t: ev.eventType, payload: ev.payload, ts: ev.timestampUtc } }); };
nativeRelay.onReverseCommand = (cmd) => void runReverseCommand(cmd.action, cmd.arguments ?? {}, async (ok, res, err) => nativeRelay.sendReverseResult(cmd.id, ok ? res : { ok: false, error: err }));

chrome.notifications.onClicked.addListener((notifId) => {
  const act = notifActions.get(notifId);
  if (act) notifActions.delete(notifId);
  chrome.notifications.clear(notifId, () => {});
  void openPanelOrFocus(act?.windowId, act?.tabId);
});

chrome.runtime.onConnect.addListener((port) => {
  if (port.name === "fufucode-panel") { panelPorts.add(port); port.onDisconnect.addListener(() => panelPorts.delete(port)); }
});
chrome.tabs.onCreated.addListener((t) => pushReverseTelemetry("tabCreated", { tab: tabToBrief(t) }));
chrome.tabs.onRemoved.addListener((tabId) => pushReverseTelemetry("tabRemoved", { tabId }));
chrome.tabs.onUpdated.addListener((tabId, info, t) => {
  if (info.status === "complete") void restoreWorkingOverlayIfNeeded(tabId);
  if (info.status || info.url || info.title || info.discarded !== undefined) {
    pushReverseTelemetry("tabUpdated", { tab: tabToBrief(t) });
  }
});
chrome.tabs.onActivated.addListener((i) => chrome.tabs.get(i.tabId).then((t) => broadcast({ t: "tab:activeChanged", tab: { tabId: t.id, title: t.title || "", url: redactUrl(t.url || ""), siteContext: detectDevSiteContext(t.url) } })).catch(() => {}));

attachRpcServer(rpcHandlers, async (msg, sender) => {
  if (msg.t === "overlay:stopRequested") {
    await ensureHydrated();
    if (activeSessionId) await rpcHandlers.stopSession(activeSessionId).catch(() => {});
    return { ok: true };
  }
  if (msg.t === "overlay:viewConfirmRequested") {
    await openPanelOrFocus(sender.tab?.windowId, sender.tab?.id);
    return { ok: true };
  }
  if (msg.t === "recorder:step") { await appendRecordedStep(msg.step as never); return { ok: true }; }
  return undefined;
});

const triggerCmdOrMenu = async (kind: string, tab: chrome.tabs.Tab, selText?: string) => {
  if (!tab.id || isRestrictedTabUrl(tab.url)) return;
  if (kind === "capture-region") {
    const c = await runRegionCapturePick(tab.id);
    if (!c.cancelled && c.dataUrl) {
      const att = { dataUrl: c.dataUrl, note: c.note || "", title: tab.title || "", url: redactUrl(tab.url || "") };
      if (panelPorts.size > 0) broadcast({ t: "draft:attachment", ...att });
      else {
        await enqueuePendingDraft({ attachment: att });
        let opened = false;
        if (tab.windowId !== undefined && chrome.sidePanel?.open) {
          opened = await chrome.sidePanel.open({ windowId: tab.windowId }).then(() => true).catch(() => false);
        }
        if (!opened) {
          const nid = await notifyUser("截图已放入待发草稿", "点击通知打开 FuFuCode 侧栏查看并发送", 1);
          if (nid) notifActions.set(nid, { windowId: tab.windowId, tabId: tab.id });
        }
      }
    }
  } else if (kind === "inspect-element") {
    const i = await runInspectProPick(tab.id);
    if (!("cancelled" in i)) {
      if (panelPorts.size > 0) broadcast({ t: "draft:inspect", inspect: i });
      else {
        await enqueuePendingDraft({ inspect: i });
        let opened = false;
        if (tab.windowId !== undefined && chrome.sidePanel?.open) {
          opened = await chrome.sidePanel.open({ windowId: tab.windowId }).then(() => true).catch(() => false);
        }
        if (!opened) {
          const nid = await notifyUser("元素拾取已放入待发草稿", `<${i.tagName}> ${i.selector}（点击通知打开侧栏）`, 1);
          if (nid) notifActions.set(nid, { windowId: tab.windowId, tabId: tab.id });
        }
      }
    }
  }
  else if (kind === "send-selection" && selText) await deliverCollect({ title: tab.title || "选中", url: redactUrl(tab.url || ""), kind: "划词", content: redactText(selText) });
  else if (kind === "collect-page") await deliverCollect({ ...(await collectTabMd(tab.id)), kind: "整页 Markdown" });
};

chrome.commands.onCommand.addListener(async (cmd) => {
  if (cmd === "open-fulltab") return void openOrFocusFullTab();
  const t = await activeTab(); if (t) void triggerCmdOrMenu(cmd, t).catch((e) => notifyUser("操作失败", String(e), 2));
});

const regMenus = () => chrome.contextMenus.removeAll(() => {
  chrome.contextMenus.create({ id: "send-selection", title: "发送选中内容到 FuFuCode", contexts: ["selection"] });
  chrome.contextMenus.create({ id: "collect-page", title: "采集整页 Markdown 到 FuFuCode", contexts: ["page"] });
  chrome.contextMenus.create({ id: "inspect-element", title: "Inspect Pro 拾取元素", contexts: ["page", "selection"] });
  chrome.contextMenus.create({ id: "capture-region", title: "区域截图与标注", contexts: ["page"] });
});
chrome.runtime.onInstalled.addListener(regMenus); chrome.runtime.onStartup.addListener(regMenus);
chrome.contextMenus.onClicked.addListener((info, tab) => tab && void triggerCmdOrMenu(String(info.menuItemId), tab, info.selectionText).catch((e) => notifyUser("采集失败", String(e), 2)));

initScheduleListener(async (sc) => {
  await ensureHydrated();
  await refreshHosts();
  const host = (sc.hostId ? hostsCache.find((h) => h.id === sc.hostId) : null) ?? getHost();
  const sid = sc.sessionId || activeSessionId;
  if (!host) throw new Error("未找到可用的 FuFuCode 宿主（请检查连接状态）");
  if (!sid) throw new Error("未绑定或打开任何目标会话（请在侧栏打开一次会话后重新保存定时任务）");
  const t = await activeTab();
  const pre = t && !isRestrictedTabUrl(t.url) ? `<chrome-tab id="${t.id}" title="${t.title || ""}" url="${redactUrl(t.url || "")}" />\n\n` : "";
  await proxyRpcWithHost(host, "POST", `/api/sessions/${encodeURIComponent(sid)}/prompt`, "prompt", {
    sessionId: sid, text: pre + sc.prompt, images: [], steer: false, followUp: false
  }, { text: pre + sc.prompt, images: [], steer: false, followUp: false });
});
void syncAllShortcutAlarms();
void ensureHydrated();
