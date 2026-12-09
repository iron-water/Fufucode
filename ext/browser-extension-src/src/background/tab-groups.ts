import type { TabBrief } from "../shared/protocol";
import { redactUrl } from "../shared/redaction";

const TAB_STATE_KEY = "fufucode.tabState.v1";
const tabOwners = new Map<number, string>();
const chatGroups = new Map<string, number>();
const workingTabs = new Map<number, { label: string; groupLabel?: string; at: number }>();
let lastNotifAt = 0;
let hydratePromise: Promise<void> | null = null;

export function ensureTabStateHydrated(): Promise<void> {
  if (hydratePromise) return hydratePromise;
  hydratePromise = (async () => {
    try {
      const stored = (await chrome.storage.session.get(TAB_STATE_KEY))[TAB_STATE_KEY] as {
        owners?: Record<string, string>;
        groups?: Record<string, number>;
        working?: Record<string, { label: string; groupLabel?: string; at: number }>;
      } | undefined;
      if (stored?.owners) {
        for (const [k, v] of Object.entries(stored.owners)) {
          const id = Number(k);
          if (Number.isFinite(id) && typeof v === "string") tabOwners.set(id, v);
        }
      }
      if (stored?.groups) {
        for (const [k, v] of Object.entries(stored.groups)) {
          if (typeof v === "number") chatGroups.set(k, v);
        }
      }
      if (stored?.working) {
        const now = Date.now();
        for (const [k, v] of Object.entries(stored.working)) {
          const id = Number(k);
          if (Number.isFinite(id) && v && now - (v.at || 0) < 120_000) workingTabs.set(id, v);
        }
      }
    } catch { /* ignore */ }
  })();
  return hydratePromise;
}

function persistTabState() {
  void chrome.storage.session.set({
    [TAB_STATE_KEY]: {
      owners: Object.fromEntries([...tabOwners.entries()].map(([k, v]) => [String(k), v])),
      groups: Object.fromEntries(chatGroups.entries()),
      working: Object.fromEntries([...workingTabs.entries()].map(([k, v]) => [String(k), v]))
    }
  }).catch(() => {});
}

export const isRestrictedTabUrl = (url?: string) =>
  !url || /^(chrome|edge|about|chrome-extension):|^https:\/\/chrome(webstore\.google\.com|\.google\.com\/webstore)/i.test(url);

export async function notifyUser(title: string, message: string, priority: 0 | 1 | 2 = 1, id?: string): Promise<string | null> {
  const now = Date.now();
  if (!id && now - lastNotifAt < 1200 && priority < 2) return null;
  lastNotifAt = now;
  const notifId = id || `fufu-${now}-${Math.random().toString(36).slice(2, 6)}`;
  chrome.notifications.create(notifId, {
    type: "basic", iconUrl: chrome.runtime.getURL("icons/icon-128.png"), title, message: message.slice(0, 300), priority
  }, () => void chrome.runtime.lastError);
  return notifId;
}

export async function ensureScriptInjected(tabId: number, files: string[]) {
  const tab = await chrome.tabs.get(tabId);
  if (isRestrictedTabUrl(tab.url)) throw new Error(`系统页面受保护，无法注入：${tab.url || "(empty)"}`);
  await chrome.scripting.executeScript({ target: { tabId }, files });
}

export async function ensureOverlay(tabId: number) {
  const ok = await chrome.tabs.sendMessage(tabId, { t: "overlay:ping" }).catch(() => null);
  if (!ok?.ok) await ensureScriptInjected(tabId, ["content/overlay.js"]);
}

export const overlayCall = async (tabId: number, msg: Record<string, unknown>) => {
  try { await ensureOverlay(tabId); return await chrome.tabs.sendMessage(tabId, msg); } catch { return null; }
};

export const getTabOwner = (tabId: number): string | null => tabOwners.get(tabId) ?? null;

export const setTabOwner = (tabId: number, chatKey: string) => {
  tabOwners.set(tabId, chatKey);
  persistTabState();
};

export const findSessionTab = async (chatKey: string): Promise<chrome.tabs.Tab | null> => {
  await ensureTabStateHydrated();
  for (const [id, owner] of tabOwners.entries()) {
    if (owner !== chatKey) continue;
    const t = await chrome.tabs.get(id).catch(() => null);
    if (t && !isRestrictedTabUrl(t.url)) return t;
    if (!t) { tabOwners.delete(id); persistTabState(); }
  }
  return null;
};

export async function ensureTabInChatGroup(tabId: number, chatKey: string, label?: string): Promise<string | undefined> {
  await ensureTabStateHydrated();
  try {
    const tab = await chrome.tabs.get(tabId);
    if (isRestrictedTabUrl(tab.url)) return undefined;
    tabOwners.set(tabId, chatKey);

    let gid = chatGroups.get(chatKey);
    if (gid !== undefined) {
      try { await chrome.tabGroups.get(gid); await chrome.tabs.group({ tabIds: [tabId], groupId: gid }); }
      catch { gid = undefined; chatGroups.delete(chatKey); }
    }
    if (gid === undefined) {
      gid = await chrome.tabs.group({ tabIds: [tabId], createProperties: { windowId: tab.windowId } });
      await chrome.tabGroups.update(gid, { title: `Fufucode · ${(label || "协同").slice(0, 18)}`, color: "cyan" });
      chatGroups.set(chatKey, gid);
    }
    persistTabState();
    return (await chrome.tabGroups.get(gid)).title || "Fufucode";
  } catch { persistTabState(); return undefined; }
}

