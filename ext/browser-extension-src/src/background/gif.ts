let offscreenPromise: Promise<void> | null = null;

async function ensureOffscreenDocument(): Promise<void> {
  const existing = await chrome.offscreen.hasDocument();
  if (existing) return;
  if (!offscreenPromise) {
    offscreenPromise = chrome.offscreen
      .createDocument({
        url: "offscreen.html",
        reasons: [chrome.offscreen.Reason.DOM_SCRAPING],
        justification: "Encode captured tab frames into animated GIF using OffscreenCanvas/gifenc"
      })
      .finally(() => {
        offscreenPromise = null;
      });
  }
  await offscreenPromise;
}

export async function encodeFramesToGif(frames: string[], delayMs = 700, maxWidth = 960): Promise<string> {
  if (!frames.length) throw new Error("当前会话还没有录制到任何运行截图。");
  await ensureOffscreenDocument();
  const res = await chrome.runtime.sendMessage({
    target: "offscreen",
    t: "gif:encode",
    frames,
    delayMs,
    maxWidth
  });
  if (!res?.ok || !res.dataUrl) {
    throw new Error(res?.error || "GIF 编码失败。");
  }
  return res.dataUrl;
}
