import { NATIVE_HOST_NAME } from "../shared/constants";

export interface NativeRelayEvent { t: "relayEvent"; sessionId: string; seq: number; eventType: string; payload: unknown; timestampUtc: string; }
export interface NativeReverseCommand { t: "reverseCommand"; id: string; action: string; arguments: Record<string, unknown>; }

const CHUNK_CHARS = 220 * 1024;

export class NativeRelayClient {
  private port: chrome.runtime.Port | null = null;
  private pending = new Map<string, { resolve: (v: unknown) => void; reject: (e: Error) => void; timer: ReturnType<typeof setTimeout> }>();
  private chunks = new Map<string, { parts: Map<number, string>; len: number }>();
  public isConnected = false;
  public error: string | null = null;
  public onEvent: ((ev: NativeRelayEvent) => void) | null = null;
  public onReverseCommand: ((cmd: NativeReverseCommand) => void) | null = null;
  public onStateChanged: ((ok: boolean, err: string | null) => void) | null = null;

  connect(): boolean {
    if (this.port) return true;
    try {
      const p = chrome.runtime.connectNative(NATIVE_HOST_NAME);
      this.port = p; this.isConnected = true; this.error = null;
      p.onMessage.addListener((raw) => this.onRaw(raw));
      p.onDisconnect.addListener(() => {
        const msg = chrome.runtime.lastError?.message || "Native Host 已断开";
        this.port = null; this.isConnected = false; this.error = msg;
        for (const w of this.pending.values()) { clearTimeout(w.timer); w.reject(new Error(msg)); }
        this.pending.clear(); this.onStateChanged?.(false, msg);
      });
      this.onStateChanged?.(true, null);
      return true;
    } catch (e) {
      this.isConnected = false; this.error = e instanceof Error ? e.message : String(e);
      this.onStateChanged?.(false, this.error);
      return false;
    }
  }

  async request<T = unknown>(action: string, params: Record<string, unknown> = {}, ms = 25_000): Promise<T> {
    if (!this.port && !this.connect()) throw new Error(this.error || "未安装 FuFuCode Native Messaging");
    const id = `nm_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 7)}`;
    return new Promise<T>((resolve, reject) => {
      const timer = setTimeout(() => { this.pending.delete(id); reject(new Error(`Native "${action}" 超时`)); }, ms);
      this.pending.set(id, { resolve: (v) => resolve(v as T), reject, timer });
      try { this.sendChunked({ id, action, params }); }
      catch (e) { clearTimeout(timer); this.pending.delete(id); reject(e instanceof Error ? e : new Error(String(e))); }
    });
  }

  sendReverseResult(requestId: string, result: unknown) {
    if (this.port) try { this.sendChunked({ id: `rr_${Date.now()}`, action: "reverseResult", params: { requestId, result } }); } catch {}
  }

  private sendChunked(obj: unknown) {
    const s = JSON.stringify(obj);
    if (s.length <= CHUNK_CHARS) return this.port!.postMessage(obj);
    const id = `c_${Date.now().toString(36)}`;
    for (let off = 0, i = 0; off < s.length; off += CHUNK_CHARS, i++) {
      this.port!.postMessage({ t: "chunk", id, index: i, data: s.slice(off, off + CHUNK_CHARS), last: off + CHUNK_CHARS >= s.length });
    }
  }

  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  private onRaw(m: any) {
    if (!m || typeof m !== "object") return;
    if (m.t === "chunk") {
      const b = this.chunks.get(m.id) ?? { parts: new Map(), len: 0 };
      this.chunks.set(m.id, b); b.parts.set(m.index, m.data); b.len += String(m.data).length;
      if (b.len > 16 * 1024 * 1024) return void this.chunks.delete(m.id);
      if (!m.last) return;
      const merged = [...b.parts.entries()].sort((a, x) => a[0] - x[0]).map((x) => x[1]).join("");
      this.chunks.delete(m.id);
      try { m = JSON.parse(merged); } catch { return; }
    }
    if (m.t === "relayEvent") return void this.onEvent?.(m);
    if (m.t === "reverseCommand") return void this.onReverseCommand?.(m);
    const w = this.pending.get(m.id);
    if (w) { clearTimeout(w.timer); this.pending.delete(m.id); m.ok === false ? w.reject(new Error(m.error || "失败")) : w.resolve(m.data ?? m); }
  }
}
