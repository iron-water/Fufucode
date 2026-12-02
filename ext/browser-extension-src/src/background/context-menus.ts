import { isRestrictedTabUrl } from "./tab-groups";

export type ContextMenuActionHandler = (action: string, tab: chrome.tabs.Tab, selectionText?: string) => Promise<void>;

export function initContextMenus(onAction: ContextMenuActionHandler): void {
  const createMenus = () => {
    chrome.contextMenus.removeAll(() => {
      chrome.contextMenus.create({
        id: "fufucode-send-selection",
        title: "发送选中内容到 Fufucode",
        contexts: ["selection"]
      });
      chrome.contextMenus.create({
        id: "fufucode-collect-page",
        title: "采集当前整页 (Markdown) 到 Fufucode",
        contexts: ["page"]
      });
      chrome.contextMenus.create({
        id: "fufucode-inspect-pro",
        title: "Inspect Pro 拾取元素 & 组件",
        contexts: ["page", "selection"]
      });
      chrome.contextMenus.create({
        id: "fufucode-capture-region",
        title: "区域截图与画笔标注",
        contexts: ["page"]
      });
    });
  };

  chrome.runtime.onInstalled.addListener(createMenus);
  chrome.runtime.onStartup.addListener(createMenus);

  chrome.contextMenus.onClicked.addListener((info, tab) => {
    if (!tab || typeof tab.id !== "number" || isRestrictedTabUrl(tab.url)) return;
    void onAction(String(info.menuItemId), tab, info.selectionText);
  });
}
