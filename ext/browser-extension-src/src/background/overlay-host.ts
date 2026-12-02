import { isRestrictedTabUrl } from "./tab-groups";

export async function ensureScriptInjected(tabId: number, files: string[]): Promise<void> {
  const tab = await chrome.tabs.get(tabId);
  if (isRestrictedTabUrl(tab.url)) {
    throw new Error(`受 Chrome 安全策略限制，无法在系统内部页面操作：${tab.url || "(empty)"}`);
  }
  await chrome.scripting.executeScript({
    target: { tabId },
    files
  });
}

export async function ensureOverlay(tabId: number): Promise<void> {
  try {
    const ping = await chrome.tabs.sendMessage(tabId, { t: "overlay:ping" });
    if (ping?.ok) return;
  } catch {
    // Not injected yet
  }
  await ensureScriptInjected(tabId, ["content/overlay.js"]);
}

export async function showOverlayWorking(tabId: number, label?: string, groupLabel?: string): Promise<void> {
  try {
    await ensureOverlay(tabId);
    await chrome.tabs.sendMessage(tabId, { t: "overlay:showWorking", label, groupLabel });
  } catch {
    // Non-fatal
  }
}

export async function hideOverlayWorking(tabId: number): Promise<void> {
  try {
    await chrome.tabs.sendMessage(tabId, { t: "overlay:hideWorking" });
  } catch {
    // Ignore
  }
}

export async function showOverlayNeedsYou(tabId: number, label?: string): Promise<void> {
  try {
    await ensureOverlay(tabId);
    await chrome.tabs.sendMessage(tabId, { t: "overlay:needsYou", label });
  } catch {
    // Ignore
  }
}

export async function clearOverlayNeedsYou(tabId: number): Promise<void> {
  try {
    await chrome.tabs.sendMessage(tabId, { t: "overlay:clearNeedsYou" });
  } catch {
    // Ignore
  }
}

export async function animatePointerClick(tabId: number, x: number, y: number, label?: string): Promise<void> {
  try {
    await ensureOverlay(tabId);
    await chrome.tabs.sendMessage(tabId, { t: "overlay:pointerClick", x, y, label });
  } catch {
    // Ignore
  }
}