export async function setWorkingTab(tabId: number, label: string, groupLabel?: string) {
  workingTabs.set(tabId, { label, groupLabel, at: Date.now() });
  persistTabState();
  await overlayCall(tabId, { t: "overlay:showWorking", label, groupLabel });
}

export async function clearWorkingTab(tabId: number) {
  workingTabs.delete(tabId);
  persistTabState();
  await overlayCall(tabId, { t: "overlay:hideWorking" });
}

export async function clearAllWorkingTabs() {
  const ids = [...workingTabs.keys()];
  workingTabs.clear();
  persistTabState();
  await Promise.all(ids.map((id) => overlayCall(id, { t: "overlay:hideWorking" })));
}

export async function restoreWorkingOverlayIfNeeded(tabId: number) {
  await ensureTabStateHydrated();
  const state = workingTabs.get(tabId);
  if (!state) return;
  if (Date.now() - state.at > 120_000) {
    workingTabs.delete(tabId);
    persistTabState();
    return;
  }
  await overlayCall(tabId, { t: "overlay:showWorking", label: state.label, groupLabel: state.groupLabel });
}

export type TabGroupColor = chrome.tabGroups.UpdateProperties["color"];

export async function groupTabsExplicit(tabIds: number[], title?: string, color?: TabGroupColor) {
  const validIds = [...new Set(tabIds.filter((id) => Number.isFinite(id)))];
  if (!validIds.length) throw new Error("缺少有效的 tabIds");
  const tabs = (await Promise.all(validIds.map((id) => chrome.tabs.get(id).catch(() => null)))).filter((t): t is chrome.tabs.Tab & { id: number } => Boolean(t?.id));
  const byWindow = new Map<number, number[]>();
  for (const t of tabs) {
    const wid = t.windowId ?? -1;
    const arr = byWindow.get(wid) ?? [];
    arr.push(t.id);
    byWindow.set(wid, arr);
  }
  const groupIds: number[] = [];
  for (const [windowId, ids] of byWindow.entries()) {
    const gid = await chrome.tabs.group(windowId >= 0 ? { tabIds: ids, createProperties: { windowId } } : { tabIds: ids });
    if (title || color) {
      await chrome.tabGroups.update(gid, {
        ...(title ? { title: title.slice(0, 32) } : {}),
        ...(color ? { color } : {})
      }).catch(() => {});
    }
    groupIds.push(gid);
  }
  return { ok: true, groupIds, tabIds: tabs.map((t) => t.id) };
}

export async function ungroupTabsExplicit(tabIds: number[]) {
  const validIds = [...new Set(tabIds.filter((id) => Number.isFinite(id)))];
  if (!validIds.length) throw new Error("缺少有效的 tabIds");
  await chrome.tabs.ungroup(validIds as [number, ...number[]]);
  return { ok: true, ungrouped: validIds };
}

export async function removeTabClean(tabId: number) {
  await chrome.tabs.ungroup(tabId).catch(() => {});
  let lastErr: unknown;
  for (let i = 0; i < 3; i++) {
    try {
      await chrome.tabs.remove(tabId);
      workingTabs.delete(tabId);
      tabOwners.delete(tabId);
      persistTabState();
      return;
    } catch (e) {
      lastErr = e;
      if (i < 2) await new Promise((r) => setTimeout(r, 80 * (i + 1)));
    }
  }
  throw lastErr instanceof Error ? lastErr : new Error(String(lastErr));
}

export function tabToBrief(t: chrome.tabs.Tab): TabBrief {
  return {
    tabId: t.id ?? -1,
    title: t.title || t.url || `Tab ${t.id}`,
    url: redactUrl(t.url || ""),
    favIconUrl: t.favIconUrl,
    active: t.active,
    windowId: t.windowId,
    pinned: t.pinned,
    discarded: t.discarded,
    groupId: t.groupId,
    status: t.status,
    openerTabId: t.openerTabId,
    inChatKey: typeof t.id === "number" ? (tabOwners.get(t.id) ?? null) : null
  };
}

export async function listOpenTabs(): Promise<TabBrief[]> {
  await ensureTabStateHydrated();
  return (await chrome.tabs.query({}))
    .filter((t): t is chrome.tabs.Tab & { id: number } => typeof t.id === "number")
    .map(tabToBrief);
}

export async function openOrFocusFullTab() {
  const url = chrome.runtime.getURL("panel.html?mode=fulltab");
  const hit = (await chrome.tabs.query({ url }))[0];
  if (hit?.id !== undefined) {
    const tab = await chrome.tabs.update(hit.id, { active: true });
    if (tab?.windowId !== undefined) await chrome.windows.update(tab.windowId, { focused: true }).catch(() => {});
    return tab;
  }
  return chrome.tabs.create({ url, active: true });
}

chrome.tabs.onRemoved.addListener((id) => {
  const changed = tabOwners.delete(id) || workingTabs.delete(id);
  if (changed) persistTabState();
});
