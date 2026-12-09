import { GIFEncoder, quantize, applyPalette } from "gifenc";

chrome.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
  if (!msg || msg.target !== "offscreen" || msg.t !== "gif:encode") return false;
  encodeGif(msg.frames || [], msg.delayMs ?? 700, msg.maxWidth ?? 960)
    .then((dataUrl) => sendResponse({ ok: true, dataUrl }))
    .catch((err) => sendResponse({ ok: false, error: err instanceof Error ? err.message : String(err) }));
  return true;
});

async function encodeGif(frameDataUrls: string[], delayMs: number, maxWidth: number): Promise<string> {
  if (!frameDataUrls.length) throw new Error("没有可用于生成 GIF 的截图帧。");

  const firstImg = await loadBitmap(frameDataUrls[0]);
  const scale = firstImg.width > maxWidth ? maxWidth / firstImg.width : 1;
  const width = Math.max(64, Math.round(firstImg.width * scale));
  const height = Math.max(64, Math.round(firstImg.height * scale));

  const canvas = document.createElement("canvas");
  canvas.width = width;
  canvas.height = height;
  const ctx = canvas.getContext("2d", { willReadFrequently: true });
  if (!ctx) throw new Error("无法创建 Canvas 2D 上下文。");

  const gif = GIFEncoder();

  for (let i = 0; i < frameDataUrls.length; i++) {
    const bmp = i === 0 ? firstImg : await loadBitmap(frameDataUrls[i]);
    ctx.clearRect(0, 0, width, height);
    ctx.fillStyle = "#0f1722";
    ctx.fillRect(0, 0, width, height);
    const fit = Math.min(width / Math.max(1, bmp.width), height / Math.max(1, bmp.height));
    const dw = Math.round(bmp.width * fit), dh = Math.round(bmp.height * fit);
    ctx.drawImage(bmp, Math.round((width - dw) / 2), Math.round((height - dh) / 2), dw, dh);
    bmp.close?.();

    const { data } = ctx.getImageData(0, 0, width, height);
    const palette = quantize(data, 128);
    const index = applyPalette(data, palette);
    gif.writeFrame(index, width, height, {
      palette,
      delay: Math.max(150, delayMs)
    });
  }

  gif.finish();
  const bytes = gif.bytes();
  let binary = "";
  const chunk = 0x8000;
  for (let i = 0; i < bytes.length; i += chunk) {
    binary += String.fromCharCode(...bytes.subarray(i, i + chunk));
  }
  return `data:image/gif;base64,${btoa(binary)}`;
}

async function loadBitmap(dataUrl: string): Promise<ImageBitmap> {
  const resp = await fetch(dataUrl);
  const blob = await resp.blob();
  return await createImageBitmap(blob);
}
