import type { TabBrief } from "../shared/protocol";
import { redactUrl } from "../shared/redaction";

const tabOwners = new Map<number, string>();
const chatGroups = new Map<string, number>();
let lastNotifAt = 0;

export const isRestrictedTabUrl = (url?: string) =>
  !url || /^(chrome|edge|about|chrome-extension):|^https:\/\/chrome(webstore\.google\.com|\.google\.com\/webstore)/i.test(url);

export async function notifyUser(title: string, message: string, priority: 0 | 1 | 2 = 1) {
  const now = Date.now();
  if (now - lastNotifAt < 1200 && priority < 2) return;
  lastNotifAt = now;
  chrome.notifications.create(`fufu-${now}`, {
    type: "basic", iconUrl: chrome.runtime.getURL("icons/icon-128.png"), title, message: message.slice(0, 300), priority
  }, () => void chrome.runtime.lastError);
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

export const setTabOwner = (tabId: number, chatKey: string) => void tabOwners.set(tabId, chatKey);

export async function ensureTabInChatGroup(tabId: number, chatKey: string, label?: string): Promise<string | undefined> {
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
    return (await chrome.tabGroups.get(gid)).title || "Fufucode";
  } catch { return undefined; }
}

export async function listOpenTabs(): Promise<TabBrief[]> {
  return (await chrome.tabs.query({}))
    .filter((t): t is chrome.tabs.Tab & { id: number } => typeof t.id === "number")
    .map((t) => ({
      tabId: t.id, title: t.title || t.url || `Tab ${t.id}`, url: redactUrl(t.url || ""),
      favIconUrl: t.favIconUrl, active: t.active, windowId: t.windowId, pinned: t.pinned, inChatKey: tabOwners.get(t.id) ?? null
    }));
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

chrome.tabs.onRemoved.addListener((id) => tabOwners.delete(id));
