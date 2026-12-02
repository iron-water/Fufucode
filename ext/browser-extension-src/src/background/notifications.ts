let lastNotifAt = 0;

export async function notifyUser(
  title: string,
  message: string,
  priority: 0 | 1 | 2 = 1
): Promise<void> {
  const now = Date.now();
  if (now - lastNotifAt < 1200 && priority < 2) return;
  lastNotifAt = now;
  try {
    await chrome.notifications.create(`fufucode-${now}-${Math.random().toString(36).slice(2, 6)}`, {
      type: "basic",
      iconUrl: chrome.runtime.getURL("icons/icon-128.png"),
      title,
      message: message.slice(0, 300),
      priority
    });
  } catch {
    // Notifications may be disabled by OS policy
  }
}
