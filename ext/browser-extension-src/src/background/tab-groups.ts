import type { TabBrief } from "../shared/protocol";
import { redactUrl } from "../shared/redaction";

const tabOwners = new Map<number, string>(); // tabId -> chatKey
const chatGroups = new Map<string, number>(); // chatKey -> tabGroupId

export function isRestrictedTabUrl(url?: string): boolean {
  if (!url) return true;
  return (
    url.startsWith("chrome://") ||
    url.startsWith("edge://") ||
    url.startsWith("about:") ||
    url.startsWith("chrome-extension://") ||
    url.startsWith("https://chromewebstore.google.com/") ||
    url.startsWith("https://chrome.google.com/webstore")
  );
}

export function getTabOwner(tabId: number): string | null {
  return tabOwners.get(tabId) ?? null;
}

export function setTabOwner(tabId: number, chatKey: string): void {
  tabOwners.set(tabId, chatKey);
}

export function releaseTab(tabId: number): void {
  tabOwners.delete(tabId);
}

export async function ensureTabInChatGroup(
  tabId: number,
  chatKey: string,
  label?: string
): Promise<number | null> {
  try {
    const tab = await chrome.tabs.get(tabId);
    if (isRestrictedTabUrl(tab.url)) return null;
    tabOwners.set(tabId, chatKey);

    const existingGroupId = chatGroups.get(chatKey);
    if (typeof existingGroupId === "number") {
      try {
        await chrome.tabGroups.get(existingGroupId);
        await chrome.tabs.group({ tabIds: [tabId], groupId: existingGroupId });
        return existingGroupId;
      } catch {
        chatGroups.delete(chatKey);
      }
    }

    const newGroupId = await chrome.tabs.group({
      tabIds: [tabId],
      createProperties: { windowId: tab.windowId }
    });
    const title = `Fufucode · ${(label || "协同").slice(0, 18)}`;
    await chrome.tabGroups.update(newGroupId, { title, color: "cyan" });
    chatGroups.set(chatKey, newGroupId);
    return newGroupId;
  } catch {
    return null;
  }
}

export async function getGroupLabelForTab(tabId: number): Promise<string | undefined> {
  try {
    const tab = await chrome.tabs.get(tabId);
    if (tab.groupId && tab.groupId !== chrome.tabGroups.TAB_GROUP_ID_NONE) {
      const grp = await chrome.tabGroups.get(tab.groupId);
      return grp.title || "Fufucode";
    }
  } catch {
    // Ignore
  }
  return undefined;
}

export async function listOpenTabs(): Promise<TabBrief[]> {
  const tabs = await chrome.tabs.query({});
  return tabs
    .filter((t): t is chrome.tabs.Tab & { id: number } => typeof t.id === "number")
    .map((t) => ({
      tabId: t.id,
      title: t.title || t.url || `Tab ${t.id}`,
      url: redactUrl(t.url || ""),
      favIconUrl: t.favIconUrl,
      active: t.active,
      windowId: t.windowId,
      pinned: t.pinned,
      inChatKey: tabOwners.get(t.id) ?? null
    }));
}

export async function openOrFocusFullTab(): Promise<chrome.tabs.Tab | undefined> {
  const targetUrl = chrome.runtime.getURL("panel.html?mode=fulltab");
  const existing = await chrome.tabs.query({ url: targetUrl });
  if (existing.length > 0 && existing[0].id !== undefined) {
    const tab = await chrome.tabs.update(existing[0].id, { active: true });
    if (tab?.windowId !== undefined) {
      await chrome.windows.update(tab.windowId, { focused: true }).catch(() => {});
    }
    return tab;
  }
  return await chrome.tabs.create({ url: targetUrl, active: true });
}

export function formatTabContextTag(tabs: TabBrief[]): string {
  if (!tabs.length) return "";
  return tabs
    .map((t) => `<chrome-tab id="${t.tabId}" title="${escapeAttr(t.title)}" url="${escapeAttr(t.url)}" />`)
    .join("\n");
}

function escapeAttr(s: string): string {
  return s.replace(/&/g, "&amp;").replace(/"/g, "&quot;").replace(/</g, "&lt;").replace(/>/g, "&gt;");
}

chrome.tabs.onRemoved.addListener((tabId) => {
  tabOwners.delete(tabId);
});
