import { STORAGE_KEYS } from "../shared/constants";
import { redactText, redactUrl, requiresExtensionConfirmation } from "../shared/redaction";
import { detectDevSiteContext } from "../shared/selectors";
import { attachRpcServer } from "../shared/rpc";
import type { PendingConfirmationRequest, RelayHostEndpoint, ShortcutWorkflow } from "../shared/protocol";
import { NativeRelayClient } from "./native-relay";
import { callHostHttp, discoverAllHosts, loadRemoteProfiles, pairHostWithCode, saveRemoteProfiles, toWebSocketUrl } from "./remote-relay";
import { ensureScriptInjected, ensureTabInChatGroup, isRestrictedTabUrl, listOpenTabs, notifyUser, openOrFocusFullTab, overlayCall, setTabOwner } from "./tab-groups";
import { captureVisibleTabPng, encodeFramesToGif, getRunScreenshots, recordRunScreenshot, runInspectProPick, runRegionCapturePick } from "./capture";
import { evaluateInTabViaDebugger, getTabDiagnostics, initDebuggerListeners, toggleErrorCapture } from "./debugger-host";
import { appendRecordedStep, clearTeachRecording, deleteShortcut, getTeachState, initScheduleListener, listShortcuts, saveShortcut, setTeachListener, startTeachRecording, stopTeachRecording, syncAllShortcutAlarms, synthesizeShortcutPrompt } from "./teach";

const nativeRelay = new NativeRelayClient();
const panelPorts = new Set<chrome.runtime.Port>();
let hostsCache: RelayHostEndpoint[] = [], selectedHostId: string | null = null, activeSessionId: string | null = null, activeProjectPath: string | null = null;
let reverseWs: WebSocket | null = null, reverseHostId: string | null = null, lpAbort: AbortController | null = null;
let sessionWs: WebSocket | null = null, sessionWsKey: string | null = null;
const lastSeqMap = new Map<string, number>();
const pendingConfirms = new Map<string, { request: PendingConfirmationRequest; resolve: (ok: boolean) => void; timer: ReturnType<typeof setTimeout> }>();

const broadcast = (p: unknown) => { for (const port of panelPorts) try { port.postMessage(p); } catch { panelPorts.delete(port); } };
const activeTab = async () => (await chrome.tabs.query({ active: true, lastFocusedWindow: true }))[0] ?? null;
const getHost = () => hostsCache.find((h) => h.id === selectedHostId) ?? hostsCache[0] ?? null;
const getSensitiveDomains = async (): Promise<string[]> => ((await chrome.storage.local.get(STORAGE_KEYS.sensitiveDomains))[STORAGE_KEYS.sensitiveDomains] as string[]) ?? [];

async function proxyRpc<T = unknown>(method: string, httpPath: string, nativeAction: string, nativeParams: Record<string, unknown> = {}, httpBody?: unknown): Promise<T> {
  if (!hostsCache.length) await refreshHosts();
  const h = getHost();
  if (!h) throw new Error("尚未连接 Fufucode 宿主");
  return h.hostType === "native" ? nativeRelay.request<T>(nativeAction, nativeParams) : callHostHttp<T>(h, method, httpPath, httpBody);
}

async function refreshHosts() {
  hostsCache = await discoverAllHosts(nativeRelay);
  const desired = (await chrome.storage.local.get(STORAGE_KEYS.activeTarget))[STORAGE_KEYS.activeTarget]?.hostId;
  if (!selectedHostId || !hostsCache.some((h) => h.id === selectedHostId)) {
    selectedHostId = hostsCache.find((h) => h.id === desired)?.id ?? hostsCache.find((h) => h.hostType === "app" || h.hostType === "fui")?.id ?? hostsCache[0]?.id ?? null;
  }
  const h = getHost();
  if (h && h.hostType !== "native") connectReverse(h); else closeReverse();
  return hostsCache;
}

const closeReverse = () => { reverseHostId = null; try { reverseWs?.close(); } catch {} reverseWs = null; lpAbort?.abort(); lpAbort = null; };
const closeSessionWs = () => { sessionWsKey = null; try { sessionWs?.close(); } catch {} sessionWs = null; };

function connectReverse(host: RelayHostEndpoint) {
  if (reverseHostId === host.id && reverseWs && reverseWs.readyState <= WebSocket.OPEN) return;
  closeReverse(); reverseHostId = host.id;
  try {
    const ws = new WebSocket(toWebSocketUrl(host.url, "/api/reverse-browser"), host.token ? ["fufucode", host.token] : ["fufucode"]);
    reverseWs = ws;
    ws.onopen = async () => {
      const tabs = await listOpenTabs().catch(() => []);
      ws.send(JSON.stringify({ t: "handshake", clientId: `fufucode-ext-${chrome.runtime.id}`, browser: navigator.userAgent.includes("Edg/") ? "Edge" : "Chrome", browserVersion: "MV3", tabCount: tabs.length, activeUrl: tabs.find((t) => t.active)?.url || "", capabilities: ["dom", "screenshot", "debugger", "inspect-pro", "tab-groups"] }));
      broadcast({ t: "host:reverseState", connected: true });
    };
    ws.onmessage = (e) => {
      const m = JSON.parse(String(e.data));
      if (m?.t === "command") void runReverseCommand(m.action, m.arguments ?? {}, async (ok, result, error) => {
        if (ws.readyState === WebSocket.OPEN) ws.send(JSON.stringify({ t: "result", id: m.id, ok, result, error }));
        else await callHostHttp(host, "POST", "/api/result", { id: m.id, ok, result, error }).catch(() => {});
      });
    };
    ws.onclose = () => { if (reverseWs === ws) { reverseWs = null; broadcast({ t: "host:reverseState", connected: false }); if (reverseHostId === host.id) startLongPoll(host); } };
  } catch { startLongPoll(host); }
}

function startLongPoll(host: RelayHostEndpoint) {
  lpAbort?.abort(); const ac = (lpAbort = new AbortController());
  void (async () => {
    try { await callHostHttp(host, "POST", "/api/extension/handshake", { clientId: `fufucode-ext-${chrome.runtime.id}`, browser: "Chrome", browserVersion: "MV3", capabilities: ["dom", "screenshot"] }); } catch { return; }
    while (!ac.signal.aborted && reverseHostId === host.id) {
      try {
        const r = await fetch(`${host.url}/api/next`, { headers: host.token ? { Authorization: `Bearer ${host.token}` } : {}, signal: ac.signal });
        const cmd = r.ok ? JSON.parse((await r.text()) || "null") : null;
        if (cmd?.id) await runReverseCommand(cmd.action, cmd.arguments ?? {}, async (ok, result, error) => { await callHostHttp(host, "POST", "/api/result", { id: cmd.id, ok, result, error }).catch(() => {}); });
      } catch { if (ac.signal.aborted) break; await new Promise((r) => setTimeout(r, 2000)); }
    }
  })();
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

async function waitConfirm(tabId: number, url: string, action: string, reason: string, summary: string) {
  const confirmId = `c_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 6)}`;
  const domain = (() => { try { return new URL(url).hostname; } catch { return "unknown"; } })();
  const request: PendingConfirmationRequest = { confirmId, tabId, url: redactUrl(url), domain, action, reason, summary, createdAtMs: Date.now() };
  await overlayCall(tabId, { t: "overlay:needsYou", label: `需要确认：${action}` });
  await notifyUser("Fufucode 安全确认", `${domain}: ${reason}`, 2);
  broadcast({ t: "reverse:confirmRequested", request });
  try {
    return await new Promise<boolean>((resolve) => {
      const timer = setTimeout(() => { pendingConfirms.delete(confirmId); broadcast({ t: "reverse:confirmClosed", confirmId }); resolve(false); }, 60_000);
      pendingConfirms.set(confirmId, { request, resolve, timer });
    });
  } finally { await overlayCall(tabId, { t: "overlay:clearNeedsYou" }); }
}

async function runReverseCommand(action: string, args: Record<string, unknown>, reply: (ok: boolean, res: unknown, err?: string) => Promise<void>) {
  try {
    let tab = typeof args.tabId === "number" ? await chrome.tabs.get(args.tabId).catch(() => null) : await activeTab();
    if (action === "open_url" || action === "navigate") {
      const url = String(args.url || ""); if (!/^https?:\/\//i.test(url)) return reply(false, null, "仅允许 http/https 地址");
      tab = !tab?.id || isRestrictedTabUrl(tab.url) ? await chrome.tabs.create({ url, active: true }) : ((await chrome.tabs.update(tab.id, { url })) ?? tab);
      if (tab?.id) await ensureTabInChatGroup(tab.id, activeSessionId || "default");
      return reply(true, { ok: true, tabId: tab?.id, url: redactUrl(url) });
    }
    if (!tab?.id || isRestrictedTabUrl(tab.url)) return reply(false, null, "无可用的非受保护标签页");
    const risk = requiresExtensionConfirmation({ action, argumentsObj: args, url: tab.url, selector: args.selector as string, targetText: args.targetText as string, customSensitiveDomains: await getSensitiveDomains() });
    if (risk.required && args.__confirmed !== true && !(await waitConfirm(tab.id, tab.url || "", action, risk.reason, `${action} ${JSON.stringify(args).slice(0, 120)}`))) {
      return reply(false, null, `扩展侧安全拦截：${risk.reason}`);
    }
    const gLabel = await ensureTabInChatGroup(tab.id, activeSessionId || "default");
    await overlayCall(tab.id, { t: "overlay:showWorking", label: `Fufucode · ${action}`, groupLabel: gLabel });
    try {
      if (action === "screenshot") {
        const image = await captureVisibleTabPng(tab.id); recordRunScreenshot(activeSessionId || "default", image);
        return reply(true, { ok: true, url: redactUrl(tab.url || ""), title: tab.title || "", image });
      }
      if (action === "evaluate") return reply(true, { ok: true, value: await evaluateInTabViaDebugger(tab.id, String(args.script || args.expression || "")) });
      await ensureScriptInjected(tab.id, ["content/dom-agent.js"]);
      const res = (await chrome.scripting.executeScript({ target: { tabId: tab.id }, args: [action, args], func: (a: string, b: Record<string, unknown>) => window.__fufucodeDomAgent?.performAction(a, b) }))?.[0]?.result as { ok?: boolean; error?: string; point?: { x: number; y: number } } | undefined;
      if (res?.point) await overlayCall(tab.id, { t: "overlay:pointerClick", x: res.point.x, y: res.point.y, label: action });
      return reply(res?.ok !== false, res ?? { ok: true }, res?.error);
    } finally { await overlayCall(tab.id, { t: "overlay:hideWorking" }); }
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
  if (!hostsCache.length) await refreshHosts();
  const h = getHost(); if (!h) throw new Error("当前无可用宿主");
  if (h.hostType === "native") { broadcast({ t: "draft:collect", payload: { ...p, url: p.url || "" } }); return { ok: true, message: "已投入侧栏草稿" }; }
  return callHostHttp<{ ok: boolean; message?: string }>(h, "POST", "/api/extension/collect", { ...p, url: p.url || "", targetSessionId: activeSessionId || undefined });
}

/** Declarative Proxy RPC surface directly called from Side Panel / Full-Tab / Options / DevTools. */
export const rpcHandlers = {
  initPanel: async () => {
    const hosts = await refreshHosts(), [tabs, tab, shortcuts, sensitiveDomains] = await Promise.all([listOpenTabs(), activeTab(), listShortcuts(), getSensitiveDomains()]);
    const h = getHost(); if (h && h.hostType !== "native" && activeSessionId) connectSessionWs(h, activeSessionId);
    return { hosts, selectedHostId: h?.id ?? null, activeSessionId, activeProjectPath, nativeConnected: nativeRelay.isConnected, nativeError: nativeRelay.error, tabs, activeTab: tab ? { tabId: tab.id, title: tab.title || "", url: redactUrl(tab.url || ""), siteContext: detectDevSiteContext(tab.url) } : null, teachState: getTeachState(), shortcuts, customSensitiveDomains: sensitiveDomains, pendingConfirmations: [...pendingConfirms.values()].map((x) => x.request) };
  },
  refreshHosts,
  selectHost: async (hostId: string) => {
    selectedHostId = hostId; await chrome.storage.local.set({ [STORAGE_KEYS.activeTarget]: { hostId, sessionId: activeSessionId } });
    const h = getHost(); if (h && h.hostType !== "native") connectReverse(h); else closeReverse(); closeSessionWs(); return h;
  },
  pairRemote: async (url: string, code: string, label: string): Promise<{ ok: boolean; error?: string; profile?: unknown }> => {
    const clean = url.trim().replace(/\/+$/, ""), r = await pairHostWithCode({ url: clean, code, label });
    if (!r.ok || !r.token) return { ok: false, error: r.error || "配对失败" };
    const prof = { id: `remote:${r.deviceId || Date.now()}`, label: label || clean, url: clean, token: r.token, deviceId: r.deviceId, createdAtUtc: new Date().toISOString() };
    await saveRemoteProfiles([prof, ...(await loadRemoteProfiles()).filter((x) => x.url !== clean)]);
    await refreshHosts(); selectedHostId = prof.id; return { ok: true, profile: prof };
  },
  removeRemote: async (id: string) => { await saveRemoteProfiles((await loadRemoteProfiles()).filter((x) => x.id !== id)); await refreshHosts(); },
  workspaceTree: () => proxyRpc("GET", "/api/workspace/tree", "workspaceTree"),
  getModels: (sessionId?: string) => proxyRpc("GET", `/api/models?sessionId=${encodeURIComponent(sessionId || "")}`, "getModels", { sessionId }),
  createSession: async (project: string, name?: string, backend?: string) => {
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    const snap = await proxyRpc<any>("POST", "/api/sessions", "createSession", { project, backend, name }, { project, backend, name });
    if (snap?.session?.id) { activeSessionId = snap.session.id; activeProjectPath = snap.session.projectPath ?? null; const h = getHost(); if (h && h.hostType !== "native") connectSessionWs(h, activeSessionId!); }
    return snap;
  },
  openSession: async (sessionId: string) => {
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    const snap = await proxyRpc<any>("GET", `/api/sessions/${encodeURIComponent(sessionId)}/snapshot`, "openSession", { sessionId });
    activeSessionId = sessionId; activeProjectPath = snap?.session?.projectPath ?? null;
    await chrome.storage.local.set({ [STORAGE_KEYS.activeTarget]: { hostId: selectedHostId, sessionId } });
    const h = getHost(); if (h && h.hostType !== "native") connectSessionWs(h, sessionId);
    return snap;
  },
  getEntries: (sessionId: string, before = "", limit = 30) => proxyRpc("GET", `/api/sessions/${encodeURIComponent(sessionId)}/entries?before=${encodeURIComponent(before)}&limit=${limit}`, "getEntries", { sessionId, before, limit }),
  patchSession: (sessionId: string, name?: string, archived?: boolean) => proxyRpc("PATCH", `/api/sessions/${encodeURIComponent(sessionId)}`, "patchSession", { sessionId, name, archived }, { name, archived }),
  forkSession: (sessionId: string, entryId?: string) => proxyRpc("POST", `/api/sessions/${encodeURIComponent(sessionId)}/fork`, "forkSession", { sessionId, entryId }, { entryId }),
  deleteSession: async (sessionId: string) => { await proxyRpc("DELETE", `/api/sessions/${encodeURIComponent(sessionId)}`, "deleteSession", { sessionId }); if (activeSessionId === sessionId) activeSessionId = null; },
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
  saveShortcut: async (sc: Partial<ShortcutWorkflow>) => saveShortcut({
    id: sc.id || `sc_${Date.now().toString(36)}`, slash: String(sc.slash || "workflow").replace(/^\/+/, ""), title: sc.title || "工作流", domain: sc.domain || "*",
    prompt: sc.prompt || synthesizeShortcutPrompt(sc.steps || [], sc.narration || ""), steps: sc.steps, narration: sc.narration, schedule: sc.schedule, createdAtMs: sc.createdAtMs || Date.now(), updatedAtMs: Date.now()
  }),
  deleteShortcut,
  exportGif: async (sessionKey: string) => { const frames = getRunScreenshots(sessionKey || "default"); return { dataUrl: await encodeFramesToGif(frames), frameCount: frames.length }; },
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
setTeachListener(() => broadcast({ t: "teach:state", state: getTeachState() }));
nativeRelay.onStateChanged = (connected, error) => broadcast({ t: "native:state", connected, error });
nativeRelay.onEvent = (ev) => { lastSeqMap.set(ev.sessionId, ev.seq); broadcast({ t: "relay:frame", sessionId: ev.sessionId, frame: { seq: ev.seq, t: ev.eventType, payload: ev.payload, ts: ev.timestampUtc } }); };
nativeRelay.onReverseCommand = (cmd) => void runReverseCommand(cmd.action, cmd.arguments ?? {}, async (ok, res, err) => nativeRelay.sendReverseResult(cmd.id, ok ? res : { ok: false, error: err }));

chrome.runtime.onConnect.addListener((port) => {
  if (port.name === "fufucode-panel") { panelPorts.add(port); port.onDisconnect.addListener(() => panelPorts.delete(port)); }
});
chrome.tabs.onActivated.addListener((i) => chrome.tabs.get(i.tabId).then((t) => broadcast({ t: "tab:activeChanged", tab: { tabId: t.id, title: t.title || "", url: redactUrl(t.url || ""), siteContext: detectDevSiteContext(t.url) } })).catch(() => {}));

attachRpcServer(rpcHandlers, async (msg) => {
  if (msg.t === "overlay:stopRequested" && activeSessionId) { await rpcHandlers.stopSession(activeSessionId).catch(() => {}); return { ok: true }; }
  if (msg.t === "recorder:step") { appendRecordedStep(msg.step as never); return { ok: true }; }
  return undefined;
});

const triggerCmdOrMenu = async (kind: string, tab: chrome.tabs.Tab, selText?: string) => {
  if (!tab.id || isRestrictedTabUrl(tab.url)) return;
  if (kind === "capture-region") { const c = await runRegionCapturePick(tab.id); if (!c.cancelled && c.dataUrl) broadcast({ t: "draft:attachment", dataUrl: c.dataUrl, note: c.note || "", title: tab.title || "", url: redactUrl(tab.url || "") }); }
  else if (kind === "inspect-element") { const i = await runInspectProPick(tab.id); if (!("cancelled" in i)) broadcast({ t: "draft:inspect", inspect: i }); }
  else if (kind === "send-selection" && selText) await deliverCollect({ title: tab.title || "选中", url: redactUrl(tab.url || ""), kind: "划词", content: redactText(selText) });
  else if (kind === "collect-page") await deliverCollect({ ...(await collectTabMd(tab.id)), kind: "整页 Markdown" });
};

chrome.commands.onCommand.addListener(async (cmd) => {
  if (cmd === "open-fulltab") return void openOrFocusFullTab();
  const t = await activeTab(); if (t) void triggerCmdOrMenu(cmd, t).catch((e) => notifyUser("操作失败", String(e), 2));
});

const regMenus = () => chrome.contextMenus.removeAll(() => {
  chrome.contextMenus.create({ id: "send-selection", title: "发送选中内容到 Fufucode", contexts: ["selection"] });
  chrome.contextMenus.create({ id: "collect-page", title: "采集整页 Markdown 到 Fufucode", contexts: ["page"] });
  chrome.contextMenus.create({ id: "inspect-element", title: "Inspect Pro 拾取元素", contexts: ["page", "selection"] });
  chrome.contextMenus.create({ id: "capture-region", title: "区域截图与标注", contexts: ["page"] });
});
chrome.runtime.onInstalled.addListener(regMenus); chrome.runtime.onStartup.addListener(regMenus);
chrome.contextMenus.onClicked.addListener((info, tab) => tab && void triggerCmdOrMenu(String(info.menuItemId), tab, info.selectionText).catch((e) => notifyUser("采集失败", String(e), 2)));

initScheduleListener(async (sc) => {
  if (!activeSessionId) throw new Error("未打开活动会话");
  const t = await activeTab();
  const pre = t ? `<chrome-tab id="${t.id}" title="${t.title || ""}" url="${redactUrl(t.url || "")}" />\n\n` : "";
  await rpcHandlers.sendPrompt(activeSessionId, pre + sc.prompt);
});
void syncAllShortcutAlarms();
void refreshHosts();
